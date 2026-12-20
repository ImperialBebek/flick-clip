//! Native Wayland file drag-and-drop and clipboard file copy.
//!
//! Wraps winit's foreign `wl_display` and `wl_surface` (the same pattern as
//! `activate.rs`) with a dedicated `wl_event_queue` so we can track the latest
//! `wl_pointer.button` press serial and serve `wl_data_source.send` requests
//! without ever blocking or stealing socket reads from winit.

use std::io::Write;
use std::os::unix::ffi::OsStrExt;
use std::path::Path;
use std::process::{Command, Stdio};

use anyhow::{bail, Context, Result};
use slint::winit_030::winit::raw_window_handle::{
    HasDisplayHandle, HasWindowHandle, RawDisplayHandle, RawWindowHandle,
};
use slint::winit_030::winit::window::Window;
use smithay_client_toolkit::reexports::client::globals::{registry_queue_init, GlobalListContents};
use smithay_client_toolkit::reexports::client::protocol::{
    wl_data_device, wl_data_device_manager, wl_data_offer, wl_data_source, wl_pointer,
    wl_registry, wl_seat, wl_surface,
};
use smithay_client_toolkit::reexports::client::{
    event_created_child, Connection, Dispatch, EventQueue, Proxy, QueueHandle, WEnum,
};
use wayland_backend::client::{Backend, ObjectId};

pub const MIME_URI_LIST: &str = "text/uri-list";
pub const MIME_GNOME_COPIED_FILES: &str = "x-special/gnome-copied-files";

/// Encodes `path` as a `file://` URI per RFC 8089 / RFC 3986.
///
/// Canonicalizes `path` when possible (otherwise uses it as-is, requiring it
/// to be absolute). Every byte except RFC 3986 unreserved characters
/// (`A-Z a-z 0-9 - . _ ~`) and `/` is percent-encoded as uppercase `%XX`.
pub fn file_uri(path: &Path) -> Result<String> {
    let resolved = std::fs::canonicalize(path).unwrap_or_else(|_| path.to_path_buf());
    let bytes = resolved.as_os_str().as_bytes();
    if !bytes.starts_with(b"/") {
        bail!("cannot build file URI from relative path: {}", path.display());
    }
    let mut uri = String::with_capacity("file://".len() + bytes.len());
    uri.push_str("file://");
    for &b in bytes {
        if is_uri_safe(b) {
            uri.push(b as char);
        } else {
            const HEX: &[u8; 16] = b"0123456789ABCDEF";
            uri.push('%');
            uri.push(HEX[(b >> 4) as usize] as char);
            uri.push(HEX[(b & 0x0f) as usize] as char);
        }
    }
    Ok(uri)
}

fn is_uri_safe(b: u8) -> bool {
    b.is_ascii_alphanumeric() || matches!(b, b'-' | b'.' | b'_' | b'~' | b'/')
}

/// Formats `path` as a `text/uri-list` payload (`file:///...\r\n`).
pub fn uri_list_payload(path: &Path) -> Result<String> {
    Ok(format!("{}\r\n", file_uri(path)?))
}

/// Formats `path` as an `x-special/gnome-copied-files` payload
/// (`copy\nfile:///...`).
pub fn gnome_copied_files_payload(path: &Path) -> Result<String> {
    Ok(format!("copy\n{}", file_uri(path)?))
}

/// Copies `path` to the Wayland clipboard as `text/uri-list` via `wl-copy`.
///
/// Using `wl-copy` lets the clipboard entry outlive the Flick library window.
pub fn copy_file_to_clipboard(path: &Path) -> Result<()> {
    let payload = uri_list_payload(path)?;
    let mut child = Command::new("wl-copy")
        .args(["--type", MIME_URI_LIST])
        .stdin(Stdio::piped())
        // wl-copy forks into the background to serve paste requests; keeping
        // stdout/stderr null ensures the child never holds a pipe open here.
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()
        .context("failed to run wl-copy (is wl-clipboard installed?)")?;

    let write_res = child
        .stdin
        .take()
        .context("wl-copy stdin unavailable")?
        .write_all(payload.as_bytes());
    let status = child.wait().context("failed waiting for wl-copy")?;
    write_res.context("failed writing URI list to wl-copy")?;
    if !status.success() {
        bail!("wl-copy exited with {status}");
    }
    Ok(())
}

/// Tracks pointer button-press serials on a dedicated Wayland event queue and
/// initiates `wl_data_device.start_drag` file drops from Flick's window.
pub struct FileDrag {
    conn: Connection,
    queue: EventQueue<DragState>,
    state: DragState,
    /// Foreign proxy owned by winit — never call `destroy()` on it.
    surface: wl_surface::WlSurface,
    seat: wl_seat::WlSeat,
    data_device_manager: wl_data_device_manager::WlDataDeviceManager,
    data_device: wl_data_device::WlDataDevice,
}

impl FileDrag {
    /// Initializes Wayland drag support for `window`.
    ///
    /// Performs initial `roundtrip`s on a dedicated event queue during setup;
    /// afterwards only non-blocking `dispatch_pending` + `flush` are ever called.
    pub fn new(window: &Window) -> Result<Self> {
        let RawDisplayHandle::Wayland(display) = window.display_handle()?.as_raw() else {
            bail!("not a Wayland window");
        };
        let RawWindowHandle::Wayland(surface) = window.window_handle()?.as_raw() else {
            bail!("not a Wayland window");
        };
        // SAFETY: `display` is the live wl_display winit gave us; the backend
        // only borrows it and never disconnects it.
        let backend = unsafe { Backend::from_foreign_display(display.display.as_ptr().cast()) };
        let conn = Connection::from_backend(backend);
        // SAFETY: `surface` is `window`'s live wl_surface; the proxy wraps the
        // foreign object and dropping it cannot send a destroy.
        let surface_id = unsafe {
            ObjectId::from_ptr(
                wl_surface::WlSurface::interface(),
                surface.surface.as_ptr().cast(),
            )
        }
        .context("invalid wl_surface")?;
        let surface = wl_surface::WlSurface::from_id(&conn, surface_id)?;

        let (globals, mut queue) = registry_queue_init::<DragState>(&conn)?;
        let qh = queue.handle();

        let seat: wl_seat::WlSeat = globals
            .bind(&qh, 1..=7, ())
            .context("compositor does not advertise wl_seat")?;
        let data_device_manager: wl_data_device_manager::WlDataDeviceManager = globals
            .bind(&qh, 1..=3, ())
            .context("compositor does not advertise wl_data_device_manager")?;
        let data_device = data_device_manager.get_data_device(&seat, &qh, ());

        let mut state = DragState::default();
        // Flush and receive the initial wl_seat.capabilities event so the
        // wl_pointer proxy is created before the user interacts with the window.
        queue
            .roundtrip(&mut state)
            .context("failed to initialize Wayland drag objects")?;

        Ok(Self {
            conn,
            queue,
            state,
            surface,
            seat,
            data_device_manager,
            data_device,
        })
    }

    /// Dispatches any events already queued for our proxies and flushes outgoing
    /// requests. Never reads from the socket or blocks winit's event loop.
    pub fn poll(&mut self) {
        let _ = self.queue.dispatch_pending(&mut self.state);
        let _ = self.conn.flush();
    }

    /// Starts a native Wayland copy-drag of `path` using the most recent pointer
    /// button-press serial captured on our seat.
    pub fn start_drag(&mut self, path: &Path) -> Result<()> {
        // Drain any button-press event that winit already read from the socket.
        self.poll();

        let serial = self
            .state
            .last_press_serial
            .context("no Wayland pointer button press serial captured yet")?;

        let payload = DragPayload {
            uri_list: uri_list_payload(path)?.into_bytes(),
            gnome_copied_files: gnome_copied_files_payload(path)?.into_bytes(),
        };

        let qh = self.queue.handle();
        let source = self.data_device_manager.create_data_source(&qh, payload);
        source.offer(MIME_URI_LIST.to_owned());
        source.offer(MIME_GNOME_COPIED_FILES.to_owned());
        if self.data_device_manager.version() >= 3 {
            source.set_actions(wl_data_device_manager::DndAction::Copy);
        }

        // Keep the source alive until Cancelled or DndFinished; replacing an
        // older active source destroys the old one cleanly.
        if let Some(old) = self.state.active_source.replace(source.clone()) {
            old.destroy();
        }

        self.data_device
            .start_drag(Some(&source), &self.surface, None, serial);
        let _ = self.conn.flush();
        Ok(())
    }
}

impl Drop for FileDrag {
    fn drop(&mut self) {
        if let Some(source) = self.state.active_source.take() {
            source.destroy();
        }
        if let Some(offer) = self.state.pending_offer.take() {
            offer.destroy();
        }
        if let Some(pointer) = self.state.pointer.take() {
            if pointer.version() >= 3 {
                pointer.release();
            }
        }
        if self.data_device.version() >= 2 {
            self.data_device.release();
        }
        if self.seat.version() >= 5 {
            self.seat.release();
        }
        let _ = self.conn.flush();
    }
}

#[derive(Default)]
struct DragState {
    pointer: Option<wl_pointer::WlPointer>,
    last_press_serial: Option<u32>,
    active_source: Option<wl_data_source::WlDataSource>,
    pending_offer: Option<wl_data_offer::WlDataOffer>,
}

struct DragPayload {
    uri_list: Vec<u8>,
    gnome_copied_files: Vec<u8>,
}

impl Dispatch<wl_registry::WlRegistry, GlobalListContents> for DragState {
    fn event(
        _: &mut Self,
        _: &wl_registry::WlRegistry,
        _: wl_registry::Event,
        _: &GlobalListContents,
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
    }
}

impl Dispatch<wl_seat::WlSeat, ()> for DragState {
    fn event(
        state: &mut Self,
        seat: &wl_seat::WlSeat,
        event: wl_seat::Event,
        _: &(),
        _: &Connection,
        qh: &QueueHandle<Self>,
    ) {
        if let wl_seat::Event::Capabilities { capabilities } = event {
            let has_pointer = matches!(
                capabilities,
                WEnum::Value(caps) if caps.contains(wl_seat::Capability::Pointer)
            );
            if has_pointer && state.pointer.is_none() {
                state.pointer = Some(seat.get_pointer(qh, ()));
            } else if !has_pointer {
                if let Some(pointer) = state.pointer.take() {
                    if pointer.version() >= 3 {
                        pointer.release();
                    }
                }
            }
        }
    }
}

impl Dispatch<wl_pointer::WlPointer, ()> for DragState {
    fn event(
        state: &mut Self,
        _: &wl_pointer::WlPointer,
        event: wl_pointer::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        if let wl_pointer::Event::Button {
            serial,
            state: WEnum::Value(wl_pointer::ButtonState::Pressed),
            ..
        } = event
        {
            state.last_press_serial = Some(serial);
        }
    }
}

impl Dispatch<wl_data_device_manager::WlDataDeviceManager, ()> for DragState {
    fn event(
        _: &mut Self,
        _: &wl_data_device_manager::WlDataDeviceManager,
        _: wl_data_device_manager::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
    }
}

impl Dispatch<wl_data_device::WlDataDevice, ()> for DragState {
    fn event(
        state: &mut Self,
        _: &wl_data_device::WlDataDevice,
        event: wl_data_device::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        // Flick only initiates outgoing drags here; destroy any incoming offers
        // once paired with Enter/Selection so nothing leaks.
        match event {
            wl_data_device::Event::DataOffer { id } => {
                if let Some(prev) = state.pending_offer.replace(id) {
                    prev.destroy();
                }
            }
            wl_data_device::Event::Enter { id, .. } | wl_data_device::Event::Selection { id } => {
                match (state.pending_offer.take(), id) {
                    (Some(pending), Some(offer)) => {
                        pending.destroy();
                        if pending != offer {
                            offer.destroy();
                        }
                    }
                    (Some(offer), None) | (None, Some(offer)) => offer.destroy(),
                    (None, None) => {}
                }
            }
            _ => {}
        }
    }

    event_created_child!(DragState, wl_data_device::WlDataDevice, [
        wl_data_device::EVT_DATA_OFFER_OPCODE => (wl_data_offer::WlDataOffer, ()),
    ]);
}

impl Dispatch<wl_data_offer::WlDataOffer, ()> for DragState {
    fn event(
        _: &mut Self,
        _: &wl_data_offer::WlDataOffer,
        _: wl_data_offer::Event,
        _: &(),
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
    }
}

impl Dispatch<wl_data_source::WlDataSource, DragPayload> for DragState {
    fn event(
        state: &mut Self,
        source: &wl_data_source::WlDataSource,
        event: wl_data_source::Event,
        payload: &DragPayload,
        _: &Connection,
        _: &QueueHandle<Self>,
    ) {
        match event {
            wl_data_source::Event::Send { mime_type, fd } => {
                let bytes = match mime_type.as_str() {
                    MIME_URI_LIST => payload.uri_list.as_slice(),
                    MIME_GNOME_COPIED_FILES => payload.gnome_copied_files.as_slice(),
                    _ => return,
                };
                let mut file = std::fs::File::from(fd);
                let _ = file.write_all(bytes);
            }
            wl_data_source::Event::Cancelled | wl_data_source::Event::DndFinished => {
                if state.active_source.as_ref() == Some(source) {
                    state.active_source = None;
                }
                source.destroy();
            }
            _ => {}
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn encodes_normal_path() {
        let uri = file_uri(Path::new("/tmp/clips/game_01-final.v2~ok.mp4")).unwrap();
        assert_eq!(uri, "file:///tmp/clips/game_01-final.v2~ok.mp4");
    }

    #[test]
    fn encodes_spaces_hash_percent() {
        let uri = file_uri(Path::new("/tmp/my clips/clip #1 100%.mp4")).unwrap();
        assert_eq!(uri, "file:///tmp/my%20clips/clip%20%231%20100%25.mp4");
    }

    #[test]
    fn encodes_unicode_utf8_bytes() {
        let uri = file_uri(Path::new("/tmp/vidéo/日本語.mp4")).unwrap();
        assert_eq!(
            uri,
            "file:///tmp/vid%C3%A9o/%E6%97%A5%E6%9C%AC%E8%AA%9E.mp4"
        );
    }

    #[test]
    fn rejects_relative_nonexistent_path() {
        assert!(file_uri(Path::new("relative/missing.mp4")).is_err());
    }

    #[test]
    fn formats_uri_list_with_crlf() {
        let payload = uri_list_payload(Path::new("/tmp/my clip.mp4")).unwrap();
        assert_eq!(payload, "file:///tmp/my%20clip.mp4\r\n");
    }

    #[test]
    fn formats_gnome_copied_files_payload() {
        let payload = gnome_copied_files_payload(Path::new("/tmp/my clip.mp4")).unwrap();
        assert_eq!(payload, "copy\nfile:///tmp/my%20clip.mp4");
    }
}

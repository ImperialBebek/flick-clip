//! Share compression engine and platform presets: plans target bitrates,
//! resolution caps, and audio settings for common sharing targets, then
//! transcodes a clip range to H.264/AAC MP4 (via GStreamer) or animated GIF
//! (via `ffmpeg`).

use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

use anyhow::{anyhow, bail, Context, Result};
use gstreamer as gst;
use gstreamer::prelude::*;

use crate::clips;
use crate::encoder::{self, Codec, Encoder};
use crate::gst_util::{capsfilter, has, make};
use crate::trim::{drain_pad, link_audio, path_str, wait_eos};

/// Preset target MB choices offered for Discord.
pub const DISCORD_SIZES_MB: [u32; 3] = [20, 50, 100];

/// Bounds for the Custom preset target size in decimal MB.
pub const CUSTOM_MB_MIN: u32 = 2;
pub const CUSTOM_MB_MAX: u32 = 500;

/// Safety margin applied to `target_mb` (decimal MB, 10^6 bytes) so exported
/// files stay strictly below both `<N> MB` and `<N> MiB` upload limits.
const BUDGET_MARGIN: f64 = 0.94;

/// Target share destination preset.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Platform {
    Discord,
    WhatsApp,
    Telegram,
    X,
    Reddit,
    YouTube,
    Gif,
    Custom,
}

impl Platform {
    /// Every supported preset in UI display order.
    pub const ALL: [Platform; 8] = [
        Platform::Discord,
        Platform::WhatsApp,
        Platform::Telegram,
        Platform::X,
        Platform::Reddit,
        Platform::YouTube,
        Platform::Gif,
        Platform::Custom,
    ];

    /// Stable lowercase identifier.
    pub fn id(self) -> &'static str {
        match self {
            Platform::Discord => "discord",
            Platform::WhatsApp => "whatsapp",
            Platform::Telegram => "telegram",
            Platform::X => "x",
            Platform::Reddit => "reddit",
            Platform::YouTube => "youtube",
            Platform::Gif => "gif",
            Platform::Custom => "custom",
        }
    }

    /// Parses a preset from its lowercase identifier.
    pub fn from_id(id: &str) -> Option<Platform> {
        Self::ALL.into_iter().find(|p| p.id() == id)
    }

    /// Display name shown in the UI.
    pub fn label(self) -> &'static str {
        match self {
            Platform::Discord => "Discord",
            Platform::WhatsApp => "WhatsApp",
            Platform::Telegram => "Telegram",
            Platform::X => "X",
            Platform::Reddit => "Reddit",
            Platform::YouTube => "YouTube",
            Platform::Gif => "GIF",
            Platform::Custom => "Custom",
        }
    }

    /// Short human-readable summary of the preset.
    pub fn description(self) -> &'static str {
        match self {
            Platform::Discord => "H.264 MP4 sized for Discord upload limits",
            Platform::WhatsApp => "H.264 MP4 under 16 MB (max 720p)",
            Platform::Telegram => "H.264 MP4 under 50 MB (max 1080p)",
            Platform::X => "High-compatibility H.264 MP4 (1080p, up to 512 MB)",
            Platform::Reddit => "H.264 MP4 for Reddit video (1080p, up to 100 MB)",
            Platform::YouTube => "High-quality H.264 MP4 at native resolution",
            Platform::Gif => "Animated GIF (480p, 15 fps via ffmpeg)",
            Platform::Custom => "H.264 MP4 sized to a custom MB target",
        }
    }

    /// Filename suffix appended before the extension (e.g. `"_discord"`).
    pub fn suffix(self) -> &'static str {
        match self {
            Platform::Discord => "_discord",
            Platform::WhatsApp => "_whatsapp",
            Platform::Telegram => "_telegram",
            Platform::X => "_x",
            Platform::Reddit => "_reddit",
            Platform::YouTube => "_youtube",
            Platform::Gif => "_gif",
            Platform::Custom => "_custom",
        }
    }

    /// Output file extension without leading dot (`"mp4"` or `"gif"`).
    pub fn extension(self) -> &'static str {
        match self {
            Platform::Gif => "gif",
            _ => "mp4",
        }
    }

    /// Default target size in decimal MB (`1_000_000` bytes), if size-capped.
    pub fn default_target_mb(self) -> Option<u32> {
        match self {
            Platform::Discord => Some(20),
            Platform::WhatsApp => Some(16),
            Platform::Telegram => Some(50),
            Platform::X => Some(512),
            Platform::Reddit => Some(100),
            Platform::YouTube => None,
            Platform::Gif => None,
            Platform::Custom => Some(25),
        }
    }

    /// Maximum output height imposed by the preset itself, if any.
    pub fn max_height(self) -> Option<u32> {
        match self {
            Platform::WhatsApp => Some(720),
            Platform::Telegram | Platform::X | Platform::Reddit => Some(1080),
            Platform::Gif => Some(480),
            Platform::Discord | Platform::YouTube | Platform::Custom => None,
        }
    }

    /// Whether the UI should expose a target size control for this preset.
    pub fn has_size_picker(self) -> bool {
        matches!(self, Platform::Discord | Platform::Custom)
    }

    /// Whether this preset outputs an animated GIF instead of MP4.
    pub fn is_gif(self) -> bool {
        self == Platform::Gif
    }

    /// Maximum video bitrate (kbps) used when quality is not limited by file size.
    fn quality_cap_kbps(self) -> u32 {
        match self {
            Platform::X | Platform::Reddit => 8_000,
            Platform::YouTube => 20_000,
            Platform::Discord | Platform::WhatsApp | Platform::Telegram | Platform::Custom => {
                12_000
            }
            Platform::Gif => 0,
        }
    }
}

/// Planned encoding parameters for a share export.
///
/// `target_mb` uses decimal MB (`1_000_000` bytes) with a 94% budget margin so
/// exported files stay strictly below both `<N> MB` and `<N> MiB`.
#[derive(Clone, Debug, PartialEq)]
pub struct ExportPlan {
    pub platform: Platform,
    pub target_mb: Option<u32>,
    pub estimated_mb: f64,
    pub resolution_label: String,
    pub video_kbps: u32,
    pub audio_kbps: u32,
    pub max_height: Option<u32>,
    pub max_fps: Option<u32>,
    pub warning: Option<String>,
}

/// Outcome of a completed [`export_share`] call.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ShareResult {
    pub path: PathBuf,
    pub bytes: u64,
    pub summary: String,
}

/// Returns a unique output path next to `src` using the preset's suffix and extension.
pub fn output_path(src: &Path, platform: Platform) -> PathBuf {
    let dir = src.parent().unwrap_or_else(|| Path::new("."));
    let stem = src.file_stem().and_then(|s| s.to_str()).unwrap_or("clip");
    clips::unique_path(
        dir,
        &format!("{stem}{}.{}", platform.suffix(), platform.extension()),
    )
}

/// Returns whether an executable `ffmpeg` binary is available in `PATH`.
pub fn gif_available() -> bool {
    let Some(paths) = std::env::var_os("PATH") else {
        return false;
    };
    for dir in std::env::split_paths(&paths) {
        let candidate = dir.join("ffmpeg");
        if is_executable(&candidate) {
            return true;
        }
    }
    false
}

#[cfg(unix)]
fn is_executable(path: &Path) -> bool {
    use std::os::unix::fs::PermissionsExt;
    std::fs::metadata(path).is_ok_and(|m| m.is_file() && (m.permissions().mode() & 0o111 != 0))
}

#[cfg(not(unix))]
fn is_executable(path: &Path) -> bool {
    std::fs::metadata(path).is_ok_and(|m| m.is_file())
}

fn auto_height_for_kbps(video_kbps: u32) -> Option<u32> {
    if video_kbps >= 3_500 {
        None
    } else if video_kbps >= 1_500 {
        Some(720)
    } else if video_kbps >= 700 {
        Some(480)
    } else {
        Some(360)
    }
}

fn effective_height(platform: Platform, video_kbps: u32) -> Option<u32> {
    match (platform.max_height(), auto_height_for_kbps(video_kbps)) {
        (Some(p), Some(a)) => Some(p.min(a)),
        (Some(p), None) => Some(p),
        (None, Some(a)) => Some(a),
        (None, None) => None,
    }
}

fn resolution_label(max_height: Option<u32>) -> String {
    match max_height {
        Some(h) => format!("{h}p"),
        None => "Native".to_owned(),
    }
}

/// Computes video bitrate, audio bitrate, resolution cap, FPS cap, estimated
/// size, and any user-facing warning for an export.
///
/// `target_mb_override` applies to [`Platform::Discord`] and [`Platform::Custom`]
/// (clamped to `1..=500` for Discord and `2..=500` for Custom). `target_mb` uses
/// decimal MB (`1_000_000` bytes) with a 94% budget so outputs stay strictly
/// below both `<N> MB` and `<N> MiB`.
pub fn plan_export(
    platform: Platform,
    target_mb_override: Option<u32>,
    duration_secs: f64,
    has_audio: bool,
) -> ExportPlan {
    let duration = duration_secs.max(0.1);

    if platform == Platform::Gif {
        let warning = if duration > 30.0 {
            Some("GIFs over 30s can be large — consider trimming shorter".to_owned())
        } else {
            None
        };
        return ExportPlan {
            platform,
            target_mb: None,
            estimated_mb: (duration * 0.6).max(0.2),
            resolution_label: "480p".to_owned(),
            video_kbps: 0,
            audio_kbps: 0,
            max_height: Some(480),
            max_fps: Some(15),
            warning,
        };
    }

    let target_mb = match platform {
        Platform::Discord => Some(target_mb_override.unwrap_or(20).clamp(1, CUSTOM_MB_MAX)),
        Platform::Custom => Some(
            target_mb_override
                .unwrap_or(25)
                .clamp(CUSTOM_MB_MIN, CUSTOM_MB_MAX),
        ),
        _ => platform.default_target_mb(),
    };

    let quality_cap_kbps = platform.quality_cap_kbps();
    let (video_kbps, audio_kbps) = if let Some(mb) = target_mb {
        let budget_bytes = (mb as f64) * 1_000_000.0 * BUDGET_MARGIN;
        let total_kbps = (budget_bytes * 8.0) / (duration * 1000.0);
        let audio_kbps = if has_audio {
            let base: u32 = if total_kbps >= 1_200.0 {
                128
            } else if total_kbps >= 600.0 {
                96
            } else {
                64
            };
            let max_audio = (total_kbps * 0.30).floor().max(0.0) as u32;
            base.min(max_audio)
        } else {
            0
        };
        let video_kbps = (total_kbps - audio_kbps as f64)
            .round()
            .clamp(150.0, quality_cap_kbps as f64) as u32;
        (video_kbps, audio_kbps)
    } else {
        let audio_kbps = if has_audio { 160 } else { 0 };
        (quality_cap_kbps, audio_kbps)
    };

    let max_height = effective_height(platform, video_kbps);
    let max_fps = (video_kbps < 1_200).then_some(30);
    let estimated_mb = ((video_kbps + audio_kbps) as f64 * 1000.0 * duration / 8.0) / 1_000_000.0;
    let warning = if video_kbps < 400 {
        Some("Long clip — heavy compression, consider trimming shorter".to_owned())
    } else {
        None
    };

    ExportPlan {
        platform,
        target_mb,
        estimated_mb,
        resolution_label: resolution_label(max_height),
        video_kbps,
        audio_kbps,
        max_height,
        max_fps,
        warning,
    }
}

/// Exports `src`'s `start..end` range to `out` according to `platform` and
/// optional `target_mb`. Writes to a hidden `.part` file and atomically
/// publishes via [`clips::publish`] only on success.
pub fn export_share(
    src: &Path,
    start: f64,
    end: f64,
    mix: &[(f64, bool)],
    platform: Platform,
    target_mb: Option<u32>,
    out: &Path,
) -> Result<ShareResult> {
    if end <= start {
        bail!("empty selection");
    }
    let duration = end - start;
    if platform == Platform::Gif {
        return export_gif(src, start, duration, out);
    }

    let all_muted = !mix.is_empty() && mix.iter().all(|&(vol, mute)| mute || vol <= 0.0);
    let has_audio = !all_muted;
    let mut plan = plan_export(platform, target_mb, duration, has_audio);

    let file_name = out
        .file_name()
        .and_then(|n| n.to_str())
        .context("invalid output path")?;
    let part = out.with_file_name(format!(".{file_name}.part"));
    let _ = std::fs::remove_file(&part);

    let hard_limit_bytes = plan.target_mb.map(|mb| (mb as u64) * 1_000_000);
    let mut bytes = transcode_with_fallback(src, start, end, mix, &plan, all_muted, &part)?;

    // Single overshoot retry for size-capped presets when an encoder runs hot.
    if let Some(limit) = hard_limit_bytes {
        if bytes > limit && plan.video_kbps > 200 {
            let retry_kbps = ((plan.video_kbps as f64) * (limit as f64 / bytes as f64) * 0.88)
                .round()
                .max(150.0) as u32;
            plan.video_kbps = retry_kbps;
            plan.max_height = effective_height(platform, retry_kbps);
            plan.resolution_label = resolution_label(plan.max_height);
            plan.max_fps = (retry_kbps < 1_200).then_some(30);
            let _ = std::fs::remove_file(&part);
            bytes = transcode_with_fallback(src, start, end, mix, &plan, all_muted, &part)?;
        }
    }

    let final_path = match clips::publish(&part, out) {
        Ok(p) => p,
        Err(e) => {
            let _ = std::fs::remove_file(&part);
            return Err(e.into());
        }
    };

    let summary = format!(
        "{:.1} MB · H.264 {}",
        bytes as f64 / 1_000_000.0,
        plan.resolution_label
    );
    Ok(ShareResult {
        path: final_path,
        bytes,
        summary,
    })
}

fn export_gif(src: &Path, start: f64, duration: f64, out: &Path) -> Result<ShareResult> {
    if !gif_available() {
        bail!("GIF export requires ffmpeg in PATH");
    }
    let file_name = out
        .file_name()
        .and_then(|n| n.to_str())
        .context("invalid output path")?;
    let part = out.with_file_name(format!(".{file_name}.part.gif"));
    let _ = std::fs::remove_file(&part);

    let filter = "fps=15,scale=-2:'min(480,ih)':flags=lanczos,split[s0][s1];[s0]palettegen=stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=3";
    let status = Command::new("ffmpeg")
        .arg("-y")
        .arg("-hide_banner")
        .arg("-loglevel")
        .arg("error")
        .arg("-ss")
        .arg(format!("{start:.3}"))
        .arg("-t")
        .arg(format!("{duration:.3}"))
        .arg("-i")
        .arg(src)
        .arg("-vf")
        .arg(filter)
        .arg("-loop")
        .arg("0")
        .arg("-f")
        .arg("gif")
        .arg(&part)
        .output()
        .context("failed to start ffmpeg")?;

    if !status.status.success() {
        let _ = std::fs::remove_file(&part);
        let stderr = String::from_utf8_lossy(&status.stderr);
        let msg = stderr.trim();
        if msg.is_empty() {
            bail!("ffmpeg failed with status {}", status.status);
        } else {
            bail!("ffmpeg failed: {msg}");
        }
    }

    let bytes = std::fs::metadata(&part)
        .context("ffmpeg produced no output file")?
        .len();
    let final_path = match clips::publish(&part, out) {
        Ok(p) => p,
        Err(e) => {
            let _ = std::fs::remove_file(&part);
            return Err(e.into());
        }
    };
    let summary = format!("{:.1} MB · GIF 480p", bytes as f64 / 1_000_000.0);
    Ok(ShareResult {
        path: final_path,
        bytes,
        summary,
    })
}

fn transcode_with_fallback(
    src: &Path,
    start: f64,
    end: f64,
    mix: &[(f64, bool)],
    plan: &ExportPlan,
    all_muted: bool,
    part: &Path,
) -> Result<u64> {
    gst::init()?;
    let candidates: Vec<Encoder> = encoder::candidates(None)
        .into_iter()
        .filter(|e| e.supports(Codec::H264))
        .collect();
    if candidates.is_empty() {
        bail!("no H.264 encoder is installed");
    }

    let mut last_err = None;
    for enc in candidates {
        let _ = std::fs::remove_file(part);
        match transcode_once(src, start, end, mix, plan, all_muted, enc, part) {
            Ok(()) => {
                let bytes = std::fs::metadata(part)
                    .context("encoder produced no output file")?
                    .len();
                if bytes == 0 {
                    last_err = Some(anyhow!("{} produced an empty file", enc.label()));
                    continue;
                }
                return Ok(bytes);
            }
            Err(e) => {
                eprintln!("share transcode ({}) failed: {e:#}", enc.label());
                let _ = std::fs::remove_file(part);
                last_err = Some(e);
            }
        }
    }
    Err(last_err.unwrap_or_else(|| anyhow!("no H.264 encoder succeeded")))
}

#[allow(clippy::too_many_arguments)]
fn transcode_once(
    src: &Path,
    start: f64,
    end: f64,
    mix: &[(f64, bool)],
    plan: &ExportPlan,
    all_muted: bool,
    enc: Encoder,
    out: &Path,
) -> Result<()> {
    let pipeline = gst::Pipeline::with_name("share-export");
    let filesrc = make("filesrc", &[("location", path_str(src)?)])?;
    let demux = make("qtdemux", &[])?;
    let mux = make("mp4mux", &[("faststart", "true")])?;
    let sink = make("filesink", &[("location", path_str(out)?)])?;
    pipeline.add_many([&filesrc, &demux, &mux, &sink])?;
    filesrc.link(&demux)?;
    mux.link(&sink)?;

    let mixer: Arc<Mutex<Option<gst::Element>>> = Arc::default();
    let video_ok = Arc::new(AtomicBool::new(false));
    let gop = if plan.max_fps == Some(30) { 30 } else { 60 };
    let video_kbps = plan.video_kbps;
    let audio_kbps = plan.audio_kbps;
    let max_height = plan.max_height;
    let max_fps = plan.max_fps;

    demux.connect_pad_added({
        let pipeline = pipeline.downgrade();
        let mux = mux.downgrade();
        let mixer = mixer.clone();
        let video_ok = video_ok.clone();
        let mix = mix.to_vec();
        move |_, pad| {
            let name = pad.name().to_string();
            if name.starts_with("video") {
                let (Some(pipeline), Some(mux)) = (pipeline.upgrade(), mux.upgrade()) else {
                    return;
                };
                match link_video_transcode(
                    &pipeline, pad, &mux, enc, video_kbps, gop, max_height, max_fps,
                ) {
                    Ok(()) => video_ok.store(true, Ordering::SeqCst),
                    Err(e) => {
                        eprintln!("share video: {e:#}");
                        drain_pad(&pipeline, pad);
                    }
                }
            } else if !all_muted && audio_kbps > 0 {
                if let Some(i) = name
                    .strip_prefix("audio_")
                    .and_then(|n| n.parse::<usize>().ok())
                {
                    let (Some(pipeline), Some(mux)) = (pipeline.upgrade(), mux.upgrade()) else {
                        return;
                    };
                    if mixer.lock().unwrap().is_none() {
                        match share_audio_out(&pipeline, &mux, audio_kbps) {
                            Ok(m) => *mixer.lock().unwrap() = Some(m),
                            Err(e) => {
                                eprintln!("share audio mix: {e:#}");
                                drain_pad(&pipeline, pad);
                                return;
                            }
                        }
                    }
                    let linked = {
                        let locked = mixer.lock().unwrap();
                        locked.as_ref().map(|m| {
                            let (vol, mute) = mix.get(i).copied().unwrap_or((1.0, false));
                            link_audio(&pipeline, pad, m, vol, mute)
                        })
                    };
                    match linked {
                        Some(Ok(())) => {}
                        Some(Err(e)) => {
                            eprintln!("share {name}: {e:#}");
                            drain_pad(&pipeline, pad);
                        }
                        None => drain_pad(&pipeline, pad),
                    }
                } else if let Some(pipeline) = pipeline.upgrade() {
                    drain_pad(&pipeline, pad);
                }
            } else if let Some(pipeline) = pipeline.upgrade() {
                drain_pad(&pipeline, pad);
            }
        }
    });

    let result = (|| -> Result<()> {
        pipeline.set_state(gst::State::Paused)?;
        let (r, ..) = pipeline.state(gst::ClockTime::from_seconds(20));
        r?;
        if !video_ok.load(Ordering::SeqCst) {
            bail!("clip has no video stream to transcode");
        }
        demux
            .seek(
                1.0,
                gst::SeekFlags::FLUSH | gst::SeekFlags::ACCURATE,
                gst::SeekType::Set,
                gst::ClockTime::from_seconds_f64(start),
                gst::SeekType::Set,
                gst::ClockTime::from_seconds_f64(end),
            )
            .map_err(|e| anyhow!("seek failed: {e}"))?;
        let bus = pipeline.bus().expect("pipeline has a bus");
        loop {
            let Some(msg) = bus.timed_pop_filtered(
                gst::ClockTime::from_seconds(20),
                &[gst::MessageType::AsyncDone, gst::MessageType::Error],
            ) else {
                bail!("timed out re-prerolling after seek");
            };
            match msg.view() {
                gst::MessageView::AsyncDone(_) => break,
                gst::MessageView::Error(e) => {
                    bail!(
                        "{} ({})",
                        e.error(),
                        e.debug().map(|d| d.to_string()).unwrap_or_default()
                    )
                }
                _ => {}
            }
        }
        pipeline.set_state(gst::State::Playing)?;
        wait_eos(&bus, (120.0 + 6.0 * (end - start)) as u64)
    })();
    let _ = pipeline.set_state(gst::State::Null);
    result
}

#[allow(clippy::too_many_arguments)]
fn link_video_transcode(
    pipeline: &gst::Pipeline,
    pad: &gst::Pad,
    mux: &gst::Element,
    enc: Encoder,
    video_kbps: u32,
    gop: u32,
    max_height: Option<u32>,
    max_fps: Option<u32>,
) -> Result<()> {
    let queue = make("queue", &[])?;
    let decode = make("decodebin", &[])?;

    let mut post_decode: Vec<gst::Element> = Vec::new();
    if let Some(fps) = max_fps {
        post_decode.push(make("videorate", &[("drop-only", "true")])?);
        post_decode.push(capsfilter(&format!("video/x-raw(ANY),framerate=[1/1,{fps}/1]"))?);
    }

    let mut enc_chain = enc.elements(Codec::H264, video_kbps, gop, max_height)?;
    if enc == Encoder::X264 {
        if let Some(x264) = enc_chain.last_mut() {
            // For offline share compression, `veryfast` without zerolatency
            // hits target bitrates more cleanly and looks much better at low kbps.
            if x264.find_property("speed-preset").is_some() {
                x264.set_property_from_str("speed-preset", "veryfast");
            }
            if x264.find_property("tune").is_some() {
                x264.set_property_from_str("tune", "0");
            }
        }
    }
    post_decode.extend(enc_chain);
    post_decode.push(make(Codec::H264.parser(), &[])?);
    post_decode.push(capsfilter(Codec::H264.caps())?);

    pipeline.add_many([&queue, &decode])?;
    pipeline.add_many(&post_decode)?;
    queue.link(&decode)?;
    gst::Element::link_many(&post_decode)?;
    post_decode
        .last()
        .unwrap()
        .link(mux)
        .context("mp4mux does not accept the transcoded H.264 video")?;

    let head = post_decode[0].clone();
    decode.connect_pad_added(move |_, dpad| {
        if let Some(caps) = dpad.current_caps() {
            if caps
                .structure(0)
                .is_some_and(|s| s.name().starts_with("video/"))
            {
                let _ = dpad.link(&head.static_pad("sink").unwrap());
            }
        }
    });

    pad.link(&queue.static_pad("sink").unwrap())?;
    for e in [&queue, &decode] {
        e.sync_state_with_parent()?;
    }
    for e in &post_decode {
        e.sync_state_with_parent()?;
    }
    Ok(())
}

fn share_audio_out(
    pipeline: &gst::Pipeline,
    mux: &gst::Element,
    audio_kbps: u32,
) -> Result<gst::Element> {
    let mixer = make("audiomixer", &[])?;
    let conv = make("audioconvert", &[])?;
    let resample = make("audioresample", &[])?;
    let caps = capsfilter("audio/x-raw,rate=48000,channels=2")?;
    let mut chain = vec![mixer.clone(), conv, resample, caps];
    chain.extend(share_audio_encoder(audio_kbps)?);
    chain.push(make("taginject", &[("tags", "title=Mix")])?);
    pipeline.add_many(&chain)?;
    gst::Element::link_many(&chain)?;
    chain
        .last()
        .unwrap()
        .link(mux)
        .context("mp4mux does not accept the mixed audio")?;
    for e in &chain {
        e.sync_state_with_parent()?;
    }
    Ok(mixer)
}

fn share_audio_encoder(kbps: u32) -> Result<Vec<gst::Element>> {
    let bps = kbps.max(32).saturating_mul(1_000).to_string();
    for name in ["fdkaacenc", "avenc_aac", "voaacenc"] {
        if has(name) {
            return Ok(vec![
                make(name, &[("bitrate", &bps)])?,
                make("aacparse", &[])?,
            ]);
        }
    }
    if has("opusenc") {
        return Ok(vec![
            make("opusenc", &[("bitrate", &bps)])?,
            make("opusparse", &[])?,
        ]);
    }
    bail!("no AAC or Opus audio encoder is installed")
}

#[cfg(test)]
mod tests {
    use super::*;

    fn generate_test_mp4(path: &Path, secs: u32) -> Result<()> {
        gst::init()?;
        let pipeline = gst::Pipeline::with_name("share-test-gen");
        let vsrc = make(
            "videotestsrc",
            &[("num-buffers", &(secs * 30).to_string()), ("pattern", "ball")],
        )?;
        let vcaps = capsfilter("video/x-raw,format=I420,width=1280,height=720,framerate=30/1")?;
        let vconv = make("videoconvert", &[])?;
        let venc = make(
            "x264enc",
            &[("speed-preset", "ultrafast"), ("bitrate", "4000"), ("key-int-max", "30")],
        )?;
        let vparse = make("h264parse", &[])?;
        let voutcaps = capsfilter(Codec::H264.caps())?;

        let asrc = make(
            "audiotestsrc",
            &[
                ("wave", "sine"),
                ("samplesperbuffer", "1024"),
                ("num-buffers", &((secs * 48_000) / 1024).to_string()),
            ],
        )?;
        let aconv = make("audioconvert", &[])?;
        let acaps = capsfilter("audio/x-raw,rate=48000,channels=2")?;
        let aenc = crate::capture::audio_encoder()?;

        let mux = make("mp4mux", &[("faststart", "true")])?;
        let sink = make("filesink", &[("location", path_str(path)?)])?;

        pipeline.add_many([&vsrc, &vcaps, &vconv, &venc, &vparse, &voutcaps, &asrc, &aconv, &acaps, &mux, &sink])?;
        pipeline.add_many(&aenc)?;
        gst::Element::link_many([&vsrc, &vcaps, &vconv, &venc, &vparse, &voutcaps, &mux])?;
        gst::Element::link_many([&asrc, &aconv, &acaps])?;
        acaps.link(&aenc[0])?;
        gst::Element::link_many(&aenc)?;
        aenc.last().unwrap().link(&mux)?;
        mux.link(&sink)?;

        pipeline.set_state(gst::State::Playing)?;
        let bus = pipeline.bus().expect("bus");
        let res = wait_eos(&bus, 60);
        let _ = pipeline.set_state(gst::State::Null);
        res
    }

    #[test]
    fn platform_metadata_and_roundtrip() {
        for p in Platform::ALL {
            assert_eq!(Platform::from_id(p.id()), Some(p));
            assert!(p.suffix().starts_with('_'));
            assert!(matches!(p.extension(), "mp4" | "gif"));
        }
        assert_eq!(Platform::Discord.default_target_mb(), Some(20));
        assert_eq!(Platform::WhatsApp.default_target_mb(), Some(16));
        assert_eq!(Platform::WhatsApp.max_height(), Some(720));
        assert_eq!(Platform::Telegram.default_target_mb(), Some(50));
        assert_eq!(Platform::Telegram.max_height(), Some(1080));
        assert_eq!(Platform::X.default_target_mb(), Some(512));
        assert_eq!(Platform::Reddit.default_target_mb(), Some(100));
        assert_eq!(Platform::YouTube.default_target_mb(), None);
        assert_eq!(Platform::Gif.extension(), "gif");
        assert!(Platform::Discord.has_size_picker());
        assert!(Platform::Custom.has_size_picker());
        assert!(!Platform::WhatsApp.has_size_picker());
    }

    #[test]
    fn plan_discord_sizes_and_durations() {
        // Short 10s Discord 20MB: capped at 12 Mbps, Native res, no fps cap.
        let p = plan_export(Platform::Discord, Some(20), 10.0, true);
        assert_eq!(p.target_mb, Some(20));
        assert_eq!(p.video_kbps, 12_000);
        assert_eq!(p.audio_kbps, 128);
        assert_eq!(p.max_height, None);
        assert_eq!(p.resolution_label, "Native");
        assert_eq!(p.max_fps, None);
        assert!(p.warning.is_none());

        // Medium 60s Discord 20MB: ~2507 kbps total -> 128 audio, ~2379 video -> 720p.
        let p = plan_export(Platform::Discord, Some(20), 60.0, true);
        assert_eq!(p.audio_kbps, 128);
        assert!((2_300..=2_450).contains(&p.video_kbps), "{}", p.video_kbps);
        assert_eq!(p.max_height, Some(720));
        assert_eq!(p.resolution_label, "720p");
        assert_eq!(p.max_fps, None);
        assert!(p.warning.is_none());

        // Long 180s Discord 20MB: ~835 kbps total -> 96 audio, ~740 video -> 480p, 30 fps.
        let p = plan_export(Platform::Discord, Some(20), 180.0, true);
        assert_eq!(p.audio_kbps, 96);
        assert!((700..=800).contains(&p.video_kbps), "{}", p.video_kbps);
        assert_eq!(p.max_height, Some(480));
        assert_eq!(p.max_fps, Some(30));
        assert!(p.warning.is_none());

        // Very long 360s Discord 20MB: < 400 kbps -> 360p, 30 fps, warning.
        let p = plan_export(Platform::Discord, Some(20), 360.0, true);
        assert_eq!(p.audio_kbps, 64);
        assert!(p.video_kbps < 400, "{}", p.video_kbps);
        assert_eq!(p.max_height, Some(360));
        assert_eq!(p.max_fps, Some(30));
        assert!(p.warning.is_some());

        // Discord 50 MB & 100 MB at 60s stay Native.
        let p50 = plan_export(Platform::Discord, Some(50), 60.0, true);
        let p100 = plan_export(Platform::Discord, Some(100), 60.0, true);
        assert_eq!(p50.target_mb, Some(50));
        assert_eq!(p50.max_height, None);
        assert_eq!(p100.target_mb, Some(100));
        assert_eq!(p100.video_kbps, 12_000);
        assert!(p50.estimated_mb < 50.0);
        assert!(p100.estimated_mb < 100.0);
    }

    #[test]
    fn plan_other_platforms_and_muted_audio() {
        // Muted audio gives 100% of budget to video.
        let with_audio = plan_export(Platform::Discord, Some(20), 60.0, true);
        let muted = plan_export(Platform::Discord, Some(20), 60.0, false);
        assert_eq!(muted.audio_kbps, 0);
        assert!(muted.video_kbps > with_audio.video_kbps);

        // WhatsApp caps at 16 MB and 720p even for short clips.
        let wa = plan_export(Platform::WhatsApp, None, 10.0, true);
        assert_eq!(wa.target_mb, Some(16));
        assert_eq!(wa.max_height, Some(720));
        assert_eq!(wa.resolution_label, "720p");

        // X & Reddit target 8000 kbps at max 1080p, with 512 / 100 MB caps.
        let x = plan_export(Platform::X, None, 60.0, true);
        assert_eq!(x.video_kbps, 8_000);
        assert_eq!(x.max_height, Some(1080));
        assert_eq!(x.target_mb, Some(512));

        let reddit_long = plan_export(Platform::Reddit, None, 180.0, true);
        assert_eq!(reddit_long.target_mb, Some(100));
        assert!(reddit_long.video_kbps < 8_000);
        assert!(reddit_long.estimated_mb <= 100.0);

        // YouTube is uncapped native 20 Mbps.
        let yt = plan_export(Platform::YouTube, None, 60.0, true);
        assert_eq!(yt.target_mb, None);
        assert_eq!(yt.video_kbps, 20_000);
        assert_eq!(yt.max_height, None);
        assert_eq!(yt.resolution_label, "Native");

        // Custom clamps to 2..=500 MB.
        assert_eq!(plan_export(Platform::Custom, Some(1), 10.0, true).target_mb, Some(2));
        assert_eq!(plan_export(Platform::Custom, Some(999), 10.0, true).target_mb, Some(500));
        assert_eq!(plan_export(Platform::Custom, None, 10.0, true).target_mb, Some(25));

        // GIF warns over 30s.
        let gif_short = plan_export(Platform::Gif, None, 15.0, true);
        assert!(gif_short.warning.is_none());
        assert_eq!(gif_short.max_height, Some(480));
        assert_eq!(gif_short.max_fps, Some(15));
        let gif_long = plan_export(Platform::Gif, None, 31.0, true);
        assert!(gif_long.warning.is_some());
    }

    #[test]
    fn transcodes_discord_and_gif_end_to_end() {
        gst::init().unwrap();
        if !has("x264enc") || !has("h264parse") || !has("mp4mux") || !has("qtdemux") {
            return;
        }
        let dir = std::env::temp_dir().join(format!("flick-share-test-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let src = dir.join("sample_2026-12-20_120000.mp4");
        generate_test_mp4(&src, 2).unwrap();
        let src_dur = clips::mp4_seconds(&src).unwrap();
        assert!(src_dur >= 1.5, "generated clip too short: {src_dur}");

        // Discord 20 MB H.264 MP4 transcode.
        let out_mp4 = output_path(&src, Platform::Discord);
        let res = export_share(
            &src,
            0.0,
            src_dur.min(2.0),
            &[(1.0, false)],
            Platform::Discord,
            Some(20),
            &out_mp4,
        )
        .unwrap();
        assert!(res.path.exists());
        assert!(res.bytes > 0 && res.bytes <= 20 * 1_000_000);
        assert!(res.summary.contains("H.264"), "{}", res.summary);
        let out_dur = clips::mp4_seconds(&res.path).unwrap();
        assert!(
            (out_dur - src_dur.min(2.0)).abs() < 0.35,
            "duration {out_dur} != {}",
            src_dur.min(2.0)
        );

        // GIF export via ffmpeg (only when ffmpeg is installed).
        if gif_available() {
            let out_gif = output_path(&src, Platform::Gif);
            let gif = export_share(
                &src,
                0.0,
                1.5,
                &[],
                Platform::Gif,
                None,
                &out_gif,
            )
            .unwrap();
            assert!(gif.path.exists());
            assert!(gif.bytes > 100);
            assert!(gif.summary.contains("GIF 480p"), "{}", gif.summary);
            let head = std::fs::read(&gif.path).unwrap();
            assert!(head.starts_with(b"GIF8"), "not a valid GIF header");
        }

        let _ = std::fs::remove_dir_all(&dir);
    }
}

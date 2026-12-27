# Changelog

All notable changes to this project are listed here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/).

## [Unreleased]

## [0.4.0] - 2026-12-27

First Windows release. The Linux version works the same as 0.3.0.

### Added
- **Flick for Windows 11 (x64)**, a native WinUI 3 app: download `flick-win-x64.zip`, extract it and open Flick.exe.
  - Finds your game by itself and keeps the last 60 seconds in memory. Alt+S saves them.
  - Hardware encoding, with AV1 preferred and H.264 as the fallback. System audio and microphone are separate tracks.
  - Clip library with a game sidebar, favourites, search, sorting and delete with Undo.
  - Editor with a filmstrip, a waveform and volume for each audio track, trimming, export and Share to...

### Known limits on Windows
- Tested on one PC, with an AMD RX 9060 XT. NVIDIA and Intel GPUs are untested.
- The effect on FPS in a live match has not been measured yet.
- The app is not code signed, so SmartScreen may warn on first launch.

## [0.3.0] - 2026-12-24

First public release.

### Changed (rename)
- The app is now called **Flick**. The command is `flick`, the app menu entry, tray, socket and notifications use the new name, and release files are named `flick-x86_64-linux.tar.gz` and `flick-x86_64.AppImage`.
- Settings (`~/.config/clip-recorder`), state and the thumbnail cache move to `flick` folders the first time it runs. Clips stay where they are.
- Installs of 0.2.x update into Flick as usual: the release also carries copies under the old file names. Run `install.sh` from the new tarball once to replace the old menu and autostart entries. If you used a systemd unit or a compositor keybind, point them at `flick`. The environment variable is now `FLICK_GITHUB_TOKEN`.
- The Alt+S shortcut registered through the desktop portal is registered again under the new app id, so you may be asked to confirm it once.
- The crate is named `flick-rec` (the name `flick` is taken on crates.io); the binary is still `flick`.

### Added
- Share to...: compress a clip for Discord, WhatsApp, Telegram, X, Reddit, YouTube, a custom size or a GIF, then drag the file straight into another app or copy it. GIF export needs `ffmpeg`; copying needs `wl-copy`.
- Up to three extra save keys, each saving only its own length of the buffer, and `flick save --last <SECS>`.
- Buffer lengths up to 10 minutes, a frame rate choice up to 144 fps, and recording downscaled to 1440p, 1080p or 720p.
- Library sorting, favourites, a clip file name template, and automatic cleanup by age or folder size (to the Trash; favourites are kept).
- On Hyprland, the save keys are bound at runtime, with a warning if they clash with your own binds.
- Library redesign: a game sidebar (collapse it with the header button or Ctrl+B), game names and icons from Steam and `.desktop` files, and smooth transitions when the clip grid reflows.
- Trim and export: cut a clip to a range and save it as a new MP4 without touching the original.
- Trash with Undo: every delete asks first, moves clips to the Trash, and shows a 6 second Undo toast.
- AV1 recording on GPUs that can encode it (clips come out about 40% smaller at the same quality), with H.264 as the fallback. The library shows which codec is in use and lets you switch back to H.264.
- MIT license, `CONTRIBUTING.md`, a bug report form, and a `docs/` folder (installing, usage, configuration, how it works, troubleshooting).

### Changed
- The update check no longer reads `GITHUB_TOKEN`, `GH_TOKEN` or `gh auth token`. It stays anonymous unless you set `FLICK_GITHUB_TOKEN` yourself.
- The README is shorter; details moved to `docs/`.

### Fixed
- Dragging a selection box over clips that are still moving now picks the right cards.
- Trim exports are written under a temporary name and never replace an existing clip.
- Undo cleans up leftover placeholders when a clip can't be restored across drives.
- Only regular `.mp4` files are treated as clips.

## [0.2.3] - 2026-11-22

### Changed
- Faster AMD VA-API encode preset with a single reference frame, so recording is lighter on AMD GPUs.

## [0.2.2] - 2026-11-22

### Fixed
- The 60 fps cap now holds on KDE captures that deliver a variable frame rate.
- AMD bitrates are calibrated so clips land on the chosen quality preset.

### Changed
- Lower bitrate presets.

## [0.2.1] - 2026-11-22

### Fixed
- Games running through Proton with native PipeWire audio are now recorded in the Game track.

## [0.2.0] - 2026-11-21

### Added
- Separate audio tracks per source: Game, Voice chat, Other apps, and your microphone.
- A built-in video player in the library.
- Multi-select and bulk delete in the library.
- An AppImage that updates itself.
- On KDE, record the game's own window. First-run onboarding.

### Fixed
- Tray and window behavior fixes.

## [0.1.1] - 2026-11-20

### Fixed
- Restarting after an update no longer ties the new recorder to the terminal, and keeps your launch arguments.
- Systemd-launched recorders restart through `systemctl`.
- The GitHub token is passed to `curl` on stdin instead of the command line.

## [0.1.0] - 2026-11-20

### Added
- First tagged build: rolling in-RAM buffer of encoded video and audio, saved to MP4 with Alt+S without re-encoding.
- Screen capture through the xdg-desktop-portal ScreenCast API and PipeWire, with hardware encoder fallback.
- Tray icon, clips library, release workflow, install script and updater.

[Unreleased]: https://github.com/ImperialBebek/flick-clip/compare/v0.4.0...HEAD
[0.4.0]: https://github.com/ImperialBebek/flick-clip/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/ImperialBebek/flick-clip/compare/v0.2.3...v0.3.0
[0.2.3]: https://github.com/ImperialBebek/flick-clip/compare/v0.2.2...v0.2.3
[0.2.2]: https://github.com/ImperialBebek/flick-clip/compare/v0.2.1...v0.2.2
[0.2.1]: https://github.com/ImperialBebek/flick-clip/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/ImperialBebek/flick-clip/compare/v0.1.1...v0.2.0
[0.1.1]: https://github.com/ImperialBebek/flick-clip/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/ImperialBebek/flick-clip/releases/tag/v0.1.0

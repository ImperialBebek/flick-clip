# Changelog

All notable changes to this project are listed here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/).

## [Unreleased]

## [0.3.0] - 2026-12-24

First public release.

### Added
- Share to...: compress a clip for Discord, WhatsApp, Telegram, X, Reddit, YouTube, a custom size or a GIF, then drag the file straight into another app or copy it. GIF export needs `ffmpeg`; copying needs `wl-copy`.
- Trim and export: cut a clip to a range and save it as a new MP4 without touching the original.
- Up to three extra save keys, each saving its own length of the buffer, and `flick save --last <SECS>`.
- Buffer lengths up to 10 minutes, frame rates up to 144 fps, and recording downscaled to 1440p, 1080p or 720p.
- AV1 recording on GPUs that can encode it (clips are about 40% smaller at the same quality), with H.264 as the fallback or by choice.
- Redesigned library: a game sidebar (Ctrl+B collapses it), game names and icons, sorting and favourites.
- Trash with Undo: deleting asks first, moves clips to the Trash and can be undone for 6 seconds.
- Clip file name template, and automatic cleanup by age or folder size (favourites are kept).
- A short sound when a clip saves.
- Hyprland: the save keys are bound for you, with a warning if they clash with your own binds.

### Changed
- The app is now called **Flick**, and the command is `flick`. Settings move over on first run and your clips stay where they are.
- The update check no longer uses `GITHUB_TOKEN`, `GH_TOKEN` or `gh` credentials. Set `FLICK_GITHUB_TOKEN` if you want one.

### Upgrading from 0.2.x
Update the way you always do. Your clips and settings stay.

If you installed with `install.sh`, run it once more from the new download. This gives you the `flick` command and renames the app menu and startup entries:

```sh
curl -LO https://github.com/ImperialBebek/flick-clip/releases/latest/download/flick-x86_64-linux.tar.gz
tar -xzf flick-x86_64-linux.tar.gz
./flick/install.sh
```

Then open Flick from your app menu. Linux may ask you to allow the Alt+S shortcut again.

AppImage users can skip the commands.

Set up your own shortcut or service that runs `clip-recorder`? Change it to `flick`.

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

[Unreleased]: https://github.com/ImperialBebek/flick-clip/compare/v0.3.0...HEAD
[0.3.0]: https://github.com/ImperialBebek/flick-clip/compare/v0.2.3...v0.3.0
[0.2.3]: https://github.com/ImperialBebek/flick-clip/compare/v0.2.2...v0.2.3
[0.2.2]: https://github.com/ImperialBebek/flick-clip/compare/v0.2.1...v0.2.2
[0.2.1]: https://github.com/ImperialBebek/flick-clip/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/ImperialBebek/flick-clip/compare/v0.1.1...v0.2.0
[0.1.1]: https://github.com/ImperialBebek/flick-clip/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/ImperialBebek/flick-clip/releases/tag/v0.1.0

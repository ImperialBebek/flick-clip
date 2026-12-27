# Flick on Windows 11

The Windows port runs as an unpackaged x64 WinUI 3 app. It uses the Windows App SDK and .NET 8, with a separate recording library and a bundled FFmpeg process. Linux builds are unchanged.

## Record a clip

1. Download `flick-win-x64.zip` from the [latest release](https://github.com/ImperialBebek/flick-clip/releases/latest). Extract all of it to a folder you will keep, and open Flick.exe there. The app is not code signed, so SmartScreen may warn the first time: choose **More info**, then **Run anyway**.
2. Start a game. Flick looks for one from the moment it opens, starts buffering when it finds it and shows a notification. The buffer is freed when the game closes.
3. Press **Alt+S** to save the last 60 seconds to Videos\\Clips.

The sidebar lists all clips, favorites and one entry per game. The status at the right of the title bar shows what Flick is doing. Select it to save a clip, pause or resume. Closing the window normally leaves Flick in the tray. Choose Quit there to end the session.

## Watch, trim and share

Click a clip to open it. The timeline shows the video and every audio track under one playhead. Drag the red handles, or press **I** and **O**, to choose a range. Each track has its own mute and volume.

- **Export** saves the range next to the original as a new clip. Video is copied without re-encoding, so the start lands on a keyframe. Audio tracks are mixed into one at the volumes you set.
- **Share** makes a copy that fits a platform's size limit, ready to drag or paste into a chat.

## What gets recorded

By default Flick records the monitor the game is on, including overlapping windows and notifications, and only while a game is running. **Game window only** confines video to the game's window. Turn off **Record only while a game is running** to keep recording the display between games. System audio and the default microphone are separate tracks. Disable either in Settings. Startup at login is opt-in. Cleanup is off by default. Use a dedicated output folder because retention limits can include other MP4 files.

## Build from source

Use PowerShell on Windows 11 x64 with the .NET 8 SDK. The initial build needs NuGet access and downloads a SHA-256 checked FFmpeg 9.1 essentials archive from [Gyan's FFmpeg builds](https://github.com/GyanD/codexffmpeg/releases/tag/9.1). FFmpeg is a separate GPLv3 program. Its license and a link to its source are included as FFmpeg-LICENSE.txt and FFmpeg-README.txt, and must stay in any package you share.

```powershell
.\windows\Build.ps1 -Zip -Install -Launch
dotnet run --project windows/Support.Tests -c Release
dotnet test windows/Recorder.Tests -c Release
dotnet run --project windows/Library.Tests -c Release
```

The optional Windows audio routing test plays a quiet tone through ffplay. To include it, set `$env:FLICK_TEST_LOOPBACK = '1'` and add `$env:LOCALAPPDATA\FlickDev\media\bin` to PATH for the test session. It captures only the test player's process audio in memory.

The optional install switch creates a per-user copy and a Start menu shortcut. Builds are written to timestamped directories under windows/artifacts. Keep the PRI, XBF, runtime and media tools next to the executable. The packaged build does not require a separate .NET SDK. An existing instance needs to quit before a replacement is launched.

## Command line

```powershell
.\Flick.exe --help | Out-String
.\Flick.exe run --background
.\Flick.exe status | Out-String
.\Flick.exe save --last 15 | Out-String
.\Flick.exe pause | Out-String
.\Flick.exe resume | Out-String
.\Flick.exe library
.\Flick.exe quit | Out-String
```

PowerShell pipelines wait for output from the graphical executable. Run a synthetic session with `--test-source --no-hotkey --output <directory>` while Flick is closed. Local settings live under `%LOCALAPPDATA%\Flick`. The optional daily check requests the latest GitHub release. A Windows update is offered only when the release includes flick-win-x64.zip. The update command verifies the asset digest and stages a versioned copy under LocalAppData.

## Recording and performance

### Uncapped GPU benchmark

With the recorder stopped and FFmpeg on PATH, run the following commands from the repository root. This opens a 1920×1080 OpenGL workload with vertical sync disabled. It captures the game monitor, system audio and microphone into RAM during the recording intervals. No clips are saved. Press Esc to cancel. Run it on the same monitor as the detected game.

```powershell
$env:PATH = "$env:LOCALAPPDATA\FlickDev\media\bin;$env:PATH"
dotnet run -c Release --project windows/Benchmark -- --capture
```

The benchmark alternates between groups of paused and recording samples with two seconds of warmup before each six-second measurement. It reports average render throughput and 99th-percentile frame time for each interval. The recorder status can name a game open in the background. Frame counts come from the benchmark itself.

On the development RX 9060 XT, the three baseline samples averaged 135.78 FPS and the three recording samples averaged 133.97 FPS with AV1 and a 60-second buffer. The observed 1.33% loss applies only to this synthetic workload. The 99th-percentile frame times ranged from 12.93 to 13.16 ms paused and 13.20 to 13.66 ms recording.

### Capture and game measurement

The default is 60 seconds at up to 1080p60. The AMD capture path uses Windows Graphics Capture with Desktop Duplication fallback for monitors, Direct3D textures, AMF scaling and hardware encoding. AV1 is preferred with H.264 fallback. Auto selection may fall back to CPU encoding if no hardware encoder starts. Choose an explicit hardware backend to prevent this. Encoded video and PCM audio stay in memory until save. Saving aligns to the preceding keyframe and muxes video without re-encoding. The resulting clip can be slightly longer than requested.

For a repeatable Fortnite measurement, run `Flick.exe pause` first and keep a steady scene in the foreground. Use the official [PresentMon 2.6.1 x64 tool](https://github.com/GameTechDev/PresentMon/releases/tag/v2.6.1) with `windows\Measure-Fortnite.ps1 -PresentMon <path>`. Approve its trace prompt. The script measures four intervals in paused, recording, paused, recording order. It discards warmup intervals and leaves the recorder paused. Compare the same scene and cap across runs. A lobby measurement cannot establish the cost in a live match.

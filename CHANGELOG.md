# Changelog

## 0.2.1 — Installation reliability (2026-12-21, preview)

- Bundle a minimal LGPL shared FFmpeg build from the same pinned upstream source revision. No daily-build FFmpeg download is required for normal installation; the release supplies corresponding source, build recipe and a hash-verified recovery archive.
- Keep Google's official Android Platform-Tools download and SDK terms consent. No changes to mirroring policy, protocol, key mappings or user profiles.

## 0.2.0 — Unified low-latency auto-tuning (2026-12-21, experimental preview)

Offline regression verified; maintainer reported completing a local test. No quantitative 0.2.0 physical-device benchmark was supplied, and no latency guarantee is made; v0.1.2 measurements predate these changes.

### Changed
- A single **저지연 자동 조절** (low-latency auto-tuning) setting, on by default, replaces the separate thermal, delay and Wi-Fi adaptive toggles.
- In-session capture adaptation now uses frame-relative phone and transport telemetry together with GPU/thermal state. Link congestion is handled mainly by lowering bitrate; handset pressure mainly by lowering FPS and resolution; recovery is staged.
- The automatic Wi-Fi profile now sets a starting cap of 1280 px / 60 FPS / 6 Mbps instead of a fixed launch bitrate with delay-only stepping (USB settings unchanged).
- Mouse and WASD logical holds persist across video transitions; automated playback (macros, auto-click) is still cancelled for safety.
- App, `flow.dll` and server are now version-matched as a pair. The video wire format is NAR3 only.

### Added
- Control message type 20: atomic configuration request with acknowledgement (the acknowledged value is the configured limit, not measured FPS), and type 21: sync.
- Optional stream recovery at a verified IDR frame with parameter sets; queue and rolling diagnostics.
- Optional **최신 프레임** (latest-frame) experiment, off by default, using SurfaceTexture with extra GPU cost on the phone.

### Unchanged
- GameManager intervention remains USB-only and requires its own explicit permission, separate from auto-tuning.

### Modified server files
`Options.java`, `opengl/OpenGLRunner.java`, `control/Controller.java`, `control/ControlMessageReader.java`, `control/ControlMessage.java`, `video/ScreenCapture.java`, `video/SurfaceCapture.java`, `video/SurfaceEncoder.java`, `device/Streamer.java`.

## 0.1.2 — Wi-Fi local-network connectivity

- Android 11+ wireless debugging pairing, mDNS discovery, manual private IPv4 endpoint connection and remembered last address; pairing codes are never saved.
- Wi-Fi-only low-latency profile: maximum 1280/60fps/6Mbps, sustained relative link-delay adaptation to 1080/720 and 40/30fps, staged 30-second recovery. USB settings remain unchanged.
- No automatic device-side debugging changes. Actual wireless session performance remains network-dependent.

## 0.1.1 — Simplified first-run installation

- Self-contained Windows x64 deployment with .NET 10.0.16 Desktop Runtime.
- First launch downloads pinned official Android Platform-Tools and LGPL FFmpeg automatically, after Android SDK terms consent when needed; verifies archive and file SHA-256 before installation.
- Retry through Refresh, reuse installed dependencies on subsequent runs, no manual PowerShell configuration.

## 0.1.0 — Initial public preview

- Renamed the prototype to admirroring; separate app identity and production data folder.
- Windows USB mirroring with D3D11VA decoding/fallback, PC audio and responsive relative-delay diagnostics.
- Thermal/GPU-aware control of mirroring resolution/capture FPS and supported Android foreground-game FPS requests.
- Visual key placement, movement and camera sticks, auto-click, touch sequence recording and editing, named macro presets, optional repeat-until-extra-input and toolbar cancellation.
- Android Recent Apps, Back, Home, screen power, fullscreen, native profile and basic QtScrcpy keymap import.
- Updated the public build to .NET 10 LTS. Separately installed FFmpeg and SDK Platform-Tools, with pinned dependency verification and third-party notices.
- Experimental release; no claim of universal device compatibility or measured end-to-end performance superiority.

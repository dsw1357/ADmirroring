# Changelog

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

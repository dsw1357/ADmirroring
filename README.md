# admirroring

**Adaptive Android USB / Wi-Fi mirroring and input control for Windows.**

[한국어](README.ko.md) · [Installation](INSTALL.md) · [Build from source](BUILD.md) · [License](LICENSE)

admirroring is an experimental, desktop-first Android mirroring client built for interactive gaming and other latency-sensitive tasks. It combines a WPF interface, a Rust session/control engine, dynamic FFmpeg decoding and a Direct3D 11 video path with a modified [scrcpy](https://github.com/Genymobile/scrcpy) server. Android debugging is required; root is not required for ordinary mirroring.

![admirroring connection settings (example device)](docs/images/settings.png)

![GPU headroom mode](docs/images/gpu-headroom.png)

## Features

- **Secure local Wi-Fi:** Android 11+ wireless debugging pairing, mDNS connection service discovery, manual private IPv4 connection/reconnection and an automatic Wi-Fi starting profile. No root, USB-to-TCP conversion or exposed public debug port.

- **Low-latency auto-tuning (저지연 자동 조절, on by default):** one unified setting replaces the separate thermal, delay and Wi-Fi adaptive toggles of earlier versions. It combines frame-relative phone and transport telemetry with GPU and thermal state to adapt capture within a session. Link congestion is handled mainly by lowering bitrate; handset pressure (GPU/thermal) is handled mainly by lowering FPS and resolution. Quality is restored in stages after sustained recovery. GPU/thermal telemetry is optional and device-dependent.
- **Game-aware control (USB only):** detect the foreground game automatically. Where Android GameManager supports it, the app can request a game FPS cap, but only after you grant the separate, explicit game-intervention permission, which stays independent of auto-tuning. Owned settings are restored on stop or app transition. Game rendering and capture FPS are separate.
- **Latest-frame experiment (최신 프레임, off by default):** an optional mode that uses a SurfaceTexture path on the phone. It adds extra GPU cost on the handset and may not help on every device; leave it off unless you are testing it.
- **Direct3D 11 hardware decode:** D3D11VA/Direct3D 11 path on compatible Windows hardware, with a software fallback; bounded video/control queues and rolling diagnostics. Optional stream recovery resumes only at a verified IDR frame together with its parameter sets.
- **Visual key mapping:** place tap targets on the mirrored image, configure a WASD movement stick and a separate configurable camera stick, show or hide the hit-test-transparent overlay. Held mouse buttons and WASD movement are kept as logical holds across video transitions (for example a resolution or FPS change); automated playback (macros and auto-click) is still cancelled at such transitions for safety.
- **Auto-click:** integer interval from 1 to 60,000 ms, toggle start/stop, bounded queue to avoid command buildup.
- **Touch macros:** record clicks/drags and mapped-key touch events, edit down/up/move and per-step delays, use independent touch pointers, save named presets, optionally repeat until additional input or cancellation. A toolbar cancel button appears during execution. Recording sends no touches to the phone unless the live-record option is explicitly enabled.
- **Other controls:** PC audio playback, screen on/off, fullscreen, topmost, Home, Back, Recent Apps; import basic QtScrcpy click and WASD-steering mappings.

![Touch macro editor with synthetic demonstration data](docs/images/touch-macro.png)

## Requirements

| Component | Requirement |
| --- | --- |
| PC | Windows 11 x64 recommended; compatible Direct3D 11 graphics driver |
| Runtime | .NET 10 Desktop Runtime bundled; no separate installation |
| Android | Android 10+ USB, Android 11+ Wi-Fi; supported H.264 encoder |
| Connection | USB data cable or trusted local Wi-Fi/LAN with Android wireless debugging |
| External dependencies | Android Platform-Tools downloaded and SHA-256 verified on first run; FFmpeg included |

Version 0.1.2 was physically tested (before the 0.2.0 changes; 0.2.0 local test completed according to the maintainer, without quantitative physical-device results) on a Galaxy Z Fold7 over USB and on an authorized local Wi-Fi debugging connection (short stream test). Common portrait/landscape aspect ratios were verified using the same server size algorithm. Other physical devices, Android versions and encoder combinations need individual testing. The interface is currently primarily Korean.

## Download and install

1. Download the Windows x64 ZIP from [Releases](../../releases) and extract the **entire** archive to a writable local folder.
2. Double-click **admirroring.exe**. The .NET 10 Desktop Runtime is bundled.
3. On first run, review and accept the Android SDK terms in the app if ADB is missing. The app downloads pinned official Platform-Tools from Google, verifies the archive and file SHA-256, and installs only the required files. The compatible LGPL FFmpeg shared libraries are already included, so no FFmpeg download is needed for normal installation. No PowerShell, administrator privileges, separate runtime installation or manual DLL copying is required.
4. Connect your phone using an authorized USB debugging connection and click Start mirroring. Later launches reuse installed libraries; refresh retries a failed download. Internet is required only if dependencies are missing.

The GitHub archive deliberately omits ADB binaries under Android SDK terms. A normal first run downloads about 8.2 MB of Platform-Tools; see [INSTALL.md](INSTALL.md) for details and offline/manual alternatives. The modified scrcpy server and corresponding source are included.

## Wi-Fi connection (Android 11+)

Enable Wireless debugging on the phone on a trusted local network, then open Wi-Fi connection in the app. Enter the pairing-code screen address and six digits once; use the different connection address from the main wireless-debugging screen or choose a discovered service. The app remembers only the last connection endpoint, never the pairing code. If mDNS is unavailable or the port changes, enter the current connection endpoint manually. Close the USB session normally before switching transport; close the wireless session and disable wireless debugging when finished. Wi-Fi retains GPU telemetry and adaptive capture but deliberately does not write device-side GameManager settings because wireless ADB endpoint identities may change.

With low-latency auto-tuning enabled, the automatic Wi-Fi profile starts capture at no more than 1280 pixels on the long side / 60 FPS / 6 Mbps without changing USB settings. From that starting cap, the session adapts: congestion on the link lowers bitrate first, while handset pressure lowers FPS and resolution, and recovery is staged. This is not an end-to-end latency guarantee. Actual throughput and game rendering rate depend on the device and network.

![Wi-Fi setup](docs/images/wifi.png)

## Run

1. Enable Developer options and USB debugging on Android, connect via USB and approve the RSA prompt.
2. Refresh devices, select the authorized device, choose the desired resolution, FPS and bitrate, then start mirroring.
3. Low-latency auto-tuning is on by default and can be turned off in settings. For USB games, GameManager intervention needs its separate permission, and the optional latest-frame experiment is off by default. Open **키 편집** (key editor) to place touch bindings and camera/movement sticks.
4. Open **터치 매크로** (touch macro) beside key editing to record or edit a sequence. Save a named preset, optionally assign a non-conflicting trigger key and enable repeat; direct manual input, Esc or the cancel button stops it.
5. Stop the session normally to release input state and restore any game configuration the app owns.

## Limitations and responsible use

- Frame-relative delay and the other telemetry are internal stream indicators, **not** measured end-to-end input latency. No latency guarantee is made, and comparative performance is not established by controlled benchmarks. The only physical measurements in these documents were made on v0.1.2 and predate the 0.2.0 changes; no quantitative physical-device measurements for 0.2.0 are documented.
- The application, `flow.dll` and the bundled modified server must come from the same release build; mixing versions is unsupported. The video stream uses NAR3 framing only.
- The latest-frame experiment adds SurfaceTexture GPU cost on the phone and is off by default.
- Qualcomm KGSL telemetry is optional and device-dependent; missing data is shown as unknown. GameManager interventions require supported games/platforms. A 40 FPS request is not a guarantee of 40 FPS; a game backbuffer change may need a restart.
- Capture resizing preserves image proportions with encoder alignment, not the game's actual internal render resolution. Key locations may need adjustment between orientations or different game layouts.
- 1 ms configuration granularity does not guarantee a physical 1 ms click rate. Operating-system scheduling, USB/Wi-Fi transport, touch processing and game frame sampling impose limits.
- USB and Android 11+ Wi-Fi, one device per application, Windows only. Multi-device group control, device-camera capture, general screen recording, file transfer and clipboard synchronization are not implemented.
- Use automation only where you have permission and in accordance with the relevant app/game rules. No root, anti-cheat bypass or thermal-limit bypass is provided.
- Experimental, unsigned release. Verify the release checksums and review the source. No warranty.

## Build, tests and contribution

[BUILD.md](BUILD.md) documents Windows and Android toolchain layout and the offline checks. No account-specific files, phone serials, personal settings or user presets are included. See [CHANGELOG.md](CHANGELOG.md) for release history (0.2.1 installation reliability preview). Please report reproducible issues with app version, Android model/OS, capture resolution/FPS and whether low-latency auto-tuning is enabled; remove serial numbers, personal information and private logs.

## License and acknowledgments

The original admirroring source is licensed under [Apache License 2.0](LICENSE), which permits use, modification and redistribution, including commercial use, subject to its conditions. The modified Genymobile scrcpy server is also Apache-2.0; its copyright and modification notices are preserved. admirroring is an independent client, not an official scrcpy or QtScrcpy release.

- [Genymobile/scrcpy](https://github.com/Genymobile/scrcpy/tree/v3.3.3) — base Android server and protocol.
- [barry-ran/QtScrcpy](https://github.com/barry-ran/QtScrcpy) — inspiration and public key-mapping format reference. No QtScrcpy executable or Qt library is bundled.
- This software dynamically uses [FFmpeg](https://ffmpeg.org/) under LGPL-3.0-or-later (the pinned build uses `--enable-version3`). The four dynamically linked FFmpeg DLLs are built from unmodified upstream source. [Corresponding FFmpeg source](https://github.com/dsw1357/ADmirroring/releases/download/v0.2.1/ffmpeg-v0.2.1-corresponding-source.tar.gz) and the [build recipe and notices](THIRD_PARTY_NOTICES.md) are available from this distribution. Compatible replacement DLLs are permitted.

# admirroring

**Adaptive Android USB mirroring and input control for Windows.**

[한국어](README.ko.md) · [Installation](INSTALL.md) · [Build from source](BUILD.md) · [License](LICENSE)

admirroring is an experimental, desktop-first Android mirroring client built for interactive gaming and other latency-sensitive tasks. It combines a WPF interface, a Rust session/control engine, dynamic FFmpeg decoding and a Direct3D 11 video path with a modified [scrcpy](https://github.com/Genymobile/scrcpy) server. Android debugging is required; root is not required for ordinary mirroring.

![admirroring connection settings (example device)](docs/images/settings.png)

![GPU headroom mode](docs/images/gpu-headroom.png)

## Features

- **Adaptive GPU headroom:** monitor supported Android GPU load, frequency cap, thermal state and relative delay. Reduce capture resolution and FPS in stages, and gradually regain mirroring quality after sustained recovery.
- **Game-aware control:** detect the foreground game automatically; where Android GameManager supports it, request a game FPS cap using the current mode, and safely restore owned settings on stop or app transition. Game rendering and capture FPS are separate.
- **Direct3D 11 hardware decode:** D3D11VA/Direct3D 11 path on compatible Windows hardware, with a software fallback; bounded video/control queues and relative-delay diagnostics.
- **Visual key mapping:** place tap targets on the mirrored image, configure a WASD movement stick and a separate configurable camera stick, show or hide the hit-test-transparent overlay.
- **Auto-click:** integer interval from 1 to 60,000 ms, toggle start/stop, bounded queue to avoid command buildup.
- **Touch macros:** record clicks/drags and mapped-key touch events, edit down/up/move and per-step delays, use independent touch pointers, save named presets, optionally repeat until additional input or cancellation. A toolbar cancel button appears during execution. Recording sends no touches to the phone unless the live-record option is explicitly enabled.
- **Other controls:** PC audio playback, screen on/off, fullscreen, topmost, Home, Back, Recent Apps; import basic QtScrcpy click and WASD-steering mappings.

![Touch macro editor with synthetic demonstration data](docs/images/touch-macro.png)

## Requirements

| Component | Requirement |
| --- | --- |
| PC | Windows 11 x64 recommended; compatible Direct3D 11 graphics driver |
| Runtime | .NET 10 Desktop Runtime bundled; no separate installation |
| Android | Android 10+ baseline; USB debugging and a supported H.264 encoder |
| USB | USB data cable, accept the device's debugging authorization prompt |
| External dependencies | Automatically downloaded and SHA-256 verified on first run (internet required) |

The application was physically tested on a Galaxy Z Fold7. Common portrait/landscape aspect ratios were verified using the same server size algorithm. Other physical devices, Android versions and encoder combinations need individual testing. The interface is currently primarily Korean.

## Download and install

1. Download the Windows x64 ZIP from [Releases](../../releases) and extract the **entire** archive to a writable local folder.
2. Double-click **admirroring.exe**. The .NET 10 Desktop Runtime is bundled.
3. On first run, review and accept the Android SDK terms in the app if ADB is missing. The app downloads the pinned official Platform-Tools and LGPL FFmpeg packages directly from their distributors, verifies SHA-256, and installs only the required files into its folder. No PowerShell, administrator privileges, separate runtime installation or manual DLL copying is required.
4. Connect your phone using an authorized USB debugging connection and click Start mirroring. Later launches reuse installed libraries; refresh retries a failed download. Internet is required only if dependencies are missing.

The GitHub archive deliberately omits the separately distributed ADB and FFmpeg binaries. Automatic setup downloads about 91 MB; see [INSTALL.md](INSTALL.md) for details and offline/manual alternatives. The modified scrcpy server and corresponding source are included.

## Run

1. Enable Developer options and USB debugging on Android, connect via USB and approve the RSA prompt.
2. Refresh devices, select the authorized device, choose the desired resolution, FPS and bitrate, then start mirroring.
3. For games, optionally enable GPU headroom mode under advanced settings. Open **키 편집** (key editor) to place touch bindings and camera/movement sticks.
4. Open **터치 매크로** (touch macro) beside key editing to record or edit a sequence. Save a named preset, optionally assign a non-conflicting trigger key and enable repeat; direct manual input, Esc or the cancel button stops it.
5. Stop the session normally to release input state and restore any game configuration the app owns.

## Limitations and responsible use

- Relative delay is an internal stream-delay indicator, **not** measured end-to-end input latency. Comparative performance is not established by controlled benchmarks.
- Qualcomm KGSL telemetry is optional and device-dependent; missing data is shown as unknown. GameManager interventions require supported games/platforms. A 40 FPS request is not a guarantee of 40 FPS; a game backbuffer change may need a restart.
- Capture resizing preserves image proportions with encoder alignment, not the game's actual internal render resolution. Key locations may need adjustment between orientations or different game layouts.
- 1 ms configuration granularity does not guarantee a physical 1 ms click rate. Operating-system scheduling, USB transport, touch processing and game frame sampling impose limits.
- USB, one device per application, Windows only in this initial release. Wireless pairing UI, multi-device group control, device-camera capture, general screen recording, file transfer and clipboard synchronization are not implemented.
- Use automation only where you have permission and in accordance with the relevant app/game rules. No root, anti-cheat bypass or thermal-limit bypass is provided.
- Experimental, unsigned release. Verify the release checksums and review the source. No warranty.

## Build, tests and contribution

[BUILD.md](BUILD.md) documents Windows and Android toolchain layout and the offline checks. No account-specific files, phone serials, personal settings or user presets are included. See [CHANGELOG.md](CHANGELOG.md) for the initial release. Please report reproducible issues with app version, Android model/OS, capture resolution/FPS and whether adaptive control is enabled; remove serial numbers, personal information and private logs.

## License and acknowledgments

The original admirroring source is licensed under [Apache License 2.0](LICENSE), which permits use, modification and redistribution, including commercial use, subject to its conditions. The modified Genymobile scrcpy server is also Apache-2.0; its copyright and modification notices are preserved. admirroring is an independent client, not an official scrcpy or QtScrcpy release.

- [Genymobile/scrcpy](https://github.com/Genymobile/scrcpy/tree/v3.3.3) — base Android server and protocol.
- [barry-ran/QtScrcpy](https://github.com/barry-ran/QtScrcpy) — inspiration and public key-mapping format reference. No QtScrcpy executable or Qt library is bundled.
- This software dynamically uses [FFmpeg](https://ffmpeg.org/) under LGPL-3.0-or-later (the pinned build uses `--enable-version3`). FFmpeg is separately downloaded by the end user; see [third-party notices](THIRD_PARTY_NOTICES.md) for exact source, build and license information.

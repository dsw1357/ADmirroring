# admirroring v0.2.1 — installation reliability (preview)

The Windows ZIP now includes LGPL FFmpeg DLLs built from the pinned upstream revision. No expiring nightly FFmpeg download for a normal installation. Android Platform-Tools still downloads from Google after SDK terms consent. The matching [FFmpeg source](https://github.com/dsw1357/ADmirroring/releases/download/v0.2.1/ffmpeg-v0.2.1-corresponding-source.tar.gz), build recipe and recovery ZIP are provided. Mirroring and controls are unchanged; see VERIFICATION.md for the patch regression. The 0.2.0 release notes follow.

# admirroring v0.2.0 — unified low-latency auto-tuning (experimental preview)

Offline integration checks passed (see VERIFICATION.md). Maintainer reported completing a local test on 2026-12-21 and approved publication; no quantitative physical-device benchmark was supplied. No latency guarantee is made.

- **저지연 자동 조절 (default on)** replaces the old thermal, delay and Wi-Fi adaptive toggles. It uses frame-relative phone/transport telemetry plus GPU/thermal state to adapt capture during a session: bitrate is lowered first for link congestion, FPS and resolution for handset pressure, with staged recovery.
- **Wi-Fi:** the automatic profile starts at no more than 1280 px / 60 FPS / 6 Mbps. USB settings are unchanged.
- **Game control:** GameManager intervention stays USB-only and needs its own explicit permission, separate from auto-tuning.
- **최신 프레임 (latest frame)** is an optional experiment, off by default; it uses SurfaceTexture and adds GPU cost on the phone.
- **Input:** mouse and WASD logical holds persist across video transitions; automated playback (macros, auto-click) is still cancelled for safety.
- **Protocol:** the app, `flow.dll` and server must be the same 0.2.0 build. Video uses NAR3 only. Control type 20 is an atomic configuration request with acknowledgement (the configured limit, not measured FPS); type 21 is sync. Optional recovery resumes at a verified IDR frame with parameter sets. Queue and rolling diagnostics were added.
- Extract the full ZIP and run admirroring.exe. First run requires internet and Android SDK terms consent if ADB is missing. See README.md and INSTALL.md.

Release caveat: the 0.1.2 test figures below predate these changes and must not be read as 0.2.0 results. Controlled physical-device latency measurements for 0.2.0 remain outstanding.

---

## Previous release: v0.1.2 — Wi-Fi experimental preview

- Android 11+ official wireless debugging support: pair with a six-digit code, discover TLS connection services via mDNS or enter the connection IP:port manually, reconnect using the last endpoint. Pairing codes are not persisted. The app supports private IPv4 addresses and never enables debugging or opens a device port itself.
- Optional default Wi-Fi low-latency profile: initial maximum 1280px / 60 FPS / 6 Mbps; downshift capture to 1080/720px and 40/30 FPS when relative transport delay persists, recover in stages after 30 seconds of stable readings. USB settings preserved; fixed launch bitrate, no claim of measured end-to-end latency. (Superseded in 0.2.0 by the unified auto-tuning above.)
- GPU telemetry/capture adaptation, touch macros, key mapping and automatic first-run dependency installation. Device-side GameManager writes remain USB-only to prevent journal misattribution across changing wireless endpoints.

Physical test (v0.1.2): a Galaxy Z Fold7 (Android 17), using an already authorized wireless debugging connection, streamed 1280×552 with 167 received and 156 presented frames in a short test; observed relative transport delay peaked at 12 ms. This is not end-to-end input latency, and the new-device pairing-code flow was not physically exercised. Profile/parser and existing input regression checks passed. Wi-Fi remains experimental.

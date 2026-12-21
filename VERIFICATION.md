# v0.2.0 release verification (2026-12-21)

Built locally from the integrated working tree. Maintainer reported completing a local test and approved publication on 2026-12-21; no quantitative device measurements were supplied. The three matched binaries are app, flow.dll, and the modified Android server. Previous v0.1.2 remains unchanged.

| Check | Result |
|---|---|
| Rust native engine (unit and protocol tests) | 63 passed |
| Java ControlMessageReader and SurfaceCapture request tests | 622 passed, zero failures |
| Java common portrait/landscape size calculation | 60 passed |
| WPF policy, Wi-Fi, GPU sensor parsing, settings migration (14), keymap/overlay, macros and transitions | Passed |
| Loopback synthetic H.264, hardware and software modes | Both passed; injected 300 ms spike recognized, type 20 success/failure/rebuild and type 21 enabled/disabled verified |
| WPF Host + actual flow.dll + isolated fake ADB server | Passed; 16 to 4 Mbps configured and acknowledged, 795 presented frames during 13 s test |
| Main/advanced/Wi-Fi UI screenshots | Verified synthetic device |

The loopback test verifies protocol, automatic bitrate adaptation and spike monitoring, not mobile MediaCodec performance. Native unit tests exercise IDR/config-safe queue flush; the loopback test observed no actual flush recovery counter increments. No connected Android device was found during the automated integration run before maintainer testing. Fold7 gameplay latency, physical-device resolution/FPS switching, encoder compatibility, and the experimental latest-frame SurfaceTexture path remain outstanding as controlled physical A/B benchmarks. Do not interpret synthetic timestamps or old v0.1.2 data as end-to-end latency. No release performance guarantee. GameManager remains separately opted in, USB only, with auto-tuning enabled; thermal protection unchanged.

The current working tree is based on v0.1.2. No production settings, profiles or key mappings are included. The distribution archive excludes external ADB and FFmpeg DLLs; the pinned dependency installer remains unchanged. For local testing only, verified dependencies can be copied into the extracted directory after packaging. Keep release archives and executable version matched.

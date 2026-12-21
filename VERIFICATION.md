# v0.2.1 installation reliability verification (2026-12-21)

- Upstream FFmpeg revision 0fdbea2f6333392a917d3e8b54635cfdc1174a00, compiled locally with GNU make 4.4.1, NASM 3.02 and LLVM-MinGW UCRT x64 20261215. Configure reported LGPL version 3 or later, shared libraries, H.264 decoder/parser, h264_d3d11va and h264_d3d11va2; no optional external libraries. DLL import table contained Windows system libraries and the bundled FFmpeg components only. Complete unmodified corresponding source and build recipe are included as release assets.
- Native flow.dll, video.dll and Android server unchanged from v0.2.0. New four FFmpeg DLLs total 5,175,296 bytes (approximately 5.2 MB). Rust regression: 63/63 passed with new libraries.
- Synthetic H.264 1920x824 stream on Windows: mode 1 D3D11VA, 603/618 displayed; mode 2 CPU, 618/618 displayed. Both tests passed type 20/configuration ACK, type 21 sync, 300ms spike detection and recovery monitoring. No actual flush increments or physical mobile latency claimed.
- WPF settings migration (14), policy, overlay, key mapping, macro and input transition checks passed; WPF Host mock stream reached configured 4 Mbps with 810 displayed frames.
- First-run installer in a new isolated folder on Windows with bundled FFmpeg and no ADB: real official Google Platform-Tools download passed archive and file hash checks; FFmpeg hashes unchanged; no network request for complete dependency groups; corrupted archive rejection passed.
- FFmpeg missing-library recovery: isolated fixture returned exact new release ZIP at the pinned URL, wrong SHA-256 rejected, all four DLL hashes verified, subsequent call made zero requests. Recovery actual hosted download is checked separately on publication.
- Final build uses a relative build prefix; DLL string inspection found no private checkout path. No physical phone was used for this patch regression; existing v0.2.0 maintainer acceptance does not establish quantitative v0.2.1 device results. No changes to capture policy, inputs, runtime settings, profiles, or live app. The distribution now bundles FFmpeg but still excludes ADB; Google SDK terms and original integrity checks remain in force.

## Prior v0.2.0 verification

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

The v0.2.0 working tree was based on v0.1.2. No production settings, profiles or key mappings are included. The v0.2.0 distribution archive excluded external ADB and FFmpeg DLLs; the v0.2.1 distribution described above bundles LGPL FFmpeg. For local testing only, verified dependencies can be copied into the extracted directory after packaging. Keep release archives and executable version matched.

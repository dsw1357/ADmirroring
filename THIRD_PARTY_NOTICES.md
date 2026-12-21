# Third-party notices / 제3자 구성요소 고지

admirroring original code: Copyright 2026 admirroring contributors (maintainer: dsw1357), Apache License 2.0. See LICENSE. The license grants rights to original code subject to its terms; it does not relicense separate components.

## Modified scrcpy server (included)

Genymobile scrcpy v3.3.3, Copyright (C) 2018 Genymobile; Copyright (C) 2018–2025 Romain Vimont and other contributors, Apache-2.0. See `server/LICENSE` and `licenses/scrcpy-Apache-2.0.txt`.
Upstream: https://github.com/Genymobile/scrcpy/tree/v3.3.3

Corresponding modified server source is vendored in `server/` and its build recipe in `build-server.ps1`. Modifications are marked in the affected files:
- Options.java, opengl/OpenGLRunner.java: modified for the 0.2.0 server changes (see the marked modifications in each file).
- control/Controller.java, ControlMessage.java, ControlMessageReader.java: additional same-session capture size/FPS controls.
- device/Streamer.java: stream metadata/timing adaptations.
- video/ScreenCapture.java, SurfaceCapture.java, SurfaceEncoder.java: size/FPS changes, encoder restart and low-latency tuning.

## FFmpeg (separately installed, NOT redistributed in the release)

FFmpeg contributors; LGPL-3.0-or-later for the exact shared build (`--enable-version3 --enable-shared --disable-static`, no `--enable-gpl` or `--enable-nonfree` in the recorded build configuration). The four original DLLs are dynamically linked, not modified by admirroring. The public archive contains no FFmpeg DLLs; first-run setup obtains them directly from the distributor and can replace compatible libraries. The bridge source is included in `video/video.cpp`.

Exact upstream FFmpeg code: [commit 0fdbea2f63](https://github.com/FFmpeg/FFmpeg/tree/0fdbea2f63).
Exact build: FFmpeg-Builds autobuild-2026-12-19-13-21, Windows x64 LGPL shared, N-130314-g0fdbea2f63.
Build recipe: [FFmpeg-Builds commit 0b392d4](https://github.com/FFmpeg-Builds/FFmpeg-Builds/tree/0b392d4); [release package](https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/tag/autobuild-2026-12-19-13-21).
See `licenses/FFmpeg-LGPL.txt`, `licenses/Rust/GPL-3.0-or-later.txt` for incorporated GPLv3 text, and https://ffmpeg.org/legal.html. Other FFmpeg library/component notices are the upstream distributor's responsibility and accompany its own downloaded package. No claim is made that the Apache license supersedes any of those terms.

## Android SDK Platform-Tools (separately installed, NOT redistributed)

After the end user reviews and accepts the Android SDK terms in the app, the app downloads official Android SDK Platform-Tools 37.0.3 from https://developer.android.com/tools/releases/platform-tools under the applicable Google/Android SDK terms and component licenses. adb.exe and associated Windows DLLs are not part of the public release. ADB binary copies in private development tests are excluded from the public repository and archive.

## Rust, LLVM-MinGW and .NET

Native build uses Rust (GNU x64, Rust 1.100.1) and LLVM-MinGW UCRT x64 20261215. The included `licenses/Rust/` and `licenses/LLVM.txt` preserve license/exception texts for linked compiler and runtime components. Source: https://github.com/rust-lang/rust and https://github.com/mstorsjo/llvm-mingw/tree/20261215. Original runtime license terms and exceptions remain applicable.

The Windows x64 v0.1.1 release is self-contained and includes Microsoft .NET 10.0.16 and Windows Desktop Runtime. The runtime packs are MIT licensed; exact runtime pack license and third-party notices are included in licenses/Dotnet/. See https://github.com/dotnet/wpf and https://dotnet.microsoft.com/en-us/download/dotnet/10.0.

QtScrcpy's README and documented JSON key-mapping format were consulted for inspiration and interoperability. No QtScrcpy executable, Qt libraries, copied QtScrcpy keymaps or proprietary assets are included.

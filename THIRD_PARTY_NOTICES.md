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

## FFmpeg (bundled shared libraries, LGPL-3.0-or-later)

This software dynamically uses FFmpeg, Copyright FFmpeg contributors. The four DLLs (avcodec, avutil, swresample, swscale) are compiled from unmodified upstream FFmpeg using LGPL shared-library options, no GPL/nonfree components and no optional external codec libraries. The app's C++ bridge source is included in video/video.cpp. Compatible replacement DLLs and reverse engineering for debugging modifications to those libraries are permitted under the LGPL; the admirroring Apache license does not override those rights.

- Exact upstream revision: [0fdbea2f6333392a917d3e8b54635cfdc1174a00](https://github.com/FFmpeg/FFmpeg/tree/0fdbea2f6333392a917d3e8b54635cfdc1174a00).
- Complete corresponding source, with build instructions: [ffmpeg-v0.2.1-corresponding-source.tar.gz](https://github.com/dsw1357/ADmirroring/releases/download/v0.2.1/ffmpeg-v0.2.1-corresponding-source.tar.gz), available from the same release as the binaries.
- Build controls: build-ffmpeg.sh; GNU make, NASM and LLVM-MinGW UCRT 20261215. Normal ZIP installation includes the DLLs; the optional recovery ZIP is kept on this release, not an expiring daily build.
- See licenses/FFmpeg-LGPL.txt and licenses/FFmpeg-GPLv3.txt for applicable texts, and https://ffmpeg.org/legal.html.

## Android SDK Platform-Tools (separately installed, NOT redistributed)

After the end user reviews and accepts the Android SDK terms in the app, the app downloads official Android SDK Platform-Tools 37.0.3 from https://developer.android.com/tools/releases/platform-tools under the applicable Google/Android SDK terms and component licenses. adb.exe and associated Windows DLLs are not part of the public release. ADB binary copies in private development tests are excluded from the public repository and archive.

## Rust, LLVM-MinGW and .NET

Native build uses Rust (GNU x64, Rust 1.100.1) and LLVM-MinGW UCRT x64 20261215. The included `licenses/Rust/` and `licenses/LLVM.txt` preserve license/exception texts for linked compiler and runtime components. Source: https://github.com/rust-lang/rust and https://github.com/mstorsjo/llvm-mingw/tree/20261215. Original runtime license terms and exceptions remain applicable.

The Windows x64 v0.1.1 release is self-contained and includes Microsoft .NET 10.0.16 and Windows Desktop Runtime. The runtime packs are MIT licensed; exact runtime pack license and third-party notices are included in licenses/Dotnet/. See https://github.com/dotnet/wpf and https://dotnet.microsoft.com/en-us/download/dotnet/10.0.

QtScrcpy's README and documented JSON key-mapping format were consulted for inspiration and interoperability. No QtScrcpy executable, Qt libraries, copied QtScrcpy keymaps or proprietary assets are included.

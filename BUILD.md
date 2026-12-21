# Build and verification (Windows x64)

A PowerShell build script compiles the Rust engine DLL, C++ video bridge, and .NET WPF client. Android server source is vendored and built separately. Runtime users do not need the developer SDK/toolchain.

## Toolchain

- PowerShell 7, [.NET 10 SDK x64](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) (tested 10.0.405).
- Rust GNU host x86_64-pc-windows-gnu (tested 1.100.1) and its rustup/cargo environment; native code uses rustc with a self-contained linker path.
- [LLVM-MinGW UCRT x64 20261215](https://github.com/mstorsjo/llvm-mingw/releases/tag/20261215).
- FFmpeg 0fdbea2f6333392a917d3e8b54635cfdc1174a00, Windows x64 LGPL shared. Build from the [corresponding source archive](https://github.com/dsw1357/ADmirroring/releases/download/v0.2.1/ffmpeg-v0.2.1-corresponding-source.tar.gz) using `build-ffmpeg.sh` and GNU make, NASM and LLVM-MinGW on a compatible shell. Place the installed headers/import libraries/DLLs in the FFmpeg toolchain directory.
- Android SDK Platform 35 (android.jar and framework.aidl), Android Build Tools containing aidl.exe, d8.jar and core-lambda-stubs.jar; JDK 17. Install from official distributions.
- Android SDK Platform-Tools obtained by the developer separately from Android Developers.

The existing scripts expect a manually assembled layout (folder names are script conventions):

```text
toolchain/
  llvm-mingw-20261215-.../
  ffmpeg-admirroring-v0.2.1-lgpl-shared/
  cargo/bin/        (optional, if using a local rustup)
  rustup/           (optional)
android/
  jdk-17.../
  android-35/android.jar
  android-35/framework.aidl
  android-15/aidl.exe
  android-15/lib/d8.jar
  android-15/core-lambda-stubs.jar
runtime/
  adb.exe
  AdbWinApi.dll
  AdbWinUsbApi.dll
  scrcpy-server    (generated)
```

```powershell
.\build-server.ps1 -Android C:\dev\android -Out C:\dev\runtime
.\build.ps1 -Toolchain C:\dev\toolchain -Ffmpeg C:\dev\toolchain\ffmpeg-admirroring-v0.2.1-lgpl-shared -Runtime C:\dev\runtime -Out C:\dev\admirroring-run
```

Version pairing: build the app, native `flow.dll` and `scrcpy-server` from the same source revision and ship them together. They are matched as a set: video uses NAR3 framing only, control type 20 is an atomic configuration request with acknowledgement (the acknowledged value is the configured limit, not a measured FPS), and type 21 is sync. Mixed-version files are unsupported. Rebuild the server with `build-server.ps1` whenever the server sources change.

Use -SelfContained with build.ps1 to publish the Windows x64 app with the .NET runtime, and include licenses/Dotnet. For public distributions, include the app, native bridge, matching modified server, notices, dependency installer, and the four LGPL FFmpeg DLLs from the documented minimal build. Publish their exact corresponding source archive, recovery ZIP and checksums on the same release. Omit ADB binaries, compiler tools, debug artifacts, and personal data.

## Tests

Use a separate build output directory. The `-Checks` flag enables diagnostic test entry points; it **does not ship in the public binary**. All WPF test data (settings, key map, macro presets and game journal) lives in `test-state/` under that test build folder, not the production known folder.

```powershell
.\build.ps1 -Toolchain C:\dev\toolchain -Runtime C:\dev\runtime -Out C:\dev\admirroring-checks -Checks
Push-Location C:\dev\admirroring-checks
dotnet .\admirroring.dll --check
dotnet .\admirroring.dll --check --keys C:\dev\repo\tests\qt-keymap-fixture.json
dotnet .\admirroring.dll --layout advanced
Pop-Location
```

The 0.2.0 offline integration checks passed on 2026-12-21 (see VERIFICATION.md). Rerun before publishing; earlier device measurements (v0.1.2) predate these changes. Rust tests run during the native build. The included synthetic Qt keymap fixture is authored for tests, not a personal game mapping. The `tests/SizeCheck.java` test exercises the vendored server's Size.limit().round8() with 12 portrait/landscape ratios and five limits (60 cases). Real-device checks `--check --host` and `--check --ui` start/stop a Fold7 USB session; do not run them during an active game or connection.

Build metadata: pinned FFmpeg archive SHA-256 `5249041bc48cda53338b3b3e815f57e391597ecb215a4e87b35a4512b2bb5e3b`; LLVM-MinGW archive SHA-256 `3a8a99a53ba23f48e8f9c41214e3170a97aeb1b0b7d9dd2eb4e2c514669a2797`.

The CHECKS-only dependency integration test uses --check --deps PATH, where PATH is an isolated fixture containing the three bundled native files and an explicit .dependency-test marker. It verifies real first-run downloads, no network on repeat, and rejects a corrupt archive.

The CHECKS-only --check --wifi-host IP:PORT test uses an explicitly paired Fold7 and starts an offscreen wireless capture, reports received/presented frames and relative transport delay, then stops. Do not run while another mirroring session is active.

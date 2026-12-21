# Installation / 설치

## Download the application

Extract the entire Windows x64 ZIP to a writable local folder and run admirroring.exe. The application is unsigned and portable. The .NET 10 Desktop Runtime is included; no separate .NET installation is needed.

If Android Platform-Tools are not present, read the linked Android SDK terms and select the in-app consent button to begin automatic setup. The client downloads pinned official Platform-Tools 37.0.3 and the LGPL FFmpeg package (about 91 MB in total) over HTTPS, verifies SHA-256 for both archives and each installed file, then installs them locally in the app folder. ADB and FFmpeg are not redistributed in the GitHub archive. No additional setup commands or administrator permissions are necessary. A writable folder and internet access on first run are required. Refresh retries a failed download; subsequent runs reuse existing complete dependency groups. If downloaded from a network with no internet access, prepare the dependencies on an internet-connected PC or use the manual method below.

## Optional manual / offline dependency installation

1. Download the Windows ZIP from [Android's official SDK Platform-Tools page](https://developer.android.com/tools/releases/platform-tools) after reviewing its terms; or use an official Platform-Tools folder you already installed.
2. Open PowerShell in the extracted app directory. Review the included `Install-Dependencies.ps1` before running. Specify the path of your downloaded ZIP or folder:

   ```powershell
   .\Install-Dependencies.ps1 -PlatformTools "C:\Downloads\platform-tools-latest-windows.zip"
   ```

   If Windows blocks the downloaded script, review its contents and unblock that individual file using its Properties dialog (or copy the libraries manually below). Do not change system-wide execution policy.

   The script downloads the exact upstream **LGPL shared** FFmpeg archive and verifies both its SHA-256 and the four individual DLL hashes before copying. You can download the archive yourself and provide `-FfmpegZip`:

   ```powershell
   .\Install-Dependencies.ps1 -PlatformTools "C:\Downloads\platform-tools" -FfmpegZip "C:\Downloads\ffmpeg-N-130314-g0fdbea2f63-win64-lgpl-shared.zip"
   ```

   Pinned release: [FFmpeg-Builds autobuild 2026-12-19-13-21](https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/tag/autobuild-2026-12-19-13-21).
   [Exact Windows x64 LGPL shared archive](https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-2026-12-19-13-21/ffmpeg-N-130314-g0fdbea2f63-win64-lgpl-shared.zip), SHA-256:
   `5249041bc48cda53338b3b3e815f57e391597ecb215a4e87b35a4512b2bb5e3b`.

3. Confirm the app folder has these four FFmpeg DLLs beside `admirroring.exe`: `avcodec-63.dll`, `avutil-61.dll`, `swresample-7.dll`, `swscale-10.dll`. If installing manually, copy them from the verified FFmpeg archive's `bin/` directory (do not use GPL or static versions). Copy `adb.exe`, `AdbWinApi.dll`, `AdbWinUsbApi.dll` and other DLL dependencies from your official Platform-Tools folder to `runtime/`. Keep the included **modified** `runtime/scrcpy-server`; an upstream stock server is not a drop-in replacement. The app, `flow.dll` and `scrcpy-server` must all come from the same 0.2.0 release; do not mix files from other versions (for example 0.1.x). You may replace the FFmpeg shared libraries with compatible versions under their applicable license.
4. Start the app and press Refresh. If a required file is missing, the app reports that dependencies need to be installed.

## Connect and use

- Turn on Developer options and USB debugging on your Android device.
- Connect with a data-capable USB cable and approve the connection on your phone. Choose the authorized device in admirroring.
- Start mirroring. 저지연 자동 조절 (low-latency auto-tuning) is on by default and can be turned off in settings. The optional 최신 프레임 (latest-frame) experiment is off by default and adds SurfaceTexture GPU cost on the phone.
- Game FPS requests through GameManager (USB only) need their own explicit permission in the app; auto-tuning does not grant it.
- During active mirroring use the visual key editor or touch macro editor. The default macro recorder does not send inputs to the device; enable live recording explicitly to record actual interactions.
- Stop from the app before unplugging. If a previous GameManager intervention is pending restoration, reconnect the same device to allow the app to verify and restore the saved mode safely. Do not disable thermal protection.

## 한국어 요약

공식 Platform-Tools ZIP을 다운로드하고 설치 스크립트에 경로를 전달하면, 지정 FFmpeg DLL과 함께 사용에 필요한 파일이 준비됩니다. 기존 앱 파일이나 PC 전역 설정은 변경하지 않으며, 필수 구성 요소가 외부 라이선스에 따라 별도 설치되는 구조입니다. 미러링 장치가 연결되어 있지 않아도 앱 설정 화면을 열 수 있습니다.

## Wireless debugging (Android 11+)

On a trusted local LAN, enable Wireless debugging on the phone. Click **Wi-Fi connection** in admirroring, pair using the pairing-code screen address and six digits, and then connect using the separate address from the main wireless debugging screen. The search button lists mDNS TLS connection services if available. A remembered address can become stale; use the current address if reconnect fails. No debugging port is opened by the app. Disconnect the intended address and disable Wireless debugging on the phone when done. This initial UI supports private IPv4 only; actual wireless performance varies. With auto-tuning on, the automatic Wi-Fi profile starts at no more than 1280 px / 60 FPS / 6 Mbps and adapts from there; no latency is guaranteed. Stop USB mirroring normally before switching. To avoid incorrectly restoring GameManager settings after wireless endpoints change, device-side game-control writes are USB-only.
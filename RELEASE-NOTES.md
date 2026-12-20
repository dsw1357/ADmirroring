# admirroring v0.1.1 — One-step first run

- Extract the entire Windows x64 ZIP into a writable folder and run admirroring.exe. The .NET 10.0.16 Desktop Runtime is included.
- On first run, the Android SDK license consent dialog is shown if Android Platform-Tools are missing. Accept to download and verify pinned Platform-Tools 37.0.3 and LGPL shared FFmpeg automatically. Internet required for approximately 91 MB of dependency downloads; subsequent launches reuse installed files.
- No separate .NET installation, PowerShell script or administrator privileges required. USB debugging authorization on Android and, where necessary, the device USB driver are still required.
- Offline/manual install remains available. See INSTALL.md and THIRD_PARTY_NOTICES.md.

The app and modified scrcpy server are Apache-2.0; bundled .NET runtime and downloaded third-party dependencies have their own licenses. Experimental unsigned prerelease.
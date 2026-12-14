# PulseBar

A system tray utility for Windows 10/11: live system stats, per-app volume, clipboard history, screenshots and a careful storage cleaner, all from the tray.

## Install
1. Download `PulseBarApp-win-Setup.exe` from the latest [Release](https://github.com/efrathshihab/PulseBar/releases/latest).
2. Run it. PulseBar installs for your user only (no admin needed) and adds a Start menu shortcut.
3. The installer isn't code-signed yet, so Windows SmartScreen may say "Windows protected your PC".
   Click **More info → Run anyway**.

PulseBar updates itself from GitHub Releases. It installs to `%LocalAppData%\PulseBarApp`, and
keeps your settings, clipboard history and logs in `%LocalAppData%\PulseBar`, which uninstalling
and updating never delete.

## Storage Cleaner
The **Clean** tab frees space by removing old cache and temp files. **Start with Scan (Preview)**: it
lists every section with its size and biggest items and deletes nothing. Then check the sections you
want and press **Clean selected**, which asks for confirmation first.

**What gets cleaned** (only old, unused files):
- Temp files older than 24 hours, crash dumps and Windows error reports
- Browser caches (Chrome, Edge, Brave, Vivaldi, Opera, Firefox) and Electron/Store app caches, only while that app is closed
- GPU shader caches not used in 24 hours, developer caches (npm, Yarn, pip, NuGet, Cargo, Go, Gradle…),
  and old VS Code/Cursor extensions that a newer installed version replaced
- Unfinished downloads (`.crdownload`, `.part`) older than a day
- Optional, off by default: the Recycle Bin, web app offline data, the browser's on-device AI model
- **Clean system files (Admin)**, after the Windows administrator prompt: files older than 7 days in
  Windows Temp, system error reports and crash dumps (Minidump, LiveKernelReports). Never `MEMORY.DMP`.

**Always protected:**
- Documents, Desktop, Pictures, Videos, Music, OneDrive and your downloaded files
- Passwords, cookies, history, bookmarks, sign-ins, settings and keys (SSH, GPG)
- Cloud-only OneDrive files, and links/junctions, which are never followed
- Anything outside the cleaner's fixed list of cache folders, Windows system files and Program Files

Every item is checked again right before it is deleted, and anything in doubt (in use, changed since
the scan, or its app running) is skipped. Deleted files don't go to the Recycle Bin, so this can't be
undone. Each clean writes a log to `%LocalAppData%\PulseBar\logs\clean-YYYYMMDD-HHmmss.log`.

## Requirements (development)
- Windows 10/11
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

## Run
```powershell
dotnet run --project src/PulseBar
```

## Build
```powershell
dotnet build PulseBar.slnx -c Release
```

## Installer
```powershell
./Scripts/build-installer.ps1            # version from PulseBar.csproj
./Scripts/build-installer.ps1 -Version 1.0.1
```
Output goes to `releases/`. Pushing a `v*` tag (e.g. `v1.0.1`) runs `.github/workflows/release.yml`,
which builds the installer and publishes a GitHub Release with the notes from `CHANGELOG.md`.

## Stack
C#, .NET 10, WPF, [WPF-UI](https://github.com/lepoco/wpfui), [H.NotifyIcon.Wpf](https://github.com/HavenDV/H.NotifyIcon),
NAudio, LibreHardwareMonitorLib, [Velopack](https://velopack.io)

# Changelog

Each release's notes come from its section below (`## [x.y.z]`). The release workflow and
`Scripts/build-installer.ps1` copy that section into the installer and the GitHub Release.

## [1.1.0]

Storage Cleaner: a new Clean tab that frees space from old cache and temp files, carefully.

- Scan (Preview) lists each section with its size, item count and biggest items, and deletes nothing
- Clean selected deletes only what the latest scan found, after a confirmation; every item is checked again right before it is deleted, and anything in use, changed since the scan or whose app is running is skipped
- Cleans old temp files, crash dumps and error reports, browser and app caches (only while the app is closed), GPU shader caches, developer caches, replaced VS Code/Cursor extensions and unfinished downloads
- Optional, off by default: the Recycle Bin, web app offline data and the browser's on-device AI model
- Clean system files (Admin): after the Windows administrator prompt, removes Windows Temp, system error reports and crash dumps older than 7 days; never MEMORY.DMP or any user folder
- Always protected: your documents and other personal folders, OneDrive, passwords, cookies, history, bookmarks, settings and keys; links are never followed
- Every clean writes a log to %LocalAppData%\PulseBar\logs, and the result also shows as a notification when the popup is closed

### Also included (from 1.0.0)

- Tray popup with Overview, Sound, Clipboard and Settings tabs; live CPU, GPU, RAM, drives, CPU temperature and network
- Taskbar overlay with live values that never covers app buttons
- Per-app volume and mute, output device switching and master volume
- Clipboard history for text and images, with a Ctrl+Alt+V panel and auto-paste; screenshots go to history
- Theme, launch at login and hotkey settings, plus automatic updates from GitHub Releases

## [0.9.1]

Test release for checking automatic updates.

## [0.9.0]

Test release for checking the installer.

## [1.0.0]

First release.

- Tray icon with live CPU % and a Fluent popup next to the tray: Overview, Sound, Clipboard and Settings tabs
- Overview: live CPU, GPU (usage, VRAM, temperature), RAM, drives, CPU temperature and network up/down, updated every second
- Taskbar overlay with live values next to the tray or the widgets (Compact or Balanced), colored by threshold; it never covers app buttons and shrinks to Compact or hides when the taskbar is full
- Sound: per-app volume and mute, output device switching and master volume
- Clipboard history for text and images with filters, search, copy and delete, and a retention of 1 hour, 24 hours or 7 days
- Clipboard panel on Ctrl+Alt+V with auto-paste (Enter pastes, Shift+Enter copies)
- Screenshots: Win+Shift+S captures and new Screenshots folder images go to history, plus an area-capture hotkey (Ctrl+Alt+S)
- Settings: System/Light/Dark theme, launch at login (normal or with admin for CPU temperature), customizable hotkeys
- Installer and automatic updates from GitHub Releases

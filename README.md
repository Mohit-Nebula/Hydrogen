# Hydrogen Suite

A low-RAM Windows desktop suite built with **.NET 8** and **WinUI 3** (Windows App SDK), combining two tightly integrated apps backed by a shared core library:

- **Hydrogen** — A modern, low-RAM file explorer and study vault with a WebView2-hosted UI (`Hydrogen/Web/hydrogen.html`), native Windows shell thumbnails, Quick Look previews, Auto-Watch folder rules, duplicate file detection, and Spotlight-style search.
- **Uranium Docs** — A fast, low-RAM PDF reader, highlighter, and annotator powered by **PDFium** (`bblanchon.PDFium.Win32`), with tabbed reading, split view, bookmarks, TOC navigation, study timer, Zen mode, and reading state persistence.
- **Hydrogen.Core** — Shared library for SQLite storage (`%LocalAppData%\Hydrogen\hydrogen.db`), PDFium rendering/indexing, file system operations, RAM governance, system monitoring, undo history, and named-pipe IPC between Hydrogen and Uranium Docs.

## Features

### Hydrogen (File Explorer & Study Vault)
- **Fast navigation & views** — Grid and List view modes, Classic and macOS Finder-inspired layouts, pinned folders, tag filtering (`TAG://...`), and drive overview (`THIS_PC`).
- **Quick Look & preview** — In-app preview modal for images, text/code, folders, and PDF pages (with arrow-key navigation).
- **Auto-Watch rules** — Automated folder watching (`FileSystemWatcher` with debouncing) to organize downloads and incoming files, with undo support.
- **Spotlight search & PDF indexing** — Fast search across files and indexed PDF content (`Ctrl+K` or `/`).
- **Duplicate finder** — Dedicated modal and service to scan and clean up duplicate files.
- **System & RAM telemetry** — Live memory stats, RAM optimization (`RamGovernorService`), background apps view, and process controls.
- **Themes & visuals** — Multiple themes (`CosmicDark`, `CrispLight`, `EyeComfort`, `DeepBlack`, `ForestSlate`), Acrylic/Mica/Off backdrop modes, adjustable UI scale (80–140%), thumbnail size, animation speed, and cursor effects.

### Uranium Docs (PDF Reader & Editor)
- **PDFium rendering engine** — High-performance native rendering with viewport-tile rendering for crisp zoomed views and pooled BGRA32 buffers (`ArrayPool<byte>.Shared`).
- **Full annotation toolkit** — Select, Highlight, Underline, Strikeout, Marker Ink, Marker Box, Pen, FreeText, Sticky Note, Whiteout, Rectangle, Circle, Line, and Eraser — with Undo/Redo and customizable color palette & stroke/font sizes.
- **Study-focused workflow** — Multi-tab sessions, split view, recently closed tab restore, pinned chapter folders, per-PDF notes drawer, Table of Contents tree, saved bookmarks, thumbnail sidebar, and a built-in floating/fullscreen study timer.
- **Eye-care & Zen mode** — Normal, Night Dark, Eye Comfort Sepia, and Night Dark Warm reading modes, plus distraction-free fullscreen Zen mode.
- **Library search & resume** — Cross-library PDF content search (`Ctrl+Shift+F`), instant reading progress resume, and automatic background tab hibernation to keep memory usage low.
- **Default PDF association helper** — Built-in settings support for Windows PDF file association (`PdfFileAssociationService`).

## Screenshots & Interactive Guide

> **[Open the full HTML Screenshots & How-to-Use Guide (`docs/index.html`)](docs/index.html)** — a self-contained, offline-ready page with zoomable screenshots, step-by-step instructions, setup commands, and searchable keyboard shortcuts.

### Hydrogen (File Explorer & Study Vault)
![Hydrogen Home — Light Theme](docs/screenshots/hydrogen-home-light.png)
![Hydrogen Home — Dark Theme](docs/screenshots/hydrogen-home-dark.png)

| Eye Comfort Grid View | 12 Themes & Appearance | Auto-Watcher Rules |
| :---: | :---: | :---: |
| ![Hydrogen Eye Comfort Grid](docs/screenshots/hydrogen-grid-eye-comfort.png) | ![Hydrogen Themes Settings](docs/screenshots/hydrogen-settings-themes.png) | ![Hydrogen Auto-Watcher Rules](docs/screenshots/hydrogen-settings-watcher.png) |

| Instant Quick Look Viewer | This PC & Drives |
| :---: | :---: |
| ![Hydrogen Quick Look](docs/screenshots/hydrogen-quicklook.png) | ![Hydrogen This PC](docs/screenshots/hydrogen-this-pc.png) |

### Uranium Docs (UI Previews from `UraniumDocs/MainWindow.xaml`)
*Recreated from the WinUI 3 XAML layout and `ThemeManager.cs` palettes (WinUI 3 runs natively on Windows).*

| Dark Theme & Annotation Studio | Warm Paper Eye-Comfort Mode |
| :---: | :---: |
| ![Uranium Docs Reader Preview](docs/screenshots/uranium-docs-reader.png) | ![Uranium Docs Warm Paper Preview](docs/screenshots/uranium-docs-warm-paper.png) |

## Project Structure

```text
Hydrogen/
├── Hydrogen.sln                 # Visual Studio solution (x64 / Any CPU)
├── Setup-Desktop.ps1            # Stages self-contained Release x64 apps + shortcuts
├── hydrogen_file_explorer.html  # Standalone explorer UI prototype
├── Hydrogen.Core/               # Shared .NET 8 library
│   ├── Data/                    # SQLite DatabaseService (WAL mode)
│   ├── Interop/                 # Win32 & PDFium native interop
│   ├── Models/                  # Settings, PDF, file, and study models
│   └── Services/                # AutoWatch, DuplicateFinder, FileSystem, IPC,
│                                # Pdfium, PdfContentIndex, RamGovernor,
│                                # ShellThumbnail, Spotlight, StudyTimer, Undo
├── Hydrogen/                    # WinUI 3 File Explorer app (with WebView2 host)
│   ├── Assets/                  # Hydrogen.ico
│   ├── Controls/                # Explorer, Inspector, QuickLook, Spotlight, Modals
│   ├── Services/                # WebHostBridge (JS ↔ C# message bridge)
│   ├── Themes/                  # ThemeManager
│   ├── ViewModels/              # ExplorerViewModels
│   └── Web/                     # Local HTML UI & vendored Lucide / Tailwind assets
└── UraniumDocs/                 # WinUI 3 PDF Reader & Annotator app
    ├── Assets/                  # UraniumDocs.ico & UraniumDocsLogo.png
    ├── Controls/                # PdfViewportControl & FullScreenTimerOverlay
    ├── Models/                  # PdfTabSession
    └── Themes/                  # ThemeManager
```

## Architecture Overview

```mermaid
flowchart LR
    H["Hydrogen (WinUI 3 + WebView2)"] <-->|"Named-Pipe IPC"| U["Uranium Docs (WinUI 3)"]
    H --> C["Hydrogen.Core (.NET 8)"]
    U --> C
    C --> DB[("SQLite (hydrogen.db)")]
    C --> PDF["PDFium (Win32)"]
    C --> SH["Windows Shell & Win32 Interop"]
```

## Prerequisites

- **Windows 10 (19041+)** or **Windows 11** (`x64`)
- **.NET 8 SDK**
- **WebView2 Runtime** (pre-installed on Windows 11 and most Windows 10 systems)
- **Visual Studio 2022** with the *.NET desktop development* and *Windows App SDK* workloads (optional if building via `dotnet` CLI)

## Build & Run

Clone the repository:

```powershell
git clone https://github.com/Mohit-Nebula/Hydrogen.git
cd Hydrogen
```

Build the Release x64 binaries:

```powershell
dotnet build Hydrogen/Hydrogen.csproj -c Release -p:Platform=x64
dotnet build UraniumDocs/UraniumDocs.csproj -c Release -p:Platform=x64
```

### Stage & Create Desktop / Start Menu Shortcuts

Use the included PowerShell script to copy the self-contained Release x64 outputs to `%LocalAppData%\HydrogenSuite` and create shortcuts with custom icons (preserving any existing `%LocalAppData%\Hydrogen\hydrogen.db` database):

```powershell
powershell -ExecutionPolicy Bypass -File .\Setup-Desktop.ps1
```

## Keyboard Shortcuts

### Hydrogen
| Shortcut | Action |
| --- | --- |
| `Ctrl+K` / `/` | Open Spotlight search |
| `F11` | Toggle fullscreen |
| `F2` | Rename selected item |
| `Enter` | Open selected item |
| `Backspace` | Navigate back / up |
| `Delete` | Delete selected item |
| `Left` / `Right` | Navigate items or PDF pages in Quick Look / Preview |
| `Esc` | Close active modal / preview |
| `Alt+F4` | Open exit prompt |

### Uranium Docs
| Shortcut | Action |
| --- | --- |
| `Ctrl+O` | Open PDF |
| `Ctrl+W` | Close active tab |
| `Ctrl+Shift+T` | Reopen last closed tab |
| `Ctrl+K` / `Ctrl+Shift+A` | Open tab switcher |
| `Ctrl+F` | Find in current PDF |
| `Ctrl+Shift+F` | Search across PDF library |
| `Ctrl+E` | Toggle annotation / edit strip |
| `Ctrl+S` | Save |
| `Ctrl+Shift+S` | Save a copy |
| `Ctrl+Z` / `Ctrl+Y` | Undo / Redo |
| `Ctrl+B` / `Ctrl+D` | Toggle bookmark on current page |
| `Ctrl++` / `Ctrl+-` | Zoom in / out |
| `Ctrl+0` | Reset zoom to 100% |
| `Left` / `Right` | Previous / Next page |
| `F11` | Toggle Zen mode |
| `T` | Toggle floating study timer (when in Zen mode or visible) |
| `Esc` | Exit Zen mode / close active overlay |

## Local Data & Privacy

All settings, pinned folders, tags, reading states, bookmarks, notes, and PDF content index data are stored locally in:

```text
%LocalAppData%\Hydrogen\hydrogen.db
```

Temporary PDF edit snapshots are stored in `%LocalAppData%\Hydrogen\TempEdits` and cleaned up automatically.

## Tech Stack

- **.NET 8** (`net8.0-windows10.0.19041.0`, self-contained `win-x64`)
- **Microsoft.WindowsAppSDK** `1.8.260921001` (WinUI 3)
- **Microsoft.Windows.SDK.BuildTools** `10.0.26100.4654`
- **Microsoft.Data.Sqlite** `9.0.1`
- **bblanchon.PDFium.Win32** `161.0.8206`
- **Microsoft Edge WebView2** + vendored **Lucide** icons & **Tailwind CSS**

## License

Licensed under the [MIT License](LICENSE).

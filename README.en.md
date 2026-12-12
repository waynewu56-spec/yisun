<div align="center">

<img src="docs/screenshots/icon-256.png" width="128" alt="Yisun">

# Yisun — Full-Screen App Launcher for Windows (macOS Launchpad for Windows)

[![Release](https://img.shields.io/github/v/release/waynewu56-spec/yisun?label=version&style=flat-square)](https://github.com/waynewu56-spec/yisun/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue?style=flat-square)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-blue?style=flat-square)](#download)
[![.NET 8](https://img.shields.io/badge/.NET-8-512BD4?style=flat-square)](#build)
[![build](https://github.com/waynewu56-spec/yisun/actions/workflows/build.yml/badge.svg)](https://github.com/waynewu56-spec/yisun/actions/workflows/build.yml)
[![tests](https://img.shields.io/badge/tests-82%20passed-4C8DFF.svg)](tests/LaunchDeck.Tests)

**One keystroke, every app in sight.**

[简体中文](README.md) | English

A free and open-source **full-screen app launcher for Windows**, inspired by **macOS Launchpad**: press a hotkey and a beautiful app grid fills the screen — pinyin search, drag-and-drop folders, and a live blurred desktop backdrop. A modern replacement for hunting through the Start Menu.

[Download](#download) · [Features](#features) · [Changelog](CHANGELOG.md) · [Trust](#trust) · [Build](#build) · [Usage](#usage) · [FAQ](#faq)

</div>

> Formerly **LaunchDeck** (v2.3.x and earlier); renamed to **Yisun** in v2.4.0. Your layout migrates automatically on first launch — nothing is lost.

## What is it?

If you're looking for a **Launchpad for Windows**, a **Start Menu replacement**, a **full-screen app grid**, or a **desktop organizer** — this is it.

- **The problem it solves**: too many apps, endless Start Menu paging, a desktop buried under shortcuts.
- **How it works**: press the hotkey → the full-screen grid spreads out → type pinyin initials to search instantly → click to launch, Esc to dismiss.
- **Who it's for**: productivity users, people switching from Mac, desktop customization fans, owners of older PCs.
- **Why choose it**: free & open-source (MIT), ~6 MB installer, idles at ~20 MB of RAM after dismissal, no network access / no telemetry, native English & Chinese UI, works on Windows 10/11.

![Main grid](docs/screenshots/main-grid.png)

| Folder open (true frosted glass + grid fade-out) | Two-row members |
|---|---|
| ![](docs/screenshots/folder-open.png) | ![](docs/screenshots/folder-2rows.png) |

Settings window (card rows + toggle switches, dark title bar) — also available fully in English:

| General (English UI) | General (中文界面) |
|---|---|
| ![](docs/screenshots/settings-general-en.png) | ![](docs/screenshots/settings-general.png) |
| **Behavior** | **Sponsor** |
| ![](docs/screenshots/settings-behavior.png) | ![](docs/screenshots/settings-sponsor.png) |
| **About** | **Hidden list — one-click restore** |
| ![](docs/screenshots/settings-about.png) | ![](docs/screenshots/v260-restore-one.png) |

Auto-fit on / off — same values, same layout (v2.6.2):

| Auto-fit | Manual rows/columns |
|---|---|
| ![](docs/screenshots/v262-auto.png) | ![](docs/screenshots/v262-manual.png) |

## Features

- **Hotkey launch**: one keystroke fills the screen; Esc or click-away dismisses — never interrupts your work
- **Multi-page grid**: layout adapts to your column count; scroll-wheel / edge paging; empty trailing pages recycle automatically. Row/column sliders are capped by what your screen can actually draw, and a live readout in Settings shows the effective grid — what you set is what you get
- **Drag to organize**: drop on a slot to re-sort, drop on a tile to merge into a folder, drag to a screen edge to page
- **Folders**: merge shows a "charge-up" progress feel; opening reveals a true frosted-glass card while the main grid fades out
- **Search**: pinyin initials / full pinyin / English names — filter as you type
- **Backdrop**: self-blurred desktop snapshot (auto-falls-back to wallpaper blur when the screen is locked or off), two blur levels (Default / Enhanced), live wallpapers (Lively) supported
- **Settings**: card-based dark UI, every change applies instantly and persists; four app-source toggles, one-click restore in the hidden list; manual update check in About (only ever touches GitHub when you click it); sponsor page stays quiet
- **Low memory**: after dismissal the app "settles down" — background timers stop, off-screen page caches are released, and the working set is handed back to the system. Task Manager memory drops from 300+ MB to ~20 MB and stays there; wake-up speed is unaffected (measured ≤ +15 ms, imperceptible)
- **Bilingual UI** (v2.9.0): switch between 简体中文 and English right in Settings — applies instantly, no restart
- **Multi-monitor wake** (v3.0): launches on the screen under the cursor by default, or pin it to a specific monitor; stays correctly positioned even with mixed DPI scaling (e.g. 100% + 200%); monitor numbering is stable across sessions and a disconnected target falls back to the primary monitor. Change it anytime in Settings → General → Wake screen (disabled on a single-monitor setup)
- **Add any icon** (v3.0): right-click empty grid space → *Add icon*, pick `.lnk` / `.exe` / `.url` apps or a whole folder from a native dialog; automatic duplicate detection, missing targets grey out with a badge and can be re-linked, **paths are parsed only, never executed**
- **Click-to-dismiss** (v3.0): click empty space to hide the launcher (on by default, toggle in Settings → Behavior), with guards against accidental dismissal while dragging, browsing a folder, using a context menu, or exiting search/edit mode
- **One-time multi-monitor guide** (v3.0): a card-style screen picker shown once when multiple monitors are first detected — never pops up again automatically; always editable in Settings

## Trust

Yisun is a **screen-capture app** — it takes a snapshot of your desktop to render the frosted-glass backdrop, so "what does it do with my screen" deserves a straight answer. Every promise below has been verified line-by-line against the code, and matches [SECURITY.md](SECURITY.md) §4 exactly (the two are maintained in lockstep — change one, change the other).

- **No service, no driver, no admin rights.** A single user-mode process with a tray icon; the installer runs per-user (`PrivilegesRequired=lowest`) with no UAC prompt.
- **Screen capture stays in memory.** The desktop snapshot is used only to render the blurred backdrop and is released when the process exits. Nothing is written to disk or sent anywhere. (A `--dumpbackdrop` flag can dump the bitmap to `%TEMP%`, but it exists **only in Debug builds** and is compiled out of every release.)
- **One network request, only on demand.** Clicking *Check for updates* performs `GET api.github.com/repos/.../releases/latest` with no payload and no identifiers. No telemetry, no ads, no background polling.
- **Writes only to `%APPDATA%\Yisun`.** One optional registry value (`HKCU\...\Run\Yisun`) for autostart, removable from Settings; one **read-only** lookup of the wallpaper path.
- **Global input hooks read coordinates only** (hot corner / middle double-click via `WH_MOUSE_LL`); no keystrokes are logged or transmitted, and the hooks are unregistered when the process exits.
- **Clean exit.** Hotkey and hooks are released on exit; uninstalling removes the program directory and the autostart entry but **keeps** your layout and settings.

## Build

Requires the .NET 8 SDK (Windows 10 **2004 / build 19041** or later, / Windows 11).

```bash
cd wpf/LaunchDeck.App
dotnet build -c Debug     # compile
dotnet run                # run
```

Run the tests (pure-function contracts, no desktop session needed; this is exactly what CI runs):

```bash
dotnet test tests/LaunchDeck.Tests
```

One-shot release build (portable zip + installer; installer needs [Inno Setup 6](https://jrsoftware.org/isdl.php)):

```powershell
powershell -ExecutionPolicy Bypass -File tools\build-release.ps1
# → dist\Yisun-Portable-v3.0.4.zip
# → dist\Yisun-Setup-v3.0.4.exe
```

> The version number is written exactly once, in `<Version>` inside `wpf/LaunchDeck.App/LaunchDeck.App.csproj`.
> The exe file version, installer version, artifact filenames and CI artifact names are all derived from it (CI reads the artifacts back to verify consistency).

Icon regeneration (only if redesigning): `python tools/make-icon.py`, outputs `Assets/app.ico` (16/24/32/48/64/128/256, ≤24 px auto-switches to the simplified variant).

## Usage

| Action | Effect |
|---|---|
| Hotkey (see Settings for the default) | Show / dismiss the full-screen grid |
| Click blank area / `Esc` | Dismiss |
| Drag one tile onto another | Hover ~0.6 s to merge into a folder |
| Drag to the left/right screen edge | Page (hover ~0.4 s) |
| Drag out of a card / dissolve a folder | Members return to their original slots; page boundaries stay put |
| Right-click a tile | Open / Hide / Rename (folders) / Hide app / Re-link a missing target |
| Right-click empty grid space | *Add icon* → native dialog to pick an app / shortcut / folder |
| Settings page | Hotkey, paging, backdrop, folder grid, hidden list, autostart, language, **wake screen** (multi-monitor), **click-to-dismiss**, custom icon management |

Data directory: `%APPDATA%\Yisun` (`layout.json` arrangement, `folders.json` folders, `hidden.json` hidden list, `config.json` settings, `custom-apps.json` custom icons, `cache\` icon cache, `launch.log` diagnostics).

## Project layout

| Path | Notes |
|---|---|
| `wpf/LaunchDeck.App/` | Main project (WPF / .NET 8). The **namespace is still `LaunchDeck`** — only the assembly was renamed, avoiding a 7000-line using migration |
| `wpf/LaunchDeck.App/Services/AppPaths.cs` | Single source of truth for the data directory + one-time legacy migration |
| `wpf/LaunchDeck.App/MainWindow.xaml.cs` | Main window: drag targets, hover intent, merge preview, folders |
| `wpf/LaunchDeck.App/MainWindow.Displays.cs` + `Services/ScreenTarget.cs` | v3.0 multi-monitor positioning: monitor enumeration/numbering, follow-cursor or pinned screen, mixed-DPI conversion, disconnect fallback |
| `wpf/LaunchDeck.App/MainWindow.AddIcon.cs` + `Services/AddIconDialog.cs` / `CustomApps.cs` | v3.0 add-icon: native dialog takeover, path parsing whitelist, dedup & atomic persistence |
| `wpf/LaunchDeck.App/MainWindow.Spring.cs` | Make-way springs, FLIP reflow animation, paging displacement |
| `wpf/LaunchDeck.App/MainWindow.Motion.cs` | Wake/dismiss motion polish (v2.8.0) |
| `wpf/LaunchDeck.App/Services/Loc.cs` + `Resources/Lang.*.xaml` | Bilingual UI dictionaries (v2.9.0) |
| `wpf/LaunchDeck.App/MainWindow.V204Test.cs` | Self-test `--v204test` (R1~R19) |
| `wpf/LaunchDeck.App/MainWindow.MemTest.cs` | Self-test `--memtest` (6 memory assertions, Debug builds only) |
| `wpf/LaunchDeck.App/App.MigrateTest.cs` | Migration self-test `--migratetest` (N1/N2/N2b/N3) |
| `tests/LaunchDeck.Tests/` | Contract tests (layout geometry / caps / migration / language parsing / design-token invariants), runs with `dotnet test` |
| `DESIGN.md` | Design spec: motion durations & curves, type ramp, corner radii & concentric-corners formula, layout closed-form rules, color tokens |
| `CONTRIBUTING.md` | Environment requirements, build & self-checks, branching & PR guide, PR checklist |
| `SECURITY.md` | Private vulnerability reporting, scope table, factual notes on screen capture & network behavior |
| `CHANGELOG.md` | Public changelog (append a section on every release) |
| `.github/workflows/build.yml` | CI: build (warnings-as-errors) → test → package → version-consistency check → upload artifacts / tag releases |
| `installer/` | Inno Setup script + Simplified Chinese language pack + portable-readme template |
| `tools/build-release.ps1` | One-shot release (publish → zip → Setup) |
| `tools/make-icon.py` | Icon generator (squircle + 3×3 candy blocks + central bolt) |
| `docs/screenshots/` | README screenshots |

> Internal process docs (version ledger, defect tracking) are not published in this repo; please use [Issues](https://github.com/waynewu56-spec/yisun/issues) or email for feedback.

## Download

Grab either package from [Releases](https://github.com/waynewu56-spec/yisun/releases/latest). **The current version is v3.0.4** — three drag regression fixes: no duplicate icon after page round-trips, reflow animation when dragging out of folders, heartbeat-driven continuous edge flipping (built on v3.0.3); see the [Changelog](CHANGELOG.md) for the full version history:

| File | Notes |
|---|---|
| `Yisun-Setup-vX.Y.Z.exe` | Installer: guided setup, optional autostart, clean uninstall (keeps your config) |
| `Yisun-Portable-vX.Y.Z.zip` | Portable: unzip and run, writes nothing to the registry |

> First run needs the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (the installer prompts and guides you if missing).

**SmartScreen notice**: this project has not purchased a code-signing certificate, so Windows may show a blue "Unknown publisher" warning on first run — click "More info → Run anyway". If you prefer, verify the SHA256 on the Release page, or build from source yourself (commands above).

## FAQ

<details>
<summary>Windows shows an "Unknown publisher" warning — is it a virus?</summary>

No. The project has not bought a code-signing certificate (annual fees are steep), so SmartScreen fires on first run; click "More info → Run anyway". All code is open for review — no network access, no telemetry, no ads. Verify the SHA256 on the Release page or build from source if you prefer.
</details>

<details>
<summary>Does it need the internet? Will it upload my app list?</summary>

No. The app is fully offline by default; the only network request is the **manual** "Check for updates" button hitting the GitHub Releases API for a version number. Nothing is ever uploaded.
</details>

<details>
<summary>Windows 7 / 8 / macOS / Linux?</summary>

Currently Windows 10 1809+ / Windows 11 only. macOS already has Launchpad; Linux has comparable desktop environments — no ports planned.
</details>

<details>
<summary>Will upgrading lose my layout or silently change my settings?</summary>

No. Legacy (LaunchDeck) data migrates automatically on first launch; layout, folders and the hidden list are all kept. Config migration is idempotent — upgrade as many times as you like, it only adjusts once.
</details>

<details>
<summary>Portable or installer? Will it ever cost money?</summary>

Portable = unzip and run, no registry; installer = autostart and clean uninstall. Both are free forever under the MIT license.
</details>

## Acknowledgments

Thanks to community contributor [@lino6688](https://github.com/lino6688) for four interaction improvements via PR#1: multi-select group move in arrange mode, long-press to merge folders in arrange mode, dragging members out of a folder, and reliable folder-drop hit-testing (introduced in v3.0.2). These laid the groundwork for the drag-and-drop polish that followed. Thank you!

## License

[MIT](LICENSE)

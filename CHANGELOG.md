# Changelog

All notable changes to **Windows Patch Manager** are documented here.

Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).
Versioning follows [Semantic Versioning](https://semver.org/).

## [Unreleased]

---

## [2.4.1] — 2026-08-25

### Changed
- **pip** and **npm** fully removed from the codebase (services, sources, Options, config).
- **Parallel scanning**: winget, Chocolatey, registry, WSL, Office, and extra updaters (VS Code, Appx, Scoop, …) run concurrently; extra sources also fan out in parallel.
- **Scan / Check updates** use one busy pass — **“Scanning for updates…”** — covering programs (inventory + check), drivers, and Windows Update together.
- After installing updates, the active tab is **re-scanned** so completed items clear from the list.
- End-of-update success/failure **dialog removed** — summary stays in the status bar and activity log.
- Driver/firmware Windows Update installs accept EULAs, avoid ForceQuiet, and surface **reboot required**. Drivers/WU post-refresh is time-bounded.
- Removed the perpetual **“Microsoft Store apps (Appx scan)”** Programs row. Store scanning runs automatically during update check; only Appx packages with a real pending update are listed.
- Theme cleanup: **SecondaryButtonStyle** for Cancel / secondary actions, themed checkboxes, secondary brushes per era theme.

### Fixed
- Clicking a list row outside the checkbox no longer clears other selected rows.
- Larger themed row/header checkboxes.
- PowerShell Gallery updates pass **-AcceptLicense** (retry via Install-Module when needed).
- Update runs dedupe by package id / name; winget “no matching installed package” after a sibling upgrade is treated as already current.
- Status-bar **Cancel** and dialog Cancel buttons no longer use unthemed system colours.

---

## [2.4.0] — 2026-08-12

### Added
- Additional update sources, each with its own **Source** label for filtering:
  - **VS Code** native updater (Stable / Insiders, plus VSCodium and Cursor when `product.json` is present)
  - **Appx / MSIX** inventory (`Get-AppxPackage`) with Store/winget update matching
  - **Scoop**
  - **Visual Studio Installer** (vswhere + channel catalog)
  - **.NET global tools**
  - **PowerShell Gallery** modules
- Toolbar **Source** filter (All sources, plus every label on the current tab — Appx, VS Code, winget, Steam, …).
- Options toggles for each new updater.

### Changed
- Scan / Check updates / Update selected route through the matching native updater when the row’s source is not winget/Chocolatey.
- Source column keeps dedicated updater labels (Appx, VS Code, Scoop, …) instead of collapsing them to winget.

### Fixed
- **Appx updates never flagged**: PowerShell serializes `SignatureKind` as a number (`3` = Store), so the Store-scan row and Store matching never ran. Kind is now parsed as number or name, and Appx rows match winget/msstore upgrades by package family.
- **Driver updates missed**: search forced Windows Update (`ServerSelection=2`) and dropped optional (`BrowseOnly`) drivers. Drivers now search **Microsoft Update** first (OEM catalog), include optional driver updates, and set a WUA client id.

---

## [2.3.2] — 2026-08-09

### Fixed
- **CVE / security KB install failures**: MSRC-only KB rows were listed as installable even when Windows Update did not offer them, causing “not currently offered by Windows Update” for every selected CVE. Scan now **only marks installable** items that resolve to a live WU package; MSRC is used to attach CVE/severity and to discover KBs that still map to WU. Optional “show uninstallable MSRC gaps” is off by default (info-only).
- Installer error **“could not access network location [ProgramFiles64]WindowsPatchManager”**: Burn `InstallFolder` was a raw `string`, so `[ProgramFiles64Folder]` was never expanded. Now uses a **formatted** path (and the Setup chain shows the MSI UI for the real install folder).
- **Setup.exe** no longer hides feature options: the MSI **FeatureTree** wizard is shown (`DisplayInternalUICondition`), including **Desktop shortcut** and install folder, plus Start Menu shortcuts on the main feature.

---

## [2.3.1] — 2026-08-09

### Added
- **Application self-update on startup**: checks GitHub Releases **before** scanning packages, prompts Yes/No, and on Yes downloads the installer, launches it elevated, then closes the app.
- **Help → Check for application update…** for a manual self-update check.
- Prefer **WindowsPatchManager-Setup.exe** (Burn) assets, then MSI, for self-update downloads.

### Fixed
- Self-update used the wrong version source and never prompted the user on launch (only appeared as a silent GitHub list row).
- Installer launch now requests elevation and does not wait while files are locked by the running process.

---

## [2.3.0] — 2026-08-09

### Added
- **Microsoft Store** updates via winget `msstore` source (explicit upgrade pass, Store labeling, `--source msstore` on install/upgrade).
- **Windows Subsystem for Linux (WSL)** platform updates (`wsl --update` / Microsoft.WSL) and optional **distro package** upgrades (apt, dnf, yum, zypper, pacman, apk).
- **Microsoft Office / Microsoft 365** Click-to-Run updates via `OfficeC2RClient`.
- **CVE / security KB scanner** on the **Windows Update / CVE** tab:
  - Extracts **CVE IDs**, **KB articles**, and **MSRC severity** from pending Windows Update packages.
  - Prioritizes **Critical** and **Important** security updates in the list.
  - Inventories **installed KBs** (WMI QuickFixEngineering + WU history).
  - Optional **Microsoft MSRC** online cross-check for recent monthly releases — surfaces **missing Critical/Important KBs** tied to CVEs for the local Windows edition.
- List columns: **Severity**, **CVE**, **KB**.
- Options toggles for Microsoft Store, WSL, WSL distro packages, Microsoft Office, CVE scan, prioritize security, security-only filter, MSRC online query, months to scan, and Critical/Important-only.
- **Select all** checkbox in the list column header (left of Name): tick/untick all rows; three-state when partially selected.

### Changed
- Source column recognizes **Microsoft Store**, **WSL**, **Microsoft Office**, and security-severity labels for Windows Update.
- Default config includes the new update sources (enabled).
- Windows Update search prefers Security / Critical category queries before the full software catalog.
- Install path can match updates by **KB number** (including MSRC gap rows when WU offers them).
- Tab title: **Windows Update / CVE**.

---

## [2.1.14] — 2026-08-05

### Added
- **Install** tab: search the winget catalog and install selected packages.
- **Uninstall** tab: load installed winget packages and uninstall selected (with confirmation).
- **Store origin detection** (Steam, Epic, GOG, Ubisoft, EA, Battle.net, Xbox, Microsoft Store, and more) for the Source column.
- Version fill-in for games/apps that report **Unknown** via Steam/Epic manifests, Steam App IDs, and EXE file versions.
- Publisher inference from install paths, store metadata, and package IDs when ARP data is empty.
- **Initial scan** loads Applications, Drivers, and Windows Update together on launch.
- Installer **major upgrade** improvements: remove previous product cleanly (including same-version rebuilds), close the running app before replace, wipe install folder orphans, stable UpgradeCode.
- Build script keeps MSI/Setup version in sync with the app version.

### Fixed
- Scan list empty while showing “N programs” when **Show updates only** was on and no update flags were set yet (summary uses visible count; clearer empty state).
- Games still showing **Unknown** / wrong origin after scan (Steam library VDF parsing, App ID matching, winget ARP IDs with spaces).
- Update check **false positives** and updates reappearing after a successful install:
  - Only offer updates when available is **strictly newer** than installed.
  - Filter winget upgrade rows that are equal / not newer.
  - Stricter package ID matching (no broad substring matches).
  - Remember installed version after every successful update so the same version is not re-offered while ARP is still Unknown/stale.
- Options **configuration file** path no longer paints system white in dark themes (themed border + transparent text host).
- GridView **column resize** works again (header gripper on themed headers).
- Fewer needless scrollbars in lists, menus, and short Options tabs.
- Stacked MSI product entries when reinstalling the same version (AllowSameVersionUpgrades + proper RemoveExistingProducts).

### Changed
- **Tab switch does not re-scan** (only the initial load / Scan button refreshes data).
- Columns renamed: **Current version**, **Available version**.
- Menu bar labels (File, Edit, …) sit closer together; dropdown item spacing tightened earlier.
- UI cleanup: shorter tab titles, less duplicate status text, tighter empty states and history banner.
- Source column prefers store origin (Steam, Epic, …) over raw “registry” / “winget” when known.
- Control backgrounds track theme chrome more reliably in dark mode.

---

## [2.1.10] — 2026-08-05

### Fixed
- Busy overlay shows the spinning swirl again, with **progress % underneath in smaller text** (instead of replacing the spinner).
- Options **Configuration file** path box no longer stuck in light mode (`#FFF8F8F8`); uses theme brushes for dark/era themes.

---

## [2.1.9] — 2026-08-05

### Added

#### Themes
- Full theme catalog, with **System** as the default (follows Windows light/dark app mode → Windows 11 / Windows 11 Dark).
- Selectable era themes in **Options → Appearance**:
  - Windows 95, 98, 2000, XP, Vista, 7, 8, 10, 11, 11 Dark
- Live theme preview in Options; Cancel restores the saved theme.
- Dark title bar / caption colors via DWM when the active theme is a dark surface.
- Fully themed menus, context menus, combo boxes, list headers, status bar, and **scrollbars** (including arrow buttons).

#### UI & workflow
- Column sorting by clicking list headers (with sort indicators).
- Right-click **Install specific version…** (winget version list; supports upgrade/downgrade with force install).
- Right-click **Exclude from updates** (adds program name + package ID to exclusions).
- Right-click **Copy** for cell / package ID / name / versions / full row (Ctrl+C supported).
- Busy overlay with **progress %**, status text, and cancel.
- Per-item **Progress** and **Last updated** columns.
- Tabs: **Programs**, **Drivers**, **Windows Updates / CVE**.
- Empty-state UI: **“No updates available”** with **Show update history** and **Scan again** (Drivers / Windows Updates).
- Update **history** from Windows Update Agent (installed entries); **Back to available updates** banner.
- GitHub feedback / repo / releases links under **Help** and **About**.
- Optional **desktop shortcut** for the app (Options buttons; not forced on every update).
- MSI feature option for desktop shortcut at install time.
- Admin elevation requested once on launch (decline continues; installers may still prompt).

#### Package sources
- **GitHub Releases** tracking (repos list + optional PAT + self-update settings for this app).
- **Windows Update / Drivers** via Windows Update Agent COM API.
- Improved winget **unknown-version** repair (force reinstall, remember fixed versions).
- Winget install of a chosen version; Chocolatey elevation + clearer errors.
- Prefer winget over Chocolatey for the same product to avoid double updates.
- Desktop shortcuts created by package installers can be stripped after update runs (default).

### Fixed
- Scan no longer marks false “Update available” from `winget list` Available column (e.g. WindowsAppRuntime); only **Check updates** (`winget upgrade`) sets update flags.
- List selection highlight stays in sync with checkboxes / multi-select.
- Dark mode coverage for window chrome strips, column headers, title bar, and scrollbars.
- History button no longer shows a blocking “wrong tab” dialog; loads history immediately.
- Installer runs more reliably when MSI is copied off network drives (`Y:\`) to a local path first.

### Changed
- Default exclusions cleared (no built-in program/keyword block list).
- Update confirmation dialog removed (select + Update is enough).
- Version **2.1.9** across app, MSI, and Setup bootstrapper.

### Notes for installers
- Build: `powershell -ExecutionPolicy Bypass -File .\build-installer.ps1`
- Artifacts: `dist\WindowsPatchManager.msi`, `dist\WindowsPatchManager-Setup.exe`
- If `msiexec` fails on a network path, copy the MSI to `%TEMP%` then install.

---

## [2.1.0] — 2026-07-20

### Added
- Full **.NET 8 / WPF** rewrite of Windows Patch Manager (replaces the Python edition).
- Scan / check / update via **winget** and **Chocolatey**.
- GUI with selection, export, activity log, Options.
- CLI flags (`--scan`, `--check-updates`, `--update-all`, `--export`, schedule helpers).
- WiX MSI + Burn Setup packaging (`build-installer.ps1`).
- Publisher branding: **Skywere Industries**.

### Changed
- No Python runtime required; native Windows executable.
- Config under `%APPDATA%\Skywere Industries\WindowsPatchManager\`.

---

## [1.x] — Python edition (retired)

Previous Python-based Patch Manager (GUI + winget/Chocolatey helpers). Superseded by the .NET release.

---

[2.4.1]: https://github.com/SparksSkywere/WindowsPatchManager/releases/tag/v2.4.1
[2.4.0]: https://github.com/SparksSkywere/WindowsPatchManager/releases/tag/v2.4.0
[2.3.2]: https://github.com/SparksSkywere/WindowsPatchManager/releases/tag/v2.3.2
[2.3.1]: https://github.com/SparksSkywere/WindowsPatchManager/releases/tag/v2.3.1
[2.3.0]: https://github.com/SparksSkywere/WindowsPatchManager/releases/tag/v2.3.0
[2.1.14]: https://github.com/SparksSkywere/WindowsPatchManager/releases/tag/v2.1.14
[2.1.10]: https://github.com/SparksSkywere/WindowsPatchManager/releases/tag/v2.1.10
[2.1.9]: https://github.com/SparksSkywere/WindowsPatchManager/releases/tag/v2.1.9
[2.1.0]: https://github.com/SparksSkywere/WindowsPatchManager/releases/tag/v2.1.0

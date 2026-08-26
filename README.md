# Windows Patch Manager

Windows software update manager from **Skywere Industries**. Scan installed applications and install available updates using **Windows Package Manager (winget)**, **Microsoft Store** (msstore), **Appx / MSIX**, **Visual Studio Code** (native updater), **Scoop**, **Visual Studio Installer**, **.NET global tools**, **PowerShell Gallery**, **Chocolatey**, **GitHub Releases**, **Windows Subsystem for Linux (WSL)**, **Microsoft Office / Microsoft 365** (Click-to-Run), plus tabs for **driver updates** and **Windows Update / CVE** security scanning (MSRC Critical/Important KBs). Independent sources are scanned **in parallel**. Each updater is a **Source** you can filter on.

This is the .NET release of Windows Patch Manager (replacing the earlier Python edition).

## Requirements

- Windows 10/11
- [Windows Package Manager (winget)](https://learn.microsoft.com/windows/package-manager/winget/) — recommended  
- [Chocolatey](https://chocolatey.org/) — optional  
- For building: [.NET 8 SDK](https://dotnet.microsoft.com/download)

## Install (release packages)

Build installers:

```powershell
powershell -ExecutionPolicy Bypass -File .\build-installer.ps1
```

| File | Notes |
|------|--------|
| `dist\WindowsPatchManager.msi` | Full Windows Installer wizard (Welcome → License → **features** — optional **Desktop shortcut**, install folder → Install) |
| `dist\WindowsPatchManager-Setup.exe` | WiX Burn setup that launches the same MSI wizard (install folder + **Desktop shortcut** feature, Start Menu shortcuts) |

```text
msiexec /i WindowsPatchManager.msi
WindowsPatchManager-Setup.exe
msiexec /i WindowsPatchManager.msi /qn
msiexec /x WindowsPatchManager.msi
```

Default location: `Program Files\WindowsPatchManager`.  
Publisher in Apps & Features: **Skywere Industries**.

## Usage

### GUI

1. Launch **Windows Patch Manager**
2. Use tabs: **Programs** · **Drivers** · **Windows Update / CVE**
3. **Scan** / **Check updates** run one pass — **“Scanning for updates…”** — for programs, drivers, and Windows Update / CVE together (sources in parallel)
4. Use **Filter** and the **Source** list to show one updater (Appx, VS Code, winget, Steam, …)
5. Columns show **Current**, **Available**, **Severity** / **CVE** / **KB** (WU tab), **Progress %**, **Last updated**
6. Select items (or **Update all**) to install; when finished the list refreshes automatically (no completion dialog)

### GitHub projects
**Options → General → GitHub tracked projects** — one line per repo:

```text
owner/repo|Display Name|.exe
myorg/chronolog|Chronolog|Setup
```

Optional PAT for rate limits / private repos. Enable **self-update** with `owner/repo` for this app when hosted on GitHub.

### Application self-update
On launch (when **Options → Check GitHub for Windows Patch Manager self-update** is on), the app:

1. Checks GitHub Releases for a newer version **before** scanning packages  
2. Prompts **Yes / No** if an update is available  
3. On **Yes** — downloads Setup/MSI, starts the installer (UAC), then exits  
4. On **No** — continues with the normal scan  

Also available under **Help → Check for application update…**.  
Requires a published GitHub Release with `WindowsPatchManager-Setup.exe` or `.msi` assets.

### Extra update sources (Options → Update sources)
| Source | How it works |
|--------|----------------|
| **Microsoft Store** | winget `msstore` source — Store apps are labeled and upgraded with `--source msstore` |
| **Appx** | AppX / MSIX inventory (`Get-AppxPackage`); **Check updates** requests a Store catalog scan and lists only packages with a real pending Store/winget update |
| **VS Code** | Visual Studio Code, Insiders, VSCodium, and Cursor via `product.json` and the editor update API (user vs system installer) |
| **Scoop** | `scoop list` / `scoop status` / `scoop update` |
| **Visual Studio** | vswhere instances + channel catalog; update via Visual Studio Installer |
| **.NET tool** | `dotnet tool list -g` and nuget.org; update with `dotnet tool update -g` |
| **PowerShell Gallery** | `Get-InstalledModule` / `Find-Module` / `Update-Module` (`-AcceptLicense` when agreements are enabled) |
| **WSL** | Platform via `wsl --update` / `Microsoft.WSL`; optional apt/dnf/zypper/pacman upgrades inside distros |
| **Microsoft Office** | Click-to-Run via `OfficeC2RClient.exe /update` when Office/Microsoft 365 is installed |
| **Windows Update / CVE** | Pending WU software/driver patches with CVE + severity + KB; MSRC used to enrich real WU packages (uninstallable MSRC-only gaps hidden by default) |

The **Source** column (and the Source filter next to the search box) uses these labels, plus store origins such as Steam, Epic, and Xbox when they are detected.

### CVE / security KB scan
On **Windows Update / CVE** (or initial full scan):

1. Queries Windows Update for pending software (Security / Critical categories first)
2. Extracts **KB** numbers, **CVE-####-…** IDs, and **MSRC severity**
3. Builds an inventory of **already installed KBs**
4. (Optional) Downloads recent MSRC monthly CVRF feeds and lists **required security KBs** for this Windows edition that are not installed and not already pending

Configure under **Options → Update sources** (CVE scanner, prioritize security, security-only, MSRC online, months to scan).

Shortcuts: `F5` scan · `F6` check updates · `Ctrl+S` export · `Esc` cancel  

**Help → About Windows Patch Manager** shows version and publisher information.

### CLI

```text
WindowsPatchManager.exe --scan --no-ui
WindowsPatchManager.exe --check-updates --no-ui
WindowsPatchManager.exe --list-updates --no-ui
WindowsPatchManager.exe --update-all --no-confirm --no-ui
WindowsPatchManager.exe --export programs.json --no-ui
WindowsPatchManager.exe --schedule-create
```

## Configuration

`%APPDATA%\Skywere Industries\WindowsPatchManager\config.json`

## Architecture

```
src/ApplicationUpdater/          WPF application (WindowsPatchManager.exe)
installer/wix/                   WiX MSI + Burn Setup
build-installer.ps1              Release packaging
```

## Publisher

**Skywere Industries**

# Windows Patch Manager

Windows software update manager, scan installed applications and install available updates.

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

The installer creates **Start Menu** and **Desktop** shortcuts under Skywere Industries (both on by default; you can uncheck them).

### GUI

1. Launch **Windows Patch Manager**
2. Use tabs: **Programs** · **Drivers** · **Windows Update / CVE**
3. **Scan** / **Check updates** — for programs, drivers, and Windows Update / CVE together (all scanned in parallel)
4. Use **Filter** and the **Source** list to show one updater (Appx, VS Code, winget, Steam, …)
5. Columns show **Current**, **Available**, **Severity** / **CVE** / **KB** (WU tab), **Progress %**, **Last updated**
6. Select items (or **Update all**) to install; when finished the list refreshes automatically (no completion dialog)

### Update sources (Options → Update sources)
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

### CLI

```text
WindowsPatchManager.exe --scan --no-ui
WindowsPatchManager.exe --check-updates --no-ui
WindowsPatchManager.exe --list-updates --no-ui
WindowsPatchManager.exe --update-all --no-confirm --no-ui
WindowsPatchManager.exe --export programs.json --no-ui
WindowsPatchManager.exe --schedule-create
```

## License
This repository is licensed under the MIT License as provided in the LICENSE file included with the project.
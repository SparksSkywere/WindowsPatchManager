using System.IO;
using System.Text.Json;
using ApplicationUpdater.Helpers;
using ApplicationUpdater.Models;

namespace ApplicationUpdater.Services;

/// <summary>
/// Windows AppX / MSIX inventory via Get-AppxPackage.
/// Store updates are discovered via the Windows Store WU service and winget msstore,
/// and applied through those channels — not via a synthetic “scan” list row.
/// </summary>
public sealed class AppxUpdateService : IExtraUpdateSource
{
    public const string WingetIdPrefix = "winget:";

    public PackageSource Source => PackageSource.Appx;

    private readonly ConfigService _config;
    private readonly LogService _log;
    private readonly WingetService _winget;
    private readonly WindowsUpdateService _windowsUpdate;

    public AppxUpdateService(
        ConfigService config,
        LogService log,
        WingetService winget,
        WindowsUpdateService windowsUpdate)
    {
        _config = config;
        _log = log;
        _winget = winget;
        _windowsUpdate = windowsUpdate;
    }

    public bool IsEnabled => _config.Config.UpdateSources.Appx.Enabled;

    public async Task<IReadOnlyList<ProgramInfo>> ScanAsync(
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
            return [];

        progress?.Report(new ScanProgress { Message = "Scanning Appx / MSIX packages…", Percent = 20 });
        var packages = await ListPackagesAsync(ct).ConfigureAwait(false);
        _log.Info($"Appx scan found {packages.Count} package(s).");
        progress?.Report(new ScanProgress { Message = $"Found {packages.Count} Appx package(s)", Percent = 100 });
        return packages;
    }

    public async Task<IReadOnlyList<ProgramInfo>> CheckUpdatesAsync(
        IReadOnlyList<ProgramInfo> existing,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
            return [];

        progress?.Report(new ScanProgress { Message = "Checking Appx / Store updates…", Percent = 20 });
        var packages = await ListPackagesAsync(ct).ConfigureAwait(false);
        if (packages.Count == 0)
        {
            _log.Info("Appx check: no packages to compare.");
            progress?.Report(new ScanProgress { Message = "No Appx packages", Percent = 100 });
            return [];
        }

        // Ask the Store to refresh its update catalog, then read pending updates.
        progress?.Report(new ScanProgress { Message = "Requesting Microsoft Store update scan…", Percent = 35 });
        await TriggerStoreUpdateScanAsync(ct).ConfigureAwait(false);

        var storeUpgrades = existing
            .Where(p => p.UpdateAvailable &&
                        p.Source is PackageSource.MicrosoftStore or PackageSource.Winget)
            .ToList();

        // Also pull current msstore upgrades directly (covers Store apps winget knows about).
        try
        {
            if (_config.Config.UpdateSources.MicrosoftStore.Enabled)
            {
                var msstore = await _winget.ListUpgradesAsync(ct).ConfigureAwait(false);
                foreach (var u in msstore.Where(p =>
                             p.Source == PackageSource.MicrosoftStore ||
                             string.Equals(p.Notes, "msstore", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!storeUpgrades.Any(x =>
                            string.Equals(x.PackageId, u.PackageId, StringComparison.OrdinalIgnoreCase)))
                        storeUpgrades.Add(u);
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Appx msstore upgrade query failed: {ex.Message}");
        }

        IReadOnlyList<ProgramInfo> storeWu = [];
        try
        {
            // Brief pause so the Store scan can publish results to the WU store service.
            await Task.Delay(1500, ct).ConfigureAwait(false);
            storeWu = await _windowsUpdate.SearchStoreAppUpdatesAsync(progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn($"Appx Store WU query failed: {ex.Message}");
        }

        var existingById = existing
            .Where(p => p.Source == PackageSource.Appx &&
                        !string.IsNullOrWhiteSpace(p.PackageId) &&
                        p.UpdateAvailable)
            .GroupBy(p => p.PackageId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var result = new List<ProgramInfo>();
        var storeSigned = 0;
        var matched = 0;
        foreach (var pkg in packages)
        {
            if (IsStoreSignature(pkg.Notes))
                storeSigned++;

            if (existingById.TryGetValue(pkg.PackageId, out var prior))
            {
                pkg.UpdateAvailable = true;
                pkg.AvailableVersion = prior.AvailableVersion;
                pkg.DownloadUrl = prior.DownloadUrl;
                if (!string.IsNullOrWhiteSpace(prior.Notes) && !IsStoreSignature(prior.Notes))
                    pkg.Notes = prior.Notes;
            }

            if (!pkg.UpdateAvailable)
            {
                var upgrade = storeUpgrades.FirstOrDefault(u => MatchesStoreUpgrade(pkg, u));
                if (upgrade is not null)
                {
                    pkg.UpdateAvailable = true;
                    pkg.AvailableVersion = upgrade.AvailableVersion;
                    pkg.DownloadUrl = WingetIdPrefix + upgrade.PackageId;
                    pkg.Notes = $"Store · winget {upgrade.PackageId}";
                }
            }

            if (!pkg.UpdateAvailable)
            {
                var wu = storeWu.FirstOrDefault(u => MatchesStoreUpgrade(pkg, u));
                if (wu is not null)
                {
                    pkg.UpdateAvailable = true;
                    pkg.AvailableVersion = string.IsNullOrWhiteSpace(wu.AvailableVersion)
                        ? "Store update"
                        : wu.AvailableVersion;
                    if (!string.IsNullOrWhiteSpace(wu.PackageId))
                        pkg.DownloadUrl = "wu:" + wu.PackageId;
                    pkg.Notes = wu.Notes ?? "Windows Store update";
                }
            }

            // Only surface packages that actually need an update (avoids flooding Programs).
            if (!pkg.UpdateAvailable)
                continue;

            matched++;
            result.Add(pkg);
        }

        _log.Info(
            $"Appx check: {packages.Count} package(s), {storeSigned} Store-signed, " +
            $"{matched} with a matching update.");
        progress?.Report(new ScanProgress
        {
            Message = matched == 0
                ? "No Appx / Store updates found"
                : $"Found {matched} Appx / Store update(s)",
            Percent = 100
        });
        return result;
    }

    public async Task<UpdateResult> UpgradeAsync(
        ProgramInfo program,
        IProgress<UpdateProgress>? progress = null,
        int completed = 0,
        int total = 1,
        CancellationToken ct = default)
    {
        var result = new UpdateResult { Program = program, StartTime = DateTime.Now };
        try
        {
            progress?.Report(new UpdateProgress
            {
                ProgramName = program.Name,
                ProgramKey = program.DisplayKey,
                Completed = completed,
                Total = total,
                ItemPercent = 20,
                IsStarting = true,
                Message = "Updating Appx package…"
            });

            if (!string.IsNullOrWhiteSpace(program.DownloadUrl) &&
                program.DownloadUrl.StartsWith("wu:", StringComparison.OrdinalIgnoreCase))
            {
                var proxy = program.Clone();
                proxy.PackageId = program.DownloadUrl["wu:".Length..].Trim();
                proxy.Source = PackageSource.WindowsUpdate;
                var wuResult = await _windowsUpdate.InstallAsync(proxy, progress, completed, total, ct)
                    .ConfigureAwait(false);
                result.Success = wuResult.Success;
                result.ErrorMessage = wuResult.ErrorMessage;
                result.Output = wuResult.Output;
                if (result.Success)
                {
                    program.UpdateAvailable = false;
                    program.AvailableVersion = string.Empty;
                    program.LastUpdated = DateTime.Now;
                }
            }
            else if (!string.IsNullOrWhiteSpace(program.DownloadUrl) &&
                     program.DownloadUrl.StartsWith(WingetIdPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var wingetId = program.DownloadUrl[WingetIdPrefix.Length..].Trim();
                var proxy = program.Clone();
                proxy.PackageId = wingetId;
                proxy.Source = PackageSource.MicrosoftStore;
                var wingetResult = await _winget.UpgradeAsync(proxy, ct).ConfigureAwait(false);
                result.Success = wingetResult.Success;
                result.ErrorMessage = wingetResult.ErrorMessage;
                result.Output = wingetResult.Output;
                if (result.Success)
                {
                    program.UpdateAvailable = false;
                    program.AvailableVersion = string.Empty;
                    if (!VersionText.IsUnknown(proxy.Version))
                        program.Version = proxy.Version;
                    program.LastUpdated = DateTime.Now;
                }
            }
            else
            {
                // No mapped winget/WU id — request a Store catalog refresh; caller can Check again.
                await TriggerStoreUpdateScanAsync(ct).ConfigureAwait(false);
                result.Success = false;
                result.ErrorMessage =
                    "No installable Store/winget id for this Appx package. " +
                    "A Store update scan was requested — run Check updates again shortly.";
                _log.Warn($"{program.Name}: {result.ErrorMessage}");
            }
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _log.Error($"Appx update error: {ex.Message}");
        }

        result.EndTime = DateTime.Now;
        progress?.Report(new UpdateProgress
        {
            ProgramName = program.Name,
            ProgramKey = program.DisplayKey,
            Completed = completed + 1,
            Total = total,
            ItemPercent = 100,
            Success = result.Success,
            Message = result.Success ? "Updated" : result.ErrorMessage
        });
        return result;
    }

    /// <summary>
    /// Asks Windows to scan for Store / modern-app updates (background). Does not install.
    /// </summary>
    private async Task TriggerStoreUpdateScanAsync(CancellationToken ct)
    {
        const string script =
            "$n='root\\cimv2\\mdm\\dmmap'; " +
            "$c='MDM_EnterpriseModernAppManagement_AppManagement01'; " +
            "try { " +
            "  Get-CimInstance -Namespace $n -ClassName $c -ErrorAction Stop | " +
            "    Invoke-CimMethod -MethodName UpdateScanMethod | Out-Null; " +
            "  'OK' " +
            "} catch { " +
            "  $_.Exception.Message; exit 1 " +
            "}";

        try
        {
            var proc = await PowerShellRunner.RunCommandAsync(script, ct, timeoutSeconds: 120)
                .ConfigureAwait(false);
            if (proc.Success || proc.CombinedOutput.Contains("OK", StringComparison.OrdinalIgnoreCase))
                _log.Info("Microsoft Store update scan requested.");
            else
                _log.Warn($"Microsoft Store update scan: {proc.CombinedOutput.Trim()}");
        }
        catch (Exception ex)
        {
            _log.Warn($"Microsoft Store update scan failed: {ex.Message}");
        }
    }

    private async Task<List<ProgramInfo>> ListPackagesAsync(CancellationToken ct)
    {
        // ConvertTo-Json emits SignatureKind as an int on Windows PowerShell (Store=3, System=4).
        const string script =
            "$pkgs = @(Get-AppxPackage | Where-Object { " +
            "  -not $_.IsFramework -and " +
            "  [int]$_.SignatureKind -ne 4 -and " +
            "  $_.Name -notmatch '\\.(Resources|languagepack)$' }); " +
            "if ($pkgs.Count -eq 0) { " +
            "  $pkgs = @(Get-AppxPackage -AllUsers -ErrorAction SilentlyContinue | Where-Object { " +
            "    -not $_.IsFramework -and [int]$_.SignatureKind -ne 4 -and " +
            "    $_.Name -notmatch '\\.(Resources|languagepack)$' }); " +
            "} " +
            "$pkgs | Select-Object Name, PackageFullName, PackageFamilyName, Version, Publisher, InstallLocation, " +
            "  @{N='SignatureKind';E={[int]$_.SignatureKind}}, " +
            "  @{N='Signature';E={$_.SignatureKind.ToString()}} | " +
            "ConvertTo-Json -Compress -Depth 3";

        var proc = await PowerShellRunner.RunCommandAsync(script, ct, timeoutSeconds: 120).ConfigureAwait(false);
        if (!proc.Success && string.IsNullOrWhiteSpace(proc.StdOut))
            _log.Warn($"Get-AppxPackage failed (exit {proc.ExitCode}): {proc.StdErr.Trim()}");
        var elements = PowerShellRunner.ParseArrayOrObject(proc.StdOut);
        var list = new List<ProgramInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var el in elements)
        {
            var name = PowerShellRunner.GetString(el, "Name") ?? string.Empty;
            var family = PowerShellRunner.GetString(el, "PackageFamilyName") ?? string.Empty;
            var version = PowerShellRunner.GetString(el, "Version") ?? "Unknown";
            var publisherRaw = PowerShellRunner.GetString(el, "Publisher") ?? string.Empty;
            var location = PowerShellRunner.GetString(el, "InstallLocation") ?? string.Empty;
            var signature = PowerShellRunner.GetString(el, "Signature")
                            ?? PowerShellRunner.GetString(el, "SignatureKind")
                            ?? string.Empty;

            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(family))
                continue;

            var id = "appx:" + (string.IsNullOrWhiteSpace(family) ? name : family);
            if (!seen.Add(id))
                continue;

            var kindLabel = SignatureLabel(signature);
            list.Add(new ProgramInfo
            {
                Name = string.IsNullOrWhiteSpace(name) ? HumanizeAppxName(family) : name,
                PackageId = id,
                Version = version,
                Publisher = PublisherFromDn(publisherRaw),
                InstallLocation = location,
                Source = PackageSource.Appx,
                Origin = "Appx",
                Notes = kindLabel
            });
        }

        return list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static bool MatchesStoreUpgrade(ProgramInfo appx, ProgramInfo upgrade)
    {
        var family = appx.PackageId ?? string.Empty;
        if (family.StartsWith("appx:", StringComparison.OrdinalIgnoreCase))
            family = family["appx:".Length..];
        var familyRoot = family.Split('_')[0];
        var leaf = familyRoot.Contains('.')
            ? familyRoot[(familyRoot.LastIndexOf('.') + 1)..]
            : familyRoot;

        var familyNorm = Normalize(familyRoot);
        var leafNorm = Normalize(leaf);
        var nameNorm = Normalize(appx.Name);
        var upNorm = Normalize(upgrade.Name);
        if (upNorm.Length < 5)
            return false;

        if (nameNorm == upNorm || leafNorm == upNorm || familyNorm == upNorm)
            return true;
        if (upNorm.Length >= 6 &&
            (familyNorm.Contains(upNorm) || nameNorm.Contains(upNorm) || leafNorm.Contains(upNorm)))
            return true;
        if (leafNorm.Length >= 6 && upNorm.Contains(leafNorm))
            return true;
        return false;
    }

    internal static bool IsStoreSignature(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return false;
        if (kind.Equals("Store", StringComparison.OrdinalIgnoreCase) ||
            kind.Equals("Enterprise", StringComparison.OrdinalIgnoreCase))
            return true;
        return kind is "2" or "3";
    }

    private static string SignatureLabel(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        return raw switch
        {
            "0" => "None",
            "1" => "Developer",
            "2" => "Enterprise",
            "3" => "Store",
            "4" => "System",
            _ => raw
        };
    }

    private static string Normalize(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;
        return new string(name.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    }

    private static string HumanizeAppxName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return name;
        var leaf = name.Contains('.') ? name[(name.LastIndexOf('.') + 1)..] : name;
        if (leaf.Length < 3)
            leaf = name;
        return leaf.Replace('_', ' ');
    }

    private static string PublisherFromDn(string dn)
    {
        if (string.IsNullOrWhiteSpace(dn))
            return string.Empty;
        const string cn = "CN=";
        var idx = dn.IndexOf(cn, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return dn.Length > 48 ? dn[..48] : dn;
        var rest = dn[(idx + cn.Length)..];
        var end = rest.IndexOf(',');
        return (end > 0 ? rest[..end] : rest).Trim();
    }
}

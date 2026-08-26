using ApplicationUpdater.Helpers;
using ApplicationUpdater.Models;

namespace ApplicationUpdater.Services;

/// <summary>Installed PowerShell Gallery modules via Get-InstalledModule / Update-Module.</summary>
public sealed class PowerShellGalleryService : IExtraUpdateSource
{
    public PackageSource Source => PackageSource.PowerShellGallery;

    private readonly ConfigService _config;
    private readonly LogService _log;

    public PowerShellGalleryService(ConfigService config, LogService log)
    {
        _config = config;
        _log = log;
    }

    public bool IsEnabled => _config.Config.UpdateSources.PowerShellGallery.Enabled;

    public async Task<IReadOnlyList<ProgramInfo>> ScanAsync(
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
            return [];

        progress?.Report(new ScanProgress { Message = "Scanning PowerShell Gallery modules…", Percent = 20 });
        var list = await ListInstalledAsync(ct).ConfigureAwait(false);
        _log.Info($"PowerShell Gallery scan found {list.Count} module(s).");
        progress?.Report(new ScanProgress { Message = $"Found {list.Count} PowerShell module(s)", Percent = 100 });
        return list;
    }

    public async Task<IReadOnlyList<ProgramInfo>> CheckUpdatesAsync(
        IReadOnlyList<ProgramInfo> existing,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
            return [];

        progress?.Report(new ScanProgress { Message = "Checking PowerShell Gallery updates…", Percent = 30 });
        var installed = await ListInstalledAsync(ct).ConfigureAwait(false);
        if (installed.Count == 0)
        {
            progress?.Report(new ScanProgress { Message = "No PowerShell Gallery modules", Percent = 100 });
            return [];
        }

        var names = string.Join(",", installed.Select(p =>
        {
            var id = p.PackageId.StartsWith("psgal:", StringComparison.OrdinalIgnoreCase)
                ? p.PackageId["psgal:".Length..]
                : p.PackageId;
            return "'" + id.Replace("'", "''") + "'";
        }));

        var script =
            "$ProgressPreference='SilentlyContinue'; " +
            $"$latest = Find-Module -Name @({names}) -ErrorAction SilentlyContinue; " +
            "$latest | Select-Object Name, Version | ConvertTo-Json -Compress";

        var proc = await PowerShellRunner.RunCommandAsync(script, ct, timeoutSeconds: 180).ConfigureAwait(false);
        var latest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in PowerShellRunner.ParseArrayOrObject(proc.StdOut))
        {
            var name = PowerShellRunner.GetString(el, "Name");
            var version = PowerShellRunner.GetString(el, "Version");
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(version))
                latest[name] = version;
        }

        foreach (var mod in installed)
        {
            var id = mod.PackageId.StartsWith("psgal:", StringComparison.OrdinalIgnoreCase)
                ? mod.PackageId["psgal:".Length..]
                : mod.PackageId;
            if (latest.TryGetValue(id, out var ver) &&
                VersionComparer.IsNewer(mod.Version, ver) == true)
            {
                mod.UpdateAvailable = true;
                mod.AvailableVersion = ver;
            }
        }

        progress?.Report(new ScanProgress { Message = "PowerShell Gallery check finished", Percent = 100 });
        return installed;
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
            var id = program.PackageId.StartsWith("psgal:", StringComparison.OrdinalIgnoreCase)
                ? program.PackageId["psgal:".Length..]
                : program.PackageId;

            progress?.Report(new UpdateProgress
            {
                ProgramName = program.Name,
                ProgramKey = program.DisplayKey,
                Completed = completed,
                Total = total,
                ItemPercent = 25,
                IsStarting = true,
                Message = $"Update-Module {id}…"
            });

            var escaped = id.Replace("'", "''");
            // -AcceptLicense covers modules (and their dependencies) that require license agreement.
            var acceptLicense = _config.Config.UpdateBehavior.AcceptAgreements
                ? " -AcceptLicense"
                : string.Empty;
            var script =
                "$ProgressPreference='SilentlyContinue'; " +
                $"Update-Module -Name '{escaped}' -Force{acceptLicense} -ErrorAction Stop; 'OK'";

            var proc = await PowerShellRunner.RunCommandAsync(script, ct, timeoutSeconds: 300).ConfigureAwait(false);
            result.Output = proc.CombinedOutput;

            // Retry with Install-Module when Update-Module still demands license acceptance
            // or fails on a dependent package that needs an explicit install.
            if (!proc.Success &&
                _config.Config.UpdateBehavior.AcceptAgreements &&
                (proc.CombinedOutput.Contains("AcceptLicense", StringComparison.OrdinalIgnoreCase) ||
                 proc.CombinedOutput.Contains("License Acceptance", StringComparison.OrdinalIgnoreCase)))
            {
                _log.Info($"{program.Name}: retrying PowerShell Gallery update with Install-Module -AcceptLicense…");
                var installScript =
                    "$ProgressPreference='SilentlyContinue'; " +
                    $"Install-Module -Name '{escaped}' -Force -AllowClobber -Scope AllUsers -AcceptLicense -ErrorAction Stop; 'OK'";
                proc = await PowerShellRunner.RunCommandAsync(installScript, ct, timeoutSeconds: 300)
                    .ConfigureAwait(false);
                result.Output += "\n\n" + proc.CombinedOutput;
            }
            result.Success = proc.Success ||
                             proc.CombinedOutput.Contains("OK", StringComparison.OrdinalIgnoreCase);

            if (result.Success)
            {
                if (!VersionText.IsUnknown(program.AvailableVersion))
                    program.Version = program.AvailableVersion.Trim();
                program.UpdateAvailable = false;
                program.AvailableVersion = string.Empty;
                program.LastUpdated = DateTime.Now;
                _log.Success($"Updated {program.Name} via PowerShell Gallery → {program.Version}");
            }
            else
            {
                result.ErrorMessage = string.IsNullOrWhiteSpace(proc.CombinedOutput)
                    ? $"Update-Module failed (exit {proc.ExitCode})."
                    : proc.CombinedOutput.Trim();
                _log.Error(result.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _log.Error($"PowerShell Gallery update error: {ex.Message}");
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

    private async Task<List<ProgramInfo>> ListInstalledAsync(CancellationToken ct)
    {
        const string script =
            "$ProgressPreference='SilentlyContinue'; " +
            "Get-InstalledModule -ErrorAction SilentlyContinue | " +
            "Select-Object Name, Version, Author | ConvertTo-Json -Compress";

        var proc = await PowerShellRunner.RunCommandAsync(script, ct, timeoutSeconds: 90).ConfigureAwait(false);
        var list = new List<ProgramInfo>();
        foreach (var el in PowerShellRunner.ParseArrayOrObject(proc.StdOut))
        {
            var name = PowerShellRunner.GetString(el, "Name");
            if (string.IsNullOrWhiteSpace(name))
                continue;

            list.Add(new ProgramInfo
            {
                Name = name,
                PackageId = "psgal:" + name,
                Version = PowerShellRunner.GetString(el, "Version") ?? "Unknown",
                Publisher = PowerShellRunner.GetString(el, "Author") ?? "PowerShell Gallery",
                Source = PackageSource.PowerShellGallery,
                Origin = "PowerShell Gallery"
            });
        }

        return list;
    }
}

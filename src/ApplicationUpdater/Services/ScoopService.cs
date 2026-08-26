using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using ApplicationUpdater.Helpers;
using ApplicationUpdater.Models;

namespace ApplicationUpdater.Services;

/// <summary>Scoop user-space package manager (<c>scoop list</c> / <c>scoop status</c> / <c>scoop update</c>).</summary>
public sealed class ScoopService : IExtraUpdateSource
{
    public PackageSource Source => PackageSource.Scoop;

    private readonly ConfigService _config;
    private readonly LogService _log;
    private string? _scoopPath;
    private bool? _available;

    public ScoopService(ConfigService config, LogService log)
    {
        _config = config;
        _log = log;
    }

    public bool IsEnabled => _config.Config.UpdateSources.Scoop.Enabled;

    public async Task<IReadOnlyList<ProgramInfo>> ScanAsync(
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled || !await IsAvailableAsync(ct).ConfigureAwait(false))
            return [];

        progress?.Report(new ScanProgress { Message = "Scanning Scoop packages…", Percent = 20 });
        var list = await ListInstalledAsync(ct).ConfigureAwait(false);
        _log.Info($"Scoop scan found {list.Count} package(s).");
        progress?.Report(new ScanProgress { Message = $"Found {list.Count} Scoop package(s)", Percent = 100 });
        return list;
    }

    public async Task<IReadOnlyList<ProgramInfo>> CheckUpdatesAsync(
        IReadOnlyList<ProgramInfo> existing,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled || !await IsAvailableAsync(ct).ConfigureAwait(false))
            return [];

        progress?.Report(new ScanProgress { Message = "Checking Scoop updates…", Percent = 30 });
        var installed = await ListInstalledAsync(ct).ConfigureAwait(false);
        var outdated = await ListOutdatedAsync(ct).ConfigureAwait(false);
        var byId = outdated.ToDictionary(p => p.PackageId, StringComparer.OrdinalIgnoreCase);

        foreach (var p in installed)
        {
            if (byId.TryGetValue(p.PackageId, out var u) &&
                VersionComparer.IsNewer(p.Version, u.AvailableVersion) == true)
            {
                p.UpdateAvailable = true;
                p.AvailableVersion = u.AvailableVersion;
            }
        }

        foreach (var u in outdated)
        {
            if (installed.All(p => !string.Equals(p.PackageId, u.PackageId, StringComparison.OrdinalIgnoreCase)))
                installed.Add(u);
        }

        progress?.Report(new ScanProgress { Message = "Scoop update check finished", Percent = 100 });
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
            if (!await IsAvailableAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException("Scoop is not installed.");

            var id = program.PackageId.StartsWith("scoop:", StringComparison.OrdinalIgnoreCase)
                ? program.PackageId["scoop:".Length..]
                : program.PackageId;

            progress?.Report(new UpdateProgress
            {
                ProgramName = program.Name,
                ProgramKey = program.DisplayKey,
                Completed = completed,
                Total = total,
                ItemPercent = 25,
                IsStarting = true,
                Message = $"scoop update {id}…"
            });

            var proc = await RunScoopAsync(["update", id], ct, 600).ConfigureAwait(false);
            result.Output = proc.CombinedOutput;
            result.Success = proc.Success ||
                             proc.CombinedOutput.Contains("latest version", StringComparison.OrdinalIgnoreCase) ||
                             proc.CombinedOutput.Contains("was installed", StringComparison.OrdinalIgnoreCase) ||
                             proc.CombinedOutput.Contains("is already", StringComparison.OrdinalIgnoreCase);

            if (result.Success)
            {
                if (!VersionText.IsUnknown(program.AvailableVersion))
                    program.Version = program.AvailableVersion.Trim();
                program.UpdateAvailable = false;
                program.AvailableVersion = string.Empty;
                program.LastUpdated = DateTime.Now;
                _log.Success($"Updated {program.Name} via Scoop → {program.Version}");
            }
            else
            {
                result.ErrorMessage = string.IsNullOrWhiteSpace(proc.CombinedOutput)
                    ? $"scoop update failed (exit {proc.ExitCode})."
                    : proc.CombinedOutput.Trim().Split('\n').LastOrDefault()?.Trim()
                      ?? $"scoop update failed (exit {proc.ExitCode}).";
                _log.Error(result.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _log.Error($"Scoop update error: {ex.Message}");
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

    private async Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        if (_available.HasValue)
            return _available.Value;

        _scoopPath = FindScoop();
        if (string.IsNullOrWhiteSpace(_scoopPath))
        {
            if (await ProcessRunner.CommandExistsAsync("scoop", ct).ConfigureAwait(false))
                _scoopPath = "scoop";
        }

        _available = !string.IsNullOrWhiteSpace(_scoopPath);
        if (_available == true)
            _log.Info($"Scoop detected ({_scoopPath}).");
        return _available.Value;
    }

    private static string? FindScoop()
    {
        var env = Environment.GetEnvironmentVariable("SCOOP");
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(env))
            roots.Add(env);
        roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop"));

        foreach (var root in roots)
        {
            var cmd = Path.Combine(root, "shims", "scoop.cmd");
            if (File.Exists(cmd))
                return cmd;
            var ps1 = Path.Combine(root, "apps", "scoop", "current", "bin", "scoop.ps1");
            if (File.Exists(ps1))
                return cmd; // still prefer shim when present
        }

        return null;
    }

    private async Task<List<ProgramInfo>> ListInstalledAsync(CancellationToken ct)
    {
        var export = await RunScoopAsync(["export"], ct, 90).ConfigureAwait(false);
        var fromExport = ParseExport(export.StdOut);
        if (fromExport.Count > 0)
            return fromExport;

        var list = await RunScoopAsync(["list"], ct, 90).ConfigureAwait(false);
        return ParseList(list.StdOut);
    }

    private async Task<List<ProgramInfo>> ListOutdatedAsync(CancellationToken ct)
    {
        var status = await RunScoopAsync(["status"], ct, 180).ConfigureAwait(false);
        return ParseStatus(status.StdOut);
    }

    private List<ProgramInfo> ParseExport(string json)
    {
        var list = new List<ProgramInfo>();
        if (string.IsNullOrWhiteSpace(json))
            return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("apps", out var apps) ||
                apps.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var app in apps.EnumerateArray())
            {
                var name = app.TryGetProperty("Name", out var n) ? n.GetString() : null;
                var version = app.TryGetProperty("Version", out var v) ? v.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                list.Add(Make(name, version ?? "Unknown", update: false, available: string.Empty));
            }
        }
        catch
        {
            // not JSON — older scoop
        }

        return list;
    }

    private List<ProgramInfo> ParseList(string text)
    {
        var list = new List<ProgramInfo>();
        foreach (var raw in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.StartsWith("Installed", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("Name", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("---", StringComparison.Ordinal))
                continue;

            var parts = Regex.Split(raw.Trim(), @"\s+");
            if (parts.Length < 2)
                continue;
            var id = parts[0].Trim();
            if (id.Equals("scoop", StringComparison.OrdinalIgnoreCase) && parts.Length == 1)
                continue;
            list.Add(Make(id, parts[1].Trim(), update: false, available: string.Empty));
        }

        return list;
    }

    private List<ProgramInfo> ParseStatus(string text)
    {
        var list = new List<ProgramInfo>();
        foreach (var raw in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // "7zip: 23.01 -> 24.08"  or table "7zip  23.01  24.08"
            var arrow = Regex.Match(raw, @"^(?<id>[\w\-\.]+)\s*:\s*(?<cur>\S+)\s*->\s*(?<new>\S+)");
            if (arrow.Success)
            {
                list.Add(Make(
                    arrow.Groups["id"].Value,
                    arrow.Groups["cur"].Value,
                    update: true,
                    available: arrow.Groups["new"].Value));
                continue;
            }

            var parts = Regex.Split(raw.Trim(), @"\s+");
            if (parts.Length >= 3 &&
                !parts[0].Equals("Name", StringComparison.OrdinalIgnoreCase) &&
                Regex.IsMatch(parts[1], @"\d") &&
                Regex.IsMatch(parts[2], @"\d"))
            {
                list.Add(Make(parts[0], parts[1], update: true, available: parts[2]));
            }
        }

        return list;
    }

    private ProgramInfo Make(string id, string version, bool update, string available) => new()
    {
        Name = id,
        PackageId = "scoop:" + id,
        Version = version,
        Publisher = "Scoop",
        Source = PackageSource.Scoop,
        Origin = "Scoop",
        UpdateAvailable = update,
        AvailableVersion = available
    };

    private Task<ProcessResult> RunScoopAsync(string[] args, CancellationToken ct, int timeout)
    {
        var exe = _scoopPath ?? "scoop";
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var joined = string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
            return ProcessRunner.RunAsync(
                "cmd.exe",
                ["/c", $"\"{exe}\" {joined}"],
                ct,
                timeoutSeconds: timeout);
        }

        return ProcessRunner.RunAsync(exe, args, ct, timeoutSeconds: timeout);
    }
}

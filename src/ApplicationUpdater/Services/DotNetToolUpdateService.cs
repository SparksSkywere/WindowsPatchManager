using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using ApplicationUpdater.Helpers;
using ApplicationUpdater.Models;

namespace ApplicationUpdater.Services;

/// <summary>.NET global tools via <c>dotnet tool list -g</c> and nuget.org version index.</summary>
public sealed class DotNetToolUpdateService : IExtraUpdateSource
{
    public PackageSource Source => PackageSource.DotNetTool;

    private readonly ConfigService _config;
    private readonly LogService _log;
    private static readonly HttpClient Http = CreateClient();
    private string? _dotnet;

    public DotNetToolUpdateService(ConfigService config, LogService log)
    {
        _config = config;
        _log = log;
    }

    public bool IsEnabled => _config.Config.UpdateSources.DotNetTool.Enabled;

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"WindowsPatchManager/{AppInfo.Version} (+https://github.com/{AppInfo.GitHubOwner}/{AppInfo.GitHubRepo})");
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return c;
    }

    public async Task<IReadOnlyList<ProgramInfo>> ScanAsync(
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled || !await EnsureDotNetAsync(ct).ConfigureAwait(false))
            return [];

        progress?.Report(new ScanProgress { Message = "Scanning .NET global tools…", Percent = 20 });
        var list = await ListInstalledAsync(ct).ConfigureAwait(false);
        _log.Info($"dotnet tool scan found {list.Count} tool(s).");
        progress?.Report(new ScanProgress { Message = $"Found {list.Count} .NET tool(s)", Percent = 100 });
        return list;
    }

    public async Task<IReadOnlyList<ProgramInfo>> CheckUpdatesAsync(
        IReadOnlyList<ProgramInfo> existing,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled || !await EnsureDotNetAsync(ct).ConfigureAwait(false))
            return [];

        progress?.Report(new ScanProgress { Message = "Checking .NET tool updates…", Percent = 30 });
        var list = await ListInstalledAsync(ct).ConfigureAwait(false);
        foreach (var tool in list)
        {
            ct.ThrowIfCancellationRequested();
            var id = tool.PackageId.StartsWith("dotnet:", StringComparison.OrdinalIgnoreCase)
                ? tool.PackageId["dotnet:".Length..]
                : tool.PackageId;
            var latest = await QueryNugetLatestAsync(id, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(latest) &&
                VersionComparer.IsNewer(tool.Version, latest) == true)
            {
                tool.UpdateAvailable = true;
                tool.AvailableVersion = latest!;
            }
        }

        progress?.Report(new ScanProgress { Message = ".NET tool update check finished", Percent = 100 });
        return list;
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
            if (!await EnsureDotNetAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException("dotnet SDK was not found.");

            var id = program.PackageId.StartsWith("dotnet:", StringComparison.OrdinalIgnoreCase)
                ? program.PackageId["dotnet:".Length..]
                : program.PackageId;

            progress?.Report(new UpdateProgress
            {
                ProgramName = program.Name,
                ProgramKey = program.DisplayKey,
                Completed = completed,
                Total = total,
                ItemPercent = 25,
                IsStarting = true,
                Message = $"dotnet tool update -g {id}…"
            });

            var proc = await ProcessRunner.RunAsync(
                _dotnet!,
                ["tool", "update", "-g", id],
                ct,
                timeoutSeconds: 300).ConfigureAwait(false);

            result.Output = proc.CombinedOutput;
            result.Success = proc.Success ||
                             proc.CombinedOutput.Contains("was successfully updated", StringComparison.OrdinalIgnoreCase) ||
                             proc.CombinedOutput.Contains("is already installed", StringComparison.OrdinalIgnoreCase);

            if (result.Success)
            {
                if (!VersionText.IsUnknown(program.AvailableVersion))
                    program.Version = program.AvailableVersion.Trim();
                program.UpdateAvailable = false;
                program.AvailableVersion = string.Empty;
                program.LastUpdated = DateTime.Now;
                _log.Success($"Updated {program.Name} via dotnet tool → {program.Version}");
            }
            else
            {
                result.ErrorMessage = string.IsNullOrWhiteSpace(proc.CombinedOutput)
                    ? $"dotnet tool update failed (exit {proc.ExitCode})."
                    : proc.CombinedOutput.Trim();
                _log.Error(result.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _log.Error($"dotnet tool update error: {ex.Message}");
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

    private async Task<bool> EnsureDotNetAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_dotnet) && File.Exists(_dotnet))
            return true;

        var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        if (File.Exists(pf))
        {
            _dotnet = pf;
            return true;
        }

        if (await ProcessRunner.CommandExistsAsync("dotnet", ct).ConfigureAwait(false))
        {
            _dotnet = "dotnet";
            return true;
        }

        return false;
    }

    private async Task<List<ProgramInfo>> ListInstalledAsync(CancellationToken ct)
    {
        var proc = await ProcessRunner.RunAsync(
            _dotnet!,
            ["tool", "list", "-g"],
            ct,
            timeoutSeconds: 60).ConfigureAwait(false);

        var list = new List<ProgramInfo>();
        foreach (var raw in proc.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.StartsWith("Package", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("---", StringComparison.Ordinal) ||
                raw.StartsWith("Id", StringComparison.OrdinalIgnoreCase))
                continue;

            var parts = Regex.Split(raw, @"\s+");
            if (parts.Length < 2)
                continue;

            var id = parts[0].Trim();
            if (string.IsNullOrWhiteSpace(id))
                continue;

            list.Add(new ProgramInfo
            {
                Name = id,
                PackageId = "dotnet:" + id,
                Version = parts[1].Trim(),
                Publisher = ".NET",
                Source = PackageSource.DotNetTool,
                Origin = ".NET tool"
            });
        }

        return list;
    }

    private async Task<string?> QueryNugetLatestAsync(string packageId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(packageId))
            return null;

        var url = $"https://api.nuget.org/v3-flatcontainer/{packageId.ToLowerInvariant()}/index.json";
        try
        {
            using var response = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("versions", out var versions) ||
                versions.ValueKind != JsonValueKind.Array)
                return null;

            string? latest = null;
            foreach (var v in versions.EnumerateArray())
            {
                var s = v.GetString();
                if (string.IsNullOrWhiteSpace(s))
                    continue;
                // Skip prerelease unless that's all we have
                if (s.Contains('-'))
                    continue;
                latest = s;
            }

            return latest;
        }
        catch (Exception ex)
        {
            _log.Warn($"nuget.org lookup failed for {packageId}: {ex.Message}");
            return null;
        }
    }
}

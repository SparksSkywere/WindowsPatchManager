using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using ApplicationUpdater.Helpers;
using ApplicationUpdater.Models;

namespace ApplicationUpdater.Services;

/// <summary>
/// Visual Studio instances via vswhere, channel catalog for available version,
/// and vs_installer.exe to apply updates.
/// </summary>
public sealed class VisualStudioUpdateService : IExtraUpdateSource
{
    public PackageSource Source => PackageSource.VisualStudio;

    private readonly ConfigService _config;
    private readonly LogService _log;
    private static readonly HttpClient Http = CreateClient();

    public VisualStudioUpdateService(ConfigService config, LogService log)
    {
        _config = config;
        _log = log;
    }

    public bool IsEnabled => _config.Config.UpdateSources.VisualStudio.Enabled;

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"WindowsPatchManager/{AppInfo.Version} (+https://github.com/{AppInfo.GitHubOwner}/{AppInfo.GitHubRepo})");
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return c;
    }

    public async Task<IReadOnlyList<ProgramInfo>> ScanAsync(
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
            return [];

        progress?.Report(new ScanProgress { Message = "Scanning Visual Studio…", Percent = 20 });
        var instances = await ListInstancesAsync(ct).ConfigureAwait(false);
        _log.Info(instances.Count == 0
            ? "Visual Studio not detected."
            : $"Visual Studio scan found {instances.Count} instance(s).");
        progress?.Report(new ScanProgress { Message = $"Found {instances.Count} Visual Studio instance(s)", Percent = 100 });
        return instances.Select(i => ToProgram(i, false, string.Empty)).ToList();
    }

    public async Task<IReadOnlyList<ProgramInfo>> CheckUpdatesAsync(
        IReadOnlyList<ProgramInfo> existing,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
            return [];

        progress?.Report(new ScanProgress { Message = "Checking Visual Studio updates…", Percent = 30 });
        var instances = await ListInstancesAsync(ct).ConfigureAwait(false);
        var list = new List<ProgramInfo>();
        foreach (var inst in instances)
        {
            ct.ThrowIfCancellationRequested();
            var latest = await QueryChannelAsync(inst, ct).ConfigureAwait(false);
            var newer = !string.IsNullOrWhiteSpace(latest) &&
                        VersionComparer.IsNewer(inst.Version, latest) == true;
            list.Add(ToProgram(inst, newer, newer ? latest! : string.Empty));
            if (newer)
                _log.Info($"Visual Studio update: {inst.DisplayName} {inst.Version} → {latest}");
        }

        progress?.Report(new ScanProgress { Message = "Visual Studio update check finished", Percent = 100 });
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
            var installer = FindVsInstaller();
            if (installer is null)
                throw new InvalidOperationException("Visual Studio Installer (vs_installer.exe) was not found.");

            var instances = await ListInstancesAsync(ct).ConfigureAwait(false);
            var inst = instances.FirstOrDefault(i =>
                string.Equals(i.PackageId, program.PackageId, StringComparison.OrdinalIgnoreCase));
            if (inst is null || string.IsNullOrWhiteSpace(inst.InstallPath))
                throw new InvalidOperationException("Visual Studio instance path is missing.");

            progress?.Report(new UpdateProgress
            {
                ProgramName = program.Name,
                ProgramKey = program.DisplayKey,
                Completed = completed,
                Total = total,
                ItemPercent = 15,
                IsStarting = true,
                Message = "Updating Visual Studio…"
            });

            var proc = await ProcessRunner.RunAsync(
                installer,
                ["update", "--passive", "--norestart", "--installPath", inst.InstallPath],
                new ProcessRunOptions
                {
                    TimeoutSeconds = 7200,
                    ShowWindow = true,
                    Elevate = true
                },
                ct).ConfigureAwait(false);

            result.Output = proc.CombinedOutput;
            result.Success = proc.Success || proc.ExitCode is 0 or 3010;

            if (result.Success)
            {
                if (!VersionText.IsUnknown(program.AvailableVersion))
                    program.Version = program.AvailableVersion.Trim();
                program.UpdateAvailable = false;
                program.AvailableVersion = string.Empty;
                program.LastUpdated = DateTime.Now;
                _log.Success($"Updated {program.Name} via Visual Studio Installer.");
            }
            else
            {
                result.ErrorMessage = string.IsNullOrWhiteSpace(proc.CombinedOutput)
                    ? $"vs_installer failed (exit {proc.ExitCode})."
                    : proc.CombinedOutput.Trim();
                _log.Error(result.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _log.Error($"Visual Studio update error: {ex.Message}");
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

    private static ProgramInfo ToProgram(VsInstance inst, bool update, string available) => new()
    {
        Name = inst.DisplayName,
        PackageId = inst.PackageId,
        Version = inst.Version,
        Publisher = "Microsoft Corporation",
        Source = PackageSource.VisualStudio,
        Origin = "Visual Studio",
        UpdateAvailable = update,
        AvailableVersion = available,
        InstallLocation = inst.InstallPath,
        Notes = inst.ChannelId
    };

    private async Task<List<VsInstance>> ListInstancesAsync(CancellationToken ct)
    {
        var vswhere = FindVsWhere();
        if (vswhere is null)
            return [];

        var proc = await ProcessRunner.RunAsync(
            vswhere,
            ["-all", "-prerelease", "-format", "json"],
            ct,
            timeoutSeconds: 45).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(proc.StdOut))
            return [];

        var list = new List<VsInstance>();
        try
        {
            using var doc = JsonDocument.Parse(proc.StdOut);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var path = el.TryGetProperty("installationPath", out var ip) ? ip.GetString() : null;
                var version = el.TryGetProperty("installationVersion", out var iv) ? iv.GetString() : null;
                var name = el.TryGetProperty("displayName", out var dn) ? dn.GetString() : null;
                var id = el.TryGetProperty("instanceId", out var iid) ? iid.GetString() : null;
                var channel = el.TryGetProperty("channelId", out var ch) ? ch.GetString() : null;
                if (string.IsNullOrWhiteSpace(path) && string.IsNullOrWhiteSpace(id))
                    continue;

                list.Add(new VsInstance(
                    "vs:" + (id ?? path ?? name ?? "instance"),
                    string.IsNullOrWhiteSpace(name) ? "Visual Studio" : name!,
                    string.IsNullOrWhiteSpace(version) ? "Unknown" : version!,
                    path ?? string.Empty,
                    channel ?? string.Empty));
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"vswhere JSON parse failed: {ex.Message}");
        }

        return list;
    }

    private async Task<string?> QueryChannelAsync(VsInstance inst, CancellationToken ct)
    {
        var major = "17";
        var ver = inst.Version;
        var firstDot = ver.IndexOf('.');
        if (firstDot > 0)
            major = ver[..firstDot];
        else if (inst.ChannelId.Contains(".18.", StringComparison.Ordinal))
            major = "18";
        else if (inst.ChannelId.Contains(".16.", StringComparison.Ordinal))
            major = "16";

        var preview = inst.ChannelId.Contains("Preview", StringComparison.OrdinalIgnoreCase) ||
                      inst.DisplayName.Contains("Preview", StringComparison.OrdinalIgnoreCase);
        var channel = preview ? "pre" : "release";
        var url = $"https://aka.ms/vs/{major}/{channel}/channel";

        try
        {
            using var response = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("info", out var info))
            {
                if (info.TryGetProperty("productDisplayVersion", out var pdv))
                    return pdv.GetString();
                if (info.TryGetProperty("buildVersion", out var bv))
                    return bv.GetString();
            }

            if (root.TryGetProperty("productDisplayVersion", out var top))
                return top.GetString();
        }
        catch (Exception ex)
        {
            _log.Warn($"Visual Studio channel query failed ({url}): {ex.Message}");
        }

        return null;
    }

    private static string? FindVsWhere()
    {
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var path = Path.Combine(pf86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
        return File.Exists(path) ? path : null;
    }

    private static string? FindVsInstaller()
    {
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var dir = Path.Combine(pf86, "Microsoft Visual Studio", "Installer");
        foreach (var name in new[] { "vs_installer.exe", "setup.exe" })
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path))
                return path;
        }

        return null;
    }

    private sealed record VsInstance(
        string PackageId,
        string DisplayName,
        string Version,
        string InstallPath,
        string ChannelId);
}

using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using ApplicationUpdater.Helpers;
using ApplicationUpdater.Models;
using Microsoft.Win32;

namespace ApplicationUpdater.Services;

/// <summary>
/// Visual Studio Code, Insiders, and compatible editors (VSCodium, Cursor) via
/// <c>product.json</c> + the VS Code update service API.
/// </summary>
public sealed class VsCodeUpdateService : IExtraUpdateSource
{
    public PackageSource Source => PackageSource.VsCode;

    private readonly ConfigService _config;
    private readonly LogService _log;
    private static readonly HttpClient Http = CreateClient();

    public VsCodeUpdateService(ConfigService config, LogService log)
    {
        _config = config;
        _log = log;
    }

    public bool IsEnabled => _config.Config.UpdateSources.VsCode.Enabled;

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"WindowsPatchManager/{AppInfo.Version} (+https://github.com/{AppInfo.GitHubOwner}/{AppInfo.GitHubRepo})");
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return c;
    }

    public Task<IReadOnlyList<ProgramInfo>> ScanAsync(
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
        => Task.Run(() =>
        {
            if (!IsEnabled)
                return (IReadOnlyList<ProgramInfo>)[];

            progress?.Report(new ScanProgress { Message = "Scanning Visual Studio Code…", Percent = 20 });
            var installs = DiscoverInstalls();
            var list = installs.Select(i => ToProgram(i, updateAvailable: false, available: string.Empty, download: null))
                .ToList();
            _log.Info(list.Count == 0
                ? "VS Code / compatible editors not detected."
                : $"VS Code scan found {list.Count} install(s).");
            progress?.Report(new ScanProgress { Message = $"Found {list.Count} VS Code install(s)", Percent = 100 });
            return (IReadOnlyList<ProgramInfo>)list;
        }, ct);

    public async Task<IReadOnlyList<ProgramInfo>> CheckUpdatesAsync(
        IReadOnlyList<ProgramInfo> existing,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
            return [];

        progress?.Report(new ScanProgress { Message = "Checking VS Code updates…", Percent = 30 });
        var installs = DiscoverInstalls();
        if (installs.Count == 0)
        {
            progress?.Report(new ScanProgress { Message = "VS Code not installed", Percent = 100 });
            return [];
        }

        var list = new List<ProgramInfo>();
        foreach (var install in installs)
        {
            ct.ThrowIfCancellationRequested();
            var (available, url) = await QueryUpdateAsync(install, ct).ConfigureAwait(false);
            var newer = !string.IsNullOrWhiteSpace(available) &&
                        VersionComparer.IsNewer(install.Version, available) == true;
            list.Add(ToProgram(install, newer, newer ? available! : string.Empty, newer ? url : null));
            if (newer)
                _log.Info($"VS Code update: {install.DisplayName} {install.Version} → {available}");
        }

        progress?.Report(new ScanProgress { Message = "VS Code update check finished", Percent = 100 });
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
            progress?.Report(new UpdateProgress
            {
                ProgramName = program.Name,
                ProgramKey = program.DisplayKey,
                Completed = completed,
                Total = total,
                ItemPercent = 10,
                IsStarting = true,
                Message = "Checking VS Code update…"
            });

            var installs = DiscoverInstalls();
            var install = installs.FirstOrDefault(i =>
                string.Equals(i.PackageId, program.PackageId, StringComparison.OrdinalIgnoreCase));
            if (install is null)
                throw new InvalidOperationException("This VS Code install is no longer present.");

            var (available, url) = await QueryUpdateAsync(install, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(url))
            {
                if (string.IsNullOrWhiteSpace(available) ||
                    VersionComparer.IsNewer(install.Version, available) != true)
                {
                    program.UpdateAvailable = false;
                    program.AvailableVersion = string.Empty;
                    result.Success = true;
                    _log.Info($"{install.DisplayName} is already up to date ({install.Version}).");
                    return Finish(result, progress, completed, total, true, "Up to date");
                }

                throw new InvalidOperationException("Update is available but no installer URL was returned.");
            }

            progress?.Report(new UpdateProgress
            {
                ProgramName = program.Name,
                ProgramKey = program.DisplayKey,
                Completed = completed,
                Total = total,
                ItemPercent = 35,
                Message = "Downloading VS Code installer…"
            });

            var ext = url.Contains(".msi", StringComparison.OrdinalIgnoreCase) ? ".msi" : ".exe";
            var tmp = Path.Combine(Path.GetTempPath(), $"wpm-vscode-{Guid.NewGuid():N}{ext}");
            await DownloadAsync(url, tmp, ct).ConfigureAwait(false);

            progress?.Report(new UpdateProgress
            {
                ProgramName = program.Name,
                ProgramKey = program.DisplayKey,
                Completed = completed,
                Total = total,
                ItemPercent = 70,
                Message = "Installing VS Code update…"
            });

            ProcessResult proc;
            if (ext == ".msi")
            {
                proc = await ProcessRunner.RunAsync(
                    "msiexec.exe",
                    ["/i", tmp, "/qn", "/norestart"],
                    new ProcessRunOptions
                    {
                        TimeoutSeconds = 1800,
                        ShowWindow = false,
                        Elevate = install.IsSystem
                    },
                    ct).ConfigureAwait(false);
            }
            else
            {
                proc = await ProcessRunner.RunAsync(
                    tmp,
                    ["/VERYSILENT", "/NORESTART", "/MERGETASKS=!runcode", "/CLOSEAPPLICATIONS"],
                    new ProcessRunOptions
                    {
                        TimeoutSeconds = 1800,
                        ShowWindow = false,
                        Elevate = install.IsSystem
                    },
                    ct).ConfigureAwait(false);
            }

            try { File.Delete(tmp); } catch { /* ignore */ }

            result.Output = proc.CombinedOutput;
            result.Success = proc.Success || proc.ExitCode is 0 or 3010;

            if (result.Success)
            {
                var refreshed = DiscoverInstalls()
                    .FirstOrDefault(i => string.Equals(i.PackageId, install.PackageId, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(available))
                    program.Version = available.Trim();
                else if (refreshed is not null)
                    program.Version = refreshed.Version;
                program.UpdateAvailable = false;
                program.AvailableVersion = string.Empty;
                program.LastUpdated = DateTime.Now;
                _log.Success($"Updated {install.DisplayName} → {program.Version}");
            }
            else
            {
                result.ErrorMessage = string.IsNullOrWhiteSpace(proc.CombinedOutput)
                    ? $"VS Code installer failed (exit {proc.ExitCode})."
                    : proc.CombinedOutput.Trim();
                _log.Error(result.ErrorMessage);
            }

            return Finish(result, progress, completed, total, result.Success,
                result.Success ? "Updated" : result.ErrorMessage);
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _log.Error($"VS Code update error: {ex.Message}");
            return Finish(result, progress, completed, total, false, ex.Message);
        }
    }

    private static UpdateResult Finish(
        UpdateResult result,
        IProgress<UpdateProgress>? progress,
        int completed,
        int total,
        bool success,
        string? message)
    {
        result.EndTime = DateTime.Now;
        progress?.Report(new UpdateProgress
        {
            ProgramName = result.Program.Name,
            ProgramKey = result.Program.DisplayKey,
            Completed = completed + 1,
            Total = total,
            ItemPercent = 100,
            Success = success,
            Message = message
        });
        return result;
    }

    private static ProgramInfo ToProgram(VsCodeInstall install, bool updateAvailable, string available, string? download) =>
        new()
        {
            Name = install.DisplayName,
            PackageId = install.PackageId,
            Version = install.Version,
            Publisher = install.Publisher,
            Source = PackageSource.VsCode,
            Origin = "VS Code",
            UpdateAvailable = updateAvailable,
            AvailableVersion = available,
            InstallLocation = install.InstallDir,
            DownloadUrl = download,
            Notes = $"{install.Quality} · {install.Target} · {install.Platform}"
        };

    private async Task<(string? Version, string? Url)> QueryUpdateAsync(VsCodeInstall install, CancellationToken ct)
    {
        var updateRoot = string.IsNullOrWhiteSpace(install.UpdateUrl)
            ? "https://update.code.visualstudio.com"
            : install.UpdateUrl.TrimEnd('/');

        // VS Code / Cursor style: GET {root}/api/update/{platform}/{quality}/{commit}
        if (!string.IsNullOrWhiteSpace(install.Commit) &&
            updateRoot.Contains("update", StringComparison.OrdinalIgnoreCase))
        {
            var url = $"{updateRoot}/api/update/{install.Platform}/{install.Quality}/{install.Commit}";
            try
            {
                using var response = await Http.GetAsync(url, ct).ConfigureAwait(false);
                if ((int)response.StatusCode == 204)
                    return (null, null);

                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    return ParseUpdatePayload(json);
                }

                _log.Warn($"VS Code update API {response.StatusCode} for {install.DisplayName} ({url}).");
            }
            catch (Exception ex)
            {
                _log.Warn($"VS Code update API failed for {install.DisplayName}: {ex.Message}");
            }
        }

        // VSCodium / GitHub fallback
        if (install.IsVsCodium)
        {
            try
            {
                using var response = await Http.GetAsync(
                    "https://api.github.com/repos/VSCodium/vscodium/releases/latest", ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return (null, null);

                var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
                var version = (tag ?? string.Empty).TrimStart('v', 'V');
                string? assetUrl = null;
                if (doc.RootElement.TryGetProperty("assets", out var assets) &&
                    assets.ValueKind == JsonValueKind.Array)
                {
                    var arch = install.Platform.Contains("arm64", StringComparison.OrdinalIgnoreCase)
                        ? "arm64"
                        : "x64";
                    var user = install.Target.Equals("user", StringComparison.OrdinalIgnoreCase);
                    foreach (var asset in assets.EnumerateArray())
                    {
                        var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!name.Contains(arch, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (user && !name.Contains("User", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!user && name.Contains("User", StringComparison.OrdinalIgnoreCase))
                            continue;
                        assetUrl = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(assetUrl))
                            break;
                    }
                }

                return (string.IsNullOrWhiteSpace(version) ? null : version, assetUrl);
            }
            catch (Exception ex)
            {
                _log.Warn($"VSCodium GitHub check failed: {ex.Message}");
            }
        }

        return (null, null);
    }

    private static (string? Version, string? Url) ParseUpdatePayload(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var version = root.TryGetProperty("productVersion", out var pv) ? pv.GetString() : null;
            if (string.IsNullOrWhiteSpace(version))
                version = root.TryGetProperty("name", out var n) ? n.GetString() : null;
            var url = root.TryGetProperty("url", out var u) ? u.GetString() : null;
            return (version, url);
        }
        catch
        {
            return (null, null);
        }
    }

    private static async Task DownloadAsync(string url, string dest, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = File.Create(dest);
        await input.CopyToAsync(output, ct).ConfigureAwait(false);
    }

    private List<VsCodeInstall> DiscoverInstalls()
    {
        var found = new Dictionary<string, VsCodeInstall>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in CandidateDirectories())
            TryAddFromDirectory(found, dir);

        foreach (var exe in CandidateExesFromRegistry())
        {
            var dir = Path.GetDirectoryName(exe);
            if (!string.IsNullOrWhiteSpace(dir))
                TryAddFromDirectory(found, dir);
        }

        return found.Values.ToList();
    }

    private static IEnumerable<string> CandidateDirectories()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        string[] names =
        [
            "Microsoft VS Code",
            "Microsoft VS Code Insiders",
            "VSCodium",
            "VSCodium Insiders",
            "cursor",
            "Cursor"
        ];

        foreach (var root in new[] { Path.Combine(local, "Programs"), pf, pf86 })
        {
            if (string.IsNullOrWhiteSpace(root))
                continue;
            foreach (var name in names)
                yield return Path.Combine(root, name);
        }
    }

    private static IEnumerable<string> CandidateExesFromRegistry()
    {
        var hives = new[]
        {
            (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall")
        };

        foreach (var (hive, path) in hives)
        {
            RegistryKey? key = null;
            try { key = hive.OpenSubKey(path); }
            catch { continue; }

            if (key is null)
                continue;

            using (key)
            {
                foreach (var subName in key.GetSubKeyNames())
                {
                    RegistryKey? sub = null;
                    try { sub = key.OpenSubKey(subName); }
                    catch { continue; }
                    if (sub is null)
                        continue;
                    using (sub)
                    {
                        var display = sub.GetValue("DisplayName") as string ?? string.Empty;
                        if (!LooksLikeVsCodeFamily(display))
                            continue;

                        var location = sub.GetValue("InstallLocation") as string;
                        var icon = sub.GetValue("DisplayIcon") as string;
                        if (!string.IsNullOrWhiteSpace(location) && Directory.Exists(location))
                        {
                            foreach (var exe in new[] { "Code.exe", "Code - Insiders.exe", "VSCodium.exe", "Cursor.exe" })
                            {
                                var p = Path.Combine(location, exe);
                                if (File.Exists(p))
                                    yield return p;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(icon))
                        {
                            var exe = icon.Trim().Trim('"');
                            var comma = exe.LastIndexOf(',');
                            if (comma > 2 && exe.EndsWith(",0", StringComparison.Ordinal))
                                exe = exe[..comma];
                            if (File.Exists(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                                yield return exe;
                        }
                    }
                }
            }
        }
    }

    private static bool LooksLikeVsCodeFamily(string display)
    {
        if (string.IsNullOrWhiteSpace(display))
            return false;
        return display.Contains("Visual Studio Code", StringComparison.OrdinalIgnoreCase) ||
               display.Contains("VSCodium", StringComparison.OrdinalIgnoreCase) ||
               display.Equals("Cursor", StringComparison.OrdinalIgnoreCase) ||
               display.StartsWith("Cursor ", StringComparison.OrdinalIgnoreCase);
    }

    private void TryAddFromDirectory(Dictionary<string, VsCodeInstall> found, string dir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return;

            var productPath = Path.Combine(dir, "resources", "app", "product.json");
            if (!File.Exists(productPath))
                return;

            var json = File.ReadAllText(productPath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var nameLong = root.TryGetProperty("nameLong", out var nl) ? nl.GetString() : null;
            var quality = (root.TryGetProperty("quality", out var q) ? q.GetString() : null) ?? "stable";
            var commit = root.TryGetProperty("commit", out var c) ? c.GetString() : null;
            var version = root.TryGetProperty("version", out var v) ? v.GetString() : null;
            var target = (root.TryGetProperty("target", out var t) ? t.GetString() : null) ?? "system";
            var updateUrl = root.TryGetProperty("updateUrl", out var u) ? u.GetString() : null;
            var appName = root.TryGetProperty("applicationName", out var an) ? an.GetString() : null;

            if (string.IsNullOrWhiteSpace(version))
            {
                foreach (var exeName in new[] { "Code.exe", "Code - Insiders.exe", "VSCodium.exe", "Cursor.exe" })
                {
                    var exe = Path.Combine(dir, exeName);
                    if (!File.Exists(exe))
                        continue;
                    try
                    {
                        var info = FileVersionInfo.GetVersionInfo(exe);
                        version = info.ProductVersion ?? info.FileVersion;
                        if (!string.IsNullOrWhiteSpace(version))
                            break;
                    }
                    catch { /* ignore */ }
                }
            }

            version = string.IsNullOrWhiteSpace(version) ? "Unknown" : version.Trim();
            var display = string.IsNullOrWhiteSpace(nameLong) ? Path.GetFileName(dir) : nameLong!;
            var isCodium = display.Contains("VSCodium", StringComparison.OrdinalIgnoreCase) ||
                           (appName?.Contains("codium", StringComparison.OrdinalIgnoreCase) ?? false);
            var isCursor = display.Contains("Cursor", StringComparison.OrdinalIgnoreCase);

            var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            var isUser = target.Equals("user", StringComparison.OrdinalIgnoreCase) ||
                         dir.Contains(@"\AppData\Local\", StringComparison.OrdinalIgnoreCase);
            var platform = isUser ? $"win32-{arch}-user" : $"win32-{arch}";

            var qualityKey = quality.Trim().ToLowerInvariant();
            var flavor = isCursor ? "cursor" : isCodium ? "vscodium" : "vscode";
            var packageId = $"{flavor}:{qualityKey}:{(isUser ? "user" : "system")}";

            var publisher = isCursor ? "Anysphere" : isCodium ? "VSCodium" : "Microsoft Corporation";

            found[packageId] = new VsCodeInstall(
                packageId,
                display,
                version,
                qualityKey,
                commit ?? string.Empty,
                isUser ? "user" : "system",
                platform,
                updateUrl ?? string.Empty,
                dir,
                publisher,
                !isUser,
                isCodium);
        }
        catch (Exception ex)
        {
            _log.Warn($"VS Code product.json read failed ({dir}): {ex.Message}");
        }
    }

    private sealed record VsCodeInstall(
        string PackageId,
        string DisplayName,
        string Version,
        string Quality,
        string Commit,
        string Target,
        string Platform,
        string UpdateUrl,
        string InstallDir,
        string Publisher,
        bool IsSystem,
        bool IsVsCodium);
}

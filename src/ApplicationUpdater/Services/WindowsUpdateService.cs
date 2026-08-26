using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ApplicationUpdater.Models;

namespace ApplicationUpdater.Services;

/// <summary>
/// Windows Update Agent COM API — pending software/driver updates, install history,
/// CVE/severity enrichment, installed-KB inventory, and optional MSRC gap analysis.
/// </summary>
public sealed class WindowsUpdateService
{
    // WU category GUIDs (IUpdateService / category catalog)
    private const string CategorySecurityUpdates = "0FA1201D-4330-4FA8-8AE9-B877473B6441";
    private const string CategoryCriticalUpdates = "E0789628-CE08-4437-BE74-2495B842F43B";
    private const string CategoryDrivers = "EBFC1FC5-71A4-4F7B-9ACA-3B9A503104A0";

    /// <summary>Microsoft Update (OEM drivers, other Microsoft products). Default AU on many PCs.</summary>
    private const string MicrosoftUpdateServiceId = "7971f918-a847-4430-9279-4a52d1efe18d";

    /// <summary>Microsoft Store app updates served through WUA.</summary>
    private const string WindowsStoreServiceId = "855e8a7c-ecb4-4ca3-b045-1dfa50104289";

    // ServerSelection: 0 = ssDefault (Automatic Updates), 2 = ssWindowsUpdate, 3 = ssOthers (ServiceID)
    private const int ServerSelectionDefault = 0;
    private const int ServerSelectionWindowsUpdate = 2;
    private const int ServerSelectionOthers = 3;

    private readonly record struct SearchTarget(string Label, int ServerSelection, string? ServiceId);

    private static readonly Regex CveRegex = new(
        @"CVE-\d{4}-\d{4,}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KbRegex = new(
        @"KB\d{6,7}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ConfigService _config;
    private readonly LogService _log;
    private readonly MsrcCveService _msrc;

    public WindowsUpdateService(ConfigService config, LogService log, MsrcCveService msrc)
    {
        _config = config;
        _log = log;
        _msrc = msrc;
    }

    public async Task<IReadOnlyList<ProgramInfo>> SearchSoftwareUpdatesAsync(
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        // COM work off the UI thread; MSRC is async HTTP.
        var pending = await Task.Run(() => SearchPending(softwareOnly: true, progress, ct), ct)
            .ConfigureAwait(false);

        if (!_config.Config.WindowsUpdate.CveScanEnabled)
            return pending;

        return await RunCveSecurityScanAsync(pending.ToList(), progress, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ProgramInfo>> SearchDriverUpdatesAsync(
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
        => Task.Run(() => (IReadOnlyList<ProgramInfo>)SearchPending(softwareOnly: false, progress, ct), ct);

    /// <summary>
    /// Pending Microsoft Store app updates from the WUA Store service (if registered).
    /// </summary>
    public Task<IReadOnlyList<ProgramInfo>> SearchStoreAppUpdatesAsync(
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
        => Task.Run(() => (IReadOnlyList<ProgramInfo>)SearchStoreAppUpdates(progress, ct), ct);

    public Task<IReadOnlyList<ProgramInfo>> GetInstallHistoryAsync(
        bool driversOnly,
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
        => Task.Run(() => (IReadOnlyList<ProgramInfo>)QueryHistory(driversOnly, progress, ct), ct);

    public Task<UpdateResult> InstallAsync(
        ProgramInfo program,
        IProgress<UpdateProgress>? progress,
        int completed,
        int total,
        CancellationToken ct)
        => Task.Run(() => InstallInternal(program, progress, completed, total, ct), ct);

    /// <summary>
    /// Full CVE/KB security pass:
    /// 1) Inventory installed KBs
    /// 2) Enrich real Windows Update packages with MSRC CVE/severity
    /// 3) For MSRC “missing” KBs, only add rows that resolve to a live WU package
    ///    (installable). Pure MSRC catalog hits that WU does not offer are skipped
    ///    (or listed informationally if ShowUninstallableMsrcGaps is on).
    /// </summary>
    private async Task<IReadOnlyList<ProgramInfo>> RunCveSecurityScanAsync(
        List<ProgramInfo> pending,
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        var settings = _config.Config.WindowsUpdate;

        progress?.Report(new ScanProgress { Message = "Inventorying installed security KBs…", Percent = 55 });
        var installedKbs = await Task.Run(() => GetInstalledKbSet(ct), ct).ConfigureAwait(false);
        _log.Info($"Installed KB inventory: {installedKbs.Count} hotfix(es).");

        // Drop / demote pending rows whose KBs are already installed (inventory race)
        foreach (var p in pending.ToList())
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(p.KbId))
                continue;
            var nums = ExtractKbNumbers(p.KbId);
            if (nums.Count == 0)
                continue;
            if (nums.All(n => installedKbs.Contains(n) || installedKbs.Contains("KB" + n)))
            {
                // Already installed — do not offer as an update
                pending.Remove(p);
                _log.Info($"Skipping {p.Name}: KB(s) already installed ({p.KbId}).");
            }
        }

        if (settings.QueryMsrcOnline)
        {
            progress?.Report(new ScanProgress { Message = "Cross-referencing MSRC CVE database…", Percent = 65 });
            await _msrc.EnrichPendingWithMsrcAsync(pending, progress, ct).ConfigureAwait(false);

            var missing = await _msrc.FindMissingSecurityKbsAsync(installedKbs, pending, progress, ct)
                .ConfigureAwait(false);

            progress?.Report(new ScanProgress
            {
                Message = $"Matching {missing.Count} MSRC KB(s) to Windows Update…",
                Percent = 80
            });

            // Live WU catalog once — used to resolve MSRC KBs to installable UpdateIDs
            var wuCatalog = await Task.Run(() => SearchAllPendingSoftware(ct), ct).ConfigureAwait(false);
            var resolvedCount = 0;
            var skippedNotOffered = 0;

            foreach (var m in missing)
            {
                ct.ThrowIfCancellationRequested();
                var norm = MsrcCveService.NormalizeKb(m.KbId ?? "");
                if (string.IsNullOrWhiteSpace(norm))
                    continue;

                // Already covered by a pending WU row
                if (pending.Any(p => ExtractKbNumbers(p.KbId).Contains(norm)))
                {
                    // Merge CVE metadata onto the existing row if empty
                    var row = pending.First(p => ExtractKbNumbers(p.KbId).Contains(norm));
                    MergeMsrcMetadata(row, m);
                    continue;
                }

                // Resolve to a live Windows Update package (by KB article id)
                var match = FindInCatalogByKb(wuCatalog, norm);
                if (match is not null)
                {
                    MergeMsrcMetadata(match, m);
                    // Prefer WU identity/title; keep MSRC severity/CVEs
                    if (string.IsNullOrWhiteSpace(match.Severity) && !string.IsNullOrWhiteSpace(m.Severity))
                    {
                        match.Severity = m.Severity;
                        match.SeverityRank = m.SeverityRank;
                    }

                    if (!pending.Any(p =>
                            string.Equals(p.PackageId, match.PackageId, StringComparison.OrdinalIgnoreCase)))
                    {
                        pending.Add(match);
                        resolvedCount++;
                    }

                    continue;
                }

                skippedNotOffered++;
                if (settings.ShowUninstallableMsrcGaps)
                {
                    // Informational only — cannot be installed via WU Agent
                    m.UpdateAvailable = false;
                    m.Version = "Not offered by WU";
                    m.AvailableVersion = m.KbId ?? "—";
                    m.Notes = "MSRC lists this KB for your OS, but Windows Update is not offering it " +
                              "(already superseded by a cumulative update, not applicable to this build, " +
                              "or not published for this SKU). Not installable from this app.";
                    m.Origin = "MSRC (info)";
                    pending.Add(m);
                }
            }

            _log.Info(
                $"MSRC→WU resolve: {resolvedCount} installable, " +
                $"{skippedNotOffered} not offered by WU" +
                (settings.ShowUninstallableMsrcGaps ? " (shown as info)" : " (hidden)."));
        }

        // Never offer pure msrc: rows as installable (install would fail)
        foreach (var p in pending)
        {
            if (p.PackageId.StartsWith("msrc:", StringComparison.OrdinalIgnoreCase) &&
                p.UpdateAvailable)
            {
                p.UpdateAvailable = false;
                if (string.IsNullOrWhiteSpace(p.Notes) ||
                    !p.Notes.Contains("Not installable", StringComparison.OrdinalIgnoreCase))
                {
                    p.Notes = (p.Notes ?? "") +
                              " · Not offered by Windows Update on this PC (informational).";
                }
            }
        }

        if (settings.SecurityUpdatesOnly)
        {
            pending = pending
                .Where(p => p.IsSecurityUpdate ||
                            (!string.IsNullOrWhiteSpace(p.Severity) &&
                             p.Severity is "Critical" or "Important") ||
                            string.Equals(p.Origin, "MSRC (info)", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (settings.PrioritizeSecurity)
        {
            pending = pending
                .OrderBy(p => p.UpdateAvailable ? 0 : 1)
                .ThenBy(p => p.SeverityRank)
                .ThenByDescending(p => p.IsSecurityUpdate)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var installable = pending.Count(p => p.UpdateAvailable);
        var critical = pending.Count(p =>
            p.UpdateAvailable &&
            string.Equals(p.Severity, "Critical", StringComparison.OrdinalIgnoreCase));
        var important = pending.Count(p =>
            p.UpdateAvailable &&
            string.Equals(p.Severity, "Important", StringComparison.OrdinalIgnoreCase));
        var withCve = pending.Count(p => !string.IsNullOrWhiteSpace(p.CveIds));

        progress?.Report(new ScanProgress
        {
            Message = installable == 0
                ? "No installable Windows / CVE security updates"
                : $"Found {installable} installable update(s) · {critical} Critical · {important} Important · {withCve} with CVE",
            Percent = 100
        });
        _log.Info(
            $"Windows Update / CVE scan: {pending.Count} row(s), {installable} installable " +
            $"({critical} Critical, {important} Important, {withCve} CVE-linked).");

        return pending;
    }

    /// <summary>Full software pending catalog for KB resolution (not filtered to security-only).</summary>
    private List<ProgramInfo> SearchAllPendingSoftware(CancellationToken ct)
    {
        try
        {
            dynamic session = CreateSession();
            dynamic searcher = session.CreateUpdateSearcher();
            ConfigureSearcher(searcher, ServerSelectionDefault, null);
            var criteria = "IsInstalled=0 and IsHidden=0 and Type='Software'";
            if (!_config.Config.WindowsUpdate.IncludeOptional)
                criteria += " and BrowseOnly=0";
            dynamic result = searcher.Search(criteria);
            object updatesObj = result.Updates;
            return MapUpdates(updatesObj, true, false, null, ct);
        }
        catch (Exception ex)
        {
            _log.Warn($"WU full software catalog for MSRC resolve failed: {ex.Message}");
            return [];
        }
    }

    private static ProgramInfo? FindInCatalogByKb(IReadOnlyList<ProgramInfo> catalog, string kbNorm)
    {
        if (string.IsNullOrWhiteSpace(kbNorm) || catalog.Count == 0)
            return null;

        foreach (var p in catalog)
        {
            if (ExtractKbNumbers(p.KbId).Contains(kbNorm))
                return p.Clone();
            if (!string.IsNullOrWhiteSpace(p.Name) &&
                p.Name.Contains("KB" + kbNorm, StringComparison.OrdinalIgnoreCase))
                return p.Clone();
            if (!string.IsNullOrWhiteSpace(p.Notes) &&
                p.Notes.Contains("KB" + kbNorm, StringComparison.OrdinalIgnoreCase))
                return p.Clone();
        }

        return null;
    }

    private static void MergeMsrcMetadata(ProgramInfo target, ProgramInfo msrc)
    {
        if (string.IsNullOrWhiteSpace(target.CveIds) && !string.IsNullOrWhiteSpace(msrc.CveIds))
            target.CveIds = msrc.CveIds;
        else if (!string.IsNullOrWhiteSpace(msrc.CveIds) && !string.IsNullOrWhiteSpace(target.CveIds))
        {
            var set = new HashSet<string>(
                target.CveIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
            foreach (var c in msrc.CveIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                set.Add(c);
            target.CveIds = string.Join(", ", set.OrderByDescending(c => c, StringComparer.OrdinalIgnoreCase).Take(8));
        }

        if (string.IsNullOrWhiteSpace(target.Severity) && !string.IsNullOrWhiteSpace(msrc.Severity))
        {
            target.Severity = msrc.Severity;
            target.SeverityRank = msrc.SeverityRank;
        }
        else if (!string.IsNullOrWhiteSpace(msrc.Severity) &&
                 MsrcCveService.SeverityRank(msrc.Severity) < target.SeverityRank)
        {
            target.Severity = msrc.Severity;
            target.SeverityRank = msrc.SeverityRank;
        }

        target.IsSecurityUpdate = true;
        if (string.IsNullOrWhiteSpace(target.Classification))
            target.Classification = "Security Updates";
        if (string.IsNullOrWhiteSpace(target.KbId) && !string.IsNullOrWhiteSpace(msrc.KbId))
            target.KbId = msrc.KbId;
    }

    private List<ProgramInfo> SearchPending(
        bool softwareOnly,
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        if (!_config.Config.WindowsUpdate.Enabled)
        {
            _log.Info("Windows Update source is disabled in Options.");
            return [];
        }

        var label = softwareOnly ? "Windows updates" : "driver updates";
        progress?.Report(new ScanProgress { Message = $"Searching {label}…", Percent = 5 });

        try
        {
            dynamic session = CreateSession();

            // Prefer security / critical categories first for software, then full software set.
            // Driver updates from OEMs live on Microsoft Update and are almost always BrowseOnly
            // (Settings → Optional updates). Never apply BrowseOnly=0 to driver searches.
            var criteriaList = softwareOnly
                ? BuildSoftwareCriteria()
                : new List<string>
                {
                    "IsInstalled=0 and IsHidden=0 and Type='Driver'",
                    $"IsInstalled=0 and IsHidden=0 and CategoryIDs contains '{CategoryDrivers}'"
                };

            if (softwareOnly && !_config.Config.WindowsUpdate.IncludeOptional)
            {
                criteriaList = criteriaList
                    .Select(c => c.Contains("BrowseOnly=", StringComparison.Ordinal)
                        ? c
                        : c + " and BrowseOnly=0")
                    .ToList();
            }

            var targets = softwareOnly
                ? new List<SearchTarget>
                {
                    new("Automatic Updates", ServerSelectionDefault, null),
                    new("Microsoft Update", ServerSelectionOthers, MicrosoftUpdateServiceId)
                }
                : new List<SearchTarget>
                {
                    new("Microsoft Update", ServerSelectionOthers, MicrosoftUpdateServiceId),
                    new("Automatic Updates", ServerSelectionDefault, null),
                    new("Windows Update", ServerSelectionWindowsUpdate, null)
                };

            if (!softwareOnly)
                EnsureUpdateService(MicrosoftUpdateServiceId, "Microsoft Update");

            List<ProgramInfo> list = [];
            Exception? lastError = null;
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                dynamic searcher;
                try
                {
                    searcher = session.CreateUpdateSearcher();
                    ConfigureSearcher(searcher, target.ServerSelection, target.ServiceId);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    _log.Warn($"WU searcher [{target.Label}] could not be created: {ex.Message}");
                    continue;
                }

                foreach (var criteria in criteriaList)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        _log.Info($"WU search [{target.Label}]: {criteria}");
                        progress?.Report(new ScanProgress
                        {
                            Message = $"Querying {target.Label} ({label})…",
                            Percent = 15
                        });
                        dynamic result = searcher.Search(criteria);
                        // Pass Updates as object so MapUpdates is bound statically (not dynamic).
                        object updatesObj = result.Updates;
                        List<ProgramInfo> mapped = MapUpdates(updatesObj, softwareOnly, !softwareOnly, progress, ct);

                        // For broad search without Type=, filter by type
                        if (!criteria.Contains("Type=", StringComparison.Ordinal) &&
                            !criteria.Contains("CategoryIDs", StringComparison.Ordinal))
                        {
                            mapped = mapped.Where(p => softwareOnly
                                ? p.Source == PackageSource.WindowsUpdate
                                : p.Source == PackageSource.Driver).ToList();
                        }

                        var added = 0;
                        foreach (var item in mapped)
                        {
                            if (seenIds.Add(item.PackageId))
                            {
                                list.Add(item);
                                added++;
                            }
                        }

                        _log.Info(
                            $"WU search [{target.Label}] returned {mapped.Count} row(s), {added} new " +
                            $"(running total {list.Count}).");

                        // If we already have security hits, still continue to collect remaining software
                        if (list.Count > 0 && criteria.Contains("CategoryIDs", StringComparison.Ordinal))
                            continue;

                        if (list.Count > 0 && criteria.Contains("Type='Software'", StringComparison.Ordinal))
                            break;

                        if (list.Count > 0 && !softwareOnly &&
                            criteria.Contains("Type='Driver'", StringComparison.Ordinal))
                            break;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                        _log.Warn($"WU search [{target.Label}] failed for '{criteria}': {ex.Message}");
                    }
                }

                // Drivers: keep going across services so optional OEM updates are not missed.
                // Software: default AU is enough once we have hits.
                if (softwareOnly && list.Count > 0)
                    break;
            }

            if (list.Count == 0 && lastError is not null)
                _log.Warn($"Windows Update returned no results. Last error: {lastError.Message}");
            else if (list.Count == 0)
                _log.Info($"WU {label}: catalog is empty on Automatic Updates / Microsoft Update / Windows Update.");

            if (_config.Config.WindowsUpdate.PrioritizeSecurity && softwareOnly)
            {
                list = list
                    .OrderBy(p => p.SeverityRank)
                    .ThenByDescending(p => p.IsSecurityUpdate)
                    .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            progress?.Report(new ScanProgress
            {
                Message = list.Count == 0
                    ? $"No {label} available"
                    : $"Found {list.Count} {label}",
                Percent = softwareOnly && _config.Config.WindowsUpdate.CveScanEnabled ? 50 : 100
            });
            _log.Info($"{label}: {list.Count} pending update(s).");
            return list;
        }
        catch (COMException ex)
        {
            _log.Warn($"Windows Update API: {ex.Message} (0x{ex.ErrorCode:X8}). Try running as administrator.");
            progress?.Report(new ScanProgress { Message = "Windows Update search failed", Percent = 100 });
            return [];
        }
        catch (Exception ex)
        {
            _log.Warn($"Windows Update search failed: {ex.Message}");
            progress?.Report(new ScanProgress { Message = "Windows Update search failed", Percent = 100 });
            return [];
        }
    }

    private List<string> BuildSoftwareCriteria()
    {
        // Security Updates category, Critical Updates, then all software.
        return
        [
            $"IsInstalled=0 and IsHidden=0 and CategoryIDs contains '{CategorySecurityUpdates}'",
            $"IsInstalled=0 and IsHidden=0 and CategoryIDs contains '{CategoryCriticalUpdates}'",
            "IsInstalled=0 and IsHidden=0 and Type='Software'",
            "IsInstalled=0 and IsHidden=0"
        ];
    }

    private IReadOnlyList<ProgramInfo> QueryHistory(
        bool driversOnly,
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        progress?.Report(new ScanProgress { Message = "Loading update history…", Percent = 10 });

        try
        {
            dynamic session = CreateSession();
            dynamic searcher = session.CreateUpdateSearcher();
            ConfigureSearcher(searcher, ServerSelectionDefault, null);

            int total;
            try
            {
                total = (int)searcher.GetTotalHistoryCount();
            }
            catch
            {
                total = 0;
            }

            if (total <= 0)
            {
                _log.Info("Windows Update history is empty.");
                progress?.Report(new ScanProgress { Message = "No update history found", Percent = 100 });
                return [];
            }

            var take = Math.Min(total, 300);
            var start = Math.Max(0, total - take);
            dynamic history = searcher.QueryHistory(start, take);
            var count = (int)history.Count;
            var list = new List<ProgramInfo>();

            for (var i = count - 1; i >= 0; i--)
            {
                ct.ThrowIfCancellationRequested();
                dynamic h = history.Item(i);

                int operation = 0;
                try { operation = (int)h.Operation; } catch { /* ignore */ }
                if (operation != 1)
                    continue;

                int resultCode = 0;
                try { resultCode = (int)h.ResultCode; } catch { /* ignore */ }
                if (resultCode is not (2 or 3))
                    continue;

                string title = Safe(() => (string)h.Title) ?? "Windows Update";
                bool looksDriver = title.Contains("driver", StringComparison.OrdinalIgnoreCase) ||
                                   title.Contains("Device ", StringComparison.OrdinalIgnoreCase);
                try
                {
                    if (h.Categories != null)
                    {
                        for (var c = 0; c < (int)h.Categories.Count; c++)
                        {
                            string cat = Safe(() => (string)h.Categories.Item(c).Name) ?? "";
                            if (cat.Contains("Driver", StringComparison.OrdinalIgnoreCase))
                            {
                                looksDriver = true;
                                break;
                            }
                        }
                    }
                }
                catch { /* ignore */ }

                if (driversOnly != looksDriver)
                    continue;

                string kb = "";
                try
                {
                    var m = KbRegex.Match(title);
                    if (m.Success)
                        kb = m.Value.ToUpperInvariant();
                }
                catch { /* ignore */ }

                var cves = ExtractCves(title);
                DateTime? when = null;
                try { when = (DateTime)h.Date; } catch { /* ignore */ }

                string id = "";
                try { id = (string)h.UpdateIdentity.UpdateID; } catch { /* ignore */ }

                var isSecurity = title.Contains("Security", StringComparison.OrdinalIgnoreCase) ||
                                 cves.Count > 0;

                list.Add(new ProgramInfo
                {
                    Name = title,
                    Version = when?.ToString("yyyy-MM-dd") ?? "—",
                    AvailableVersion = string.IsNullOrWhiteSpace(kb) ? "Installed" : kb,
                    UpdateAvailable = false,
                    Publisher = "Microsoft",
                    PackageId = string.IsNullOrWhiteSpace(id) ? title : id,
                    KbId = kb,
                    CveIds = cves.Count > 0 ? string.Join(", ", cves) : null,
                    IsSecurityUpdate = isSecurity,
                    Source = driversOnly ? PackageSource.Driver : PackageSource.WindowsUpdate,
                    Category = driversOnly ? UpdateCategory.Drivers : UpdateCategory.WindowsUpdates,
                    LastUpdated = when,
                    Notes = isSecurity ? "Installed (history · security)" : "Installed (history)"
                });

                if (list.Count >= 150)
                    break;
            }

            progress?.Report(new ScanProgress
            {
                Message = $"Loaded {list.Count} installed update(s) from history",
                Percent = 100
            });
            _log.Info($"Update history ({(driversOnly ? "drivers" : "software")}): {list.Count} entr(y/ies).");
            return list;
        }
        catch (COMException ex)
        {
            _log.Warn($"Windows Update history: {ex.Message} (0x{ex.ErrorCode:X8})");
            return [];
        }
        catch (Exception ex)
        {
            _log.Warn($"Windows Update history failed: {ex.Message}");
            return [];
        }
    }

    private List<ProgramInfo> MapUpdates(
        object updatesObj,
        bool preferSoftware,
        bool driversOnly,
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        dynamic updates = updatesObj;
        var list = new List<ProgramInfo>();
        var count = (int)updates.Count;

        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            object updateItem = updates.Item(i);
            dynamic u = updateItem;

            bool isDriver = IsDriverUpdate(updateItem);
            if (driversOnly && !isDriver)
                continue;
            if (!driversOnly && preferSoftware && isDriver)
                continue;

            string title = Safe(() => (string)u.Title) ?? "Windows Update";
            string description = Safe(() => (string)u.Description) ?? "";

            var kbs = ExtractKbIdsFromUpdate(updateItem, title, description);
            var kbPrimary = kbs.Count > 0 ? kbs[0] : "";
            var kbField = kbs.Count > 0 ? string.Join(", ", kbs) : "";

            string identity = Safe(() => (string)u.Identity.UpdateID) ?? title;
            DateTime? last = null;
            try { last = (DateTime)u.LastDeploymentChangeTime; } catch { /* ignore */ }

            string severity = "";
            try { severity = ((object)u.MsrcSeverity)?.ToString() ?? ""; } catch { /* ignore */ }

            var classified = ClassifyUpdate(updateItem, title, description, severity);
            bool isSecurity = classified.IsSecurity;
            string classification = classified.Classification;
            var cves = ExtractCves(title + "\n" + description);

            // Security bulletins sometimes embed CVE-like info in more fields
            try
            {
                dynamic du = updateItem;
                if (du.SecurityBulletinIDs != null)
                {
                    for (var b = 0; b < (int)du.SecurityBulletinIDs.Count; b++)
                    {
                        string? bulletin = null;
                        try { bulletin = (string)du.SecurityBulletinIDs.Item(b); } catch { /* ignore */ }
                        if (!string.IsNullOrWhiteSpace(bulletin))
                            cves.AddRange(ExtractCves(bulletin));
                    }
                }
            }
            catch { /* ignore */ }

            cves = cves
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (string.IsNullOrWhiteSpace(severity) && isSecurity)
                severity = "Important";

            var rank = MsrcCveService.SeverityRank(severity);
            if (!isSecurity && rank >= 40)
                rank = 50;

            var available = !string.IsNullOrWhiteSpace(kbPrimary)
                ? kbPrimary
                : (!string.IsNullOrWhiteSpace(severity) ? severity : "Pending");
            if (!string.IsNullOrWhiteSpace(severity) && !string.IsNullOrWhiteSpace(kbPrimary))
                available = $"{kbPrimary} · {severity}";

            var notesParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(classification))
                notesParts.Add(classification);
            if (cves.Count > 0)
                notesParts.Add(string.Join(", ", cves.Take(6)) + (cves.Count > 6 ? $" (+{cves.Count - 6})" : ""));
            if (!string.IsNullOrWhiteSpace(description))
            {
                var shortDesc = description.Length > 240 ? description[..240] + "…" : description;
                notesParts.Add(shortDesc);
            }

            list.Add(new ProgramInfo
            {
                Name = title,
                Version = isSecurity ? (severity is { Length: > 0 } ? severity : "Security") : "—",
                AvailableVersion = available,
                UpdateAvailable = true,
                Publisher = "Microsoft",
                PackageId = identity,
                KbId = kbField,
                Source = isDriver ? PackageSource.Driver : PackageSource.WindowsUpdate,
                Category = isDriver ? UpdateCategory.Drivers : UpdateCategory.WindowsUpdates,
                LastUpdated = last,
                Notes = string.Join(" · ", notesParts),
                Severity = string.IsNullOrWhiteSpace(severity) ? null : severity,
                SeverityRank = rank,
                CveIds = cves.Count > 0 ? string.Join(", ", cves) : null,
                IsSecurityUpdate = isSecurity,
                Classification = classification,
                Origin = isSecurity ? "Security Update" : (isDriver ? "Driver" : "Windows Update")
            });

            var pct = count == 0 ? 45 : (int)((i + 1) * 40.0 / count) + 10;
            progress?.Report(new ScanProgress
            {
                Message = title,
                Percent = Math.Clamp(pct, 10, 50)
            });
        }

        return list;
    }

    private readonly record struct UpdateClassification(bool IsSecurity, string Classification);

    private static UpdateClassification ClassifyUpdate(
        object updateObj,
        string title,
        string description,
        string severity)
    {
        dynamic u = updateObj;
        var names = new List<string>();
        try
        {
            if (u.Categories != null)
            {
                for (var c = 0; c < (int)u.Categories.Count; c++)
                {
                    string name = "";
                    string id = "";
                    try { name = (string)u.Categories.Item(c).Name ?? ""; } catch { /* ignore */ }
                    try { id = (string)u.Categories.Item(c).CategoryID ?? ""; } catch { /* ignore */ }
                    if (!string.IsNullOrWhiteSpace(name))
                        names.Add(name);

                    if (id.Equals(CategorySecurityUpdates, StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Security Update", StringComparison.OrdinalIgnoreCase))
                        return new UpdateClassification(true, "Security Updates");

                    if (id.Equals(CategoryCriticalUpdates, StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Critical Updates", StringComparison.OrdinalIgnoreCase))
                        return new UpdateClassification(true, "Critical Updates");
                }
            }
        }
        catch { /* ignore */ }

        if (!string.IsNullOrWhiteSpace(severity))
            return new UpdateClassification(true, names.FirstOrDefault() ?? "Security Updates");

        var blob = title + "\n" + description;
        if (blob.Contains("Security Update", StringComparison.OrdinalIgnoreCase) ||
            blob.Contains("Security Only", StringComparison.OrdinalIgnoreCase) ||
            CveRegex.IsMatch(blob))
            return new UpdateClassification(
                true,
                names.FirstOrDefault(n => n.Contains("Security", StringComparison.OrdinalIgnoreCase))
                ?? "Security Updates");

        if (title.Contains("Cumulative Update", StringComparison.OrdinalIgnoreCase))
            return new UpdateClassification(true, "Cumulative Update"); // monthly LCU includes security

        return new UpdateClassification(false, names.FirstOrDefault() ?? "");
    }

    private static List<string> ExtractKbIdsFromUpdate(object updateObj, string title, string description)
    {
        dynamic u = updateObj;
        var kbs = new List<string>();
        try
        {
            if (u.KBArticleIDs != null)
            {
                for (var k = 0; k < (int)u.KBArticleIDs.Count; k++)
                {
                    string raw = "";
                    try
                    {
                        object? item = u.KBArticleIDs.Item(k);
                        raw = item?.ToString() ?? "";
                    }
                    catch { /* ignore */ }

                    if (string.IsNullOrWhiteSpace(raw))
                        continue;
                    var kb = raw.StartsWith("KB", StringComparison.OrdinalIgnoreCase)
                        ? raw.ToUpperInvariant()
                        : "KB" + raw.Trim();
                    if (!kbs.Contains(kb, StringComparer.OrdinalIgnoreCase))
                        kbs.Add(kb);
                }
            }
        }
        catch { /* ignore */ }

        foreach (Match m in KbRegex.Matches(title + " " + description))
        {
            var kb = m.Value.ToUpperInvariant();
            if (!kbs.Contains(kb, StringComparer.OrdinalIgnoreCase))
                kbs.Add(kb);
        }

        return kbs;
    }

    private static List<string> ExtractCves(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        return CveRegex.Matches(text)
            .Select(m => m.Value.ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static HashSet<string> ExtractKbNumbers(string? kbField)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(kbField))
            return set;
        foreach (Match m in Regex.Matches(kbField, @"\d{6,7}"))
            set.Add(m.Value);
        return set;
    }

    /// <summary>
    /// Collects installed KBs from WMI QuickFixEngineering and Windows Update history.
    /// Keys are stored both as bare numbers and KB-prefixed forms.
    /// </summary>
    private HashSet<string> GetInstalledKbSet(CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT HotFixID FROM Win32_QuickFixEngineering");
            foreach (var obj in searcher.Get())
            {
                ct.ThrowIfCancellationRequested();
                var id = obj["HotFixID"]?.ToString();
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                set.Add(id);
                var n = MsrcCveService.NormalizeKb(id);
                if (!string.IsNullOrWhiteSpace(n))
                {
                    set.Add(n);
                    set.Add("KB" + n);
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"WMI QuickFixEngineering scan failed: {ex.Message}");
        }

        try
        {
            dynamic session = CreateSession();
            dynamic searcher = session.CreateUpdateSearcher();
            int total = 0;
            try { total = (int)searcher.GetTotalHistoryCount(); } catch { /* ignore */ }
            if (total > 0)
            {
                var take = Math.Min(total, 500);
                var start = Math.Max(0, total - take);
                dynamic history = searcher.QueryHistory(start, take);
                var count = (int)history.Count;
                for (var i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    dynamic h = history.Item(i);
                    int resultCode = 0;
                    try { resultCode = (int)h.ResultCode; } catch { /* ignore */ }
                    if (resultCode is not (2 or 3))
                        continue;

                    string title = Safe(() => (string)h.Title) ?? "";
                    foreach (Match m in KbRegex.Matches(title))
                    {
                        var kb = m.Value.ToUpperInvariant();
                        set.Add(kb);
                        set.Add(MsrcCveService.NormalizeKb(kb));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"WU history KB inventory failed: {ex.Message}");
        }

        return set;
    }

    private static bool IsDriverUpdate(object updateObj)
    {
        dynamic u = updateObj;
        try
        {
            var t = u.Type;
            if (t is int ti)
                return ti == 2;
            if (t is not null)
            {
                var s = t.ToString() ?? "";
                if (s.Contains("Driver", StringComparison.OrdinalIgnoreCase) || s == "2")
                    return true;
                if (s.Contains("Software", StringComparison.OrdinalIgnoreCase) || s == "1")
                    return false;
            }
        }
        catch { /* ignore */ }

        try
        {
            if (u.Categories != null)
            {
                for (var c = 0; c < (int)u.Categories.Count; c++)
                {
                    string name = Safe(() => (string)u.Categories.Item(c).Name) ?? "";
                    string id = Safe(() => (string)u.Categories.Item(c).CategoryID) ?? "";
                    if (name.Contains("Driver", StringComparison.OrdinalIgnoreCase) ||
                        id.Equals(CategoryDrivers, StringComparison.OrdinalIgnoreCase) ||
                        id.Equals("5C9376AB-8CE6-464A-B136-22113DD69801", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        catch { /* ignore */ }

        try
        {
            string title = (string)u.Title;
            if (title.Contains("driver", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch { /* ignore */ }

        return false;
    }

    private UpdateResult InstallInternal(
        ProgramInfo program,
        IProgress<UpdateProgress>? progress,
        int completed,
        int total,
        CancellationToken ct)
    {
        var start = DateTime.Now;
        var result = new UpdateResult { Program = program, StartTime = start };

        // MSRC gap rows are not always in the current WU catalog — try to match by KB.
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
                Message = "Preparing Windows Update…"
            });

            dynamic session = CreateSession();
            dynamic found = null!;
            var matched = false;
            var targetKbs = ExtractKbNumbers(program.KbId);

            var installTargets = new List<SearchTarget>
            {
                new("Automatic Updates", ServerSelectionDefault, null),
                new("Microsoft Update", ServerSelectionOthers, MicrosoftUpdateServiceId),
                new("Windows Update", ServerSelectionWindowsUpdate, null)
            };

            foreach (var target in installTargets)
            {
                if (matched)
                    break;
                try
                {
                    dynamic searcher = session.CreateUpdateSearcher();
                    ConfigureSearcher(searcher, target.ServerSelection, target.ServiceId);
                    dynamic searchResult = searcher.Search("IsInstalled=0 and IsHidden=0");

                    for (var i = 0; i < (int)searchResult.Updates.Count; i++)
                    {
                        dynamic u = searchResult.Updates.Item(i);
                        string id = Safe(() => (string)u.Identity.UpdateID) ?? "";
                        string title = Safe(() => (string)u.Title) ?? "";

                        if (string.Equals(id, program.PackageId, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(title, program.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            found = u;
                            matched = true;
                            break;
                        }

                        if (targetKbs.Count > 0)
                        {
                            string desc = "";
                            try { desc = (string)u.Description ?? ""; } catch { /* ignore */ }
                            object updateObj = u;
                            var updateKbs = ExtractKbIdsFromUpdate(updateObj, title, desc);
                            var updateNums = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var kb in updateKbs)
                            {
                                foreach (var n in ExtractKbNumbers(kb))
                                    updateNums.Add(n);
                            }

                            if (targetKbs.Any(n => updateNums.Contains(n)))
                            {
                                found = u;
                                matched = true;
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log.Warn($"WU install search [{target.Label}] failed: {ex.Message}");
                }
            }

            if (!matched)
            {
                if (program.PackageId.StartsWith("msrc:", StringComparison.OrdinalIgnoreCase))
                {
                    // Defensive: msrc: rows should not be UpdateAvailable after scan; refuse cleanly.
                    program.UpdateAvailable = false;
                    throw new InvalidOperationException(
                        $"{program.KbId ?? "This KB"} is listed by MSRC but is not offered by Windows Update " +
                        "on this PC (superseded by a cumulative update, wrong build, or not applicable). " +
                        "Install the pending Cumulative / Security Quality update from the list instead, " +
                        "or open the Microsoft support link for the KB.");
                }

                throw new InvalidOperationException(
                    "Update is no longer available from Windows Update (may have been installed or superseded).");
            }

            // Firmware / driver packages often block forever if the EULA was never accepted.
            TryAcceptEula(found);

            var isDriverOrFirmware = program.Source == PackageSource.Driver ||
                                     program.Category == UpdateCategory.Drivers ||
                                     LooksLikeFirmwareOrDriver(program.Name);

            dynamic toDownload = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl")!)!;
            toDownload.Add(found);

            progress?.Report(new UpdateProgress
            {
                ProgramName = program.Name,
                ProgramKey = program.DisplayKey,
                Completed = completed,
                Total = total,
                ItemPercent = 35,
                Message = "Downloading…"
            });

            dynamic downloader = session.CreateUpdateDownloader();
            downloader.Updates = toDownload;
            // Do not force quiet download for drivers/firmware — OEM packages may need interaction.
            try { downloader.IsForced = false; } catch { /* ignore */ }
            dynamic downloadResult = downloader.Download();
            var downloadCode = (int)downloadResult.ResultCode;
            // 2 = Succeeded, 3 = SucceededWithErrors
            if (downloadCode is not (2 or 3))
                throw new InvalidOperationException($"Download failed (code {downloadCode}).");

            progress?.Report(new UpdateProgress
            {
                ProgramName = program.Name,
                ProgramKey = program.DisplayKey,
                Completed = completed,
                Total = total,
                ItemPercent = 70,
                Message = isDriverOrFirmware
                    ? "Installing (firmware/drivers can take several minutes)…"
                    : "Installing…"
            });

            dynamic toInstall = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl")!)!;
            if (!(bool)found.IsDownloaded)
                throw new InvalidOperationException("Update was not downloaded.");
            toInstall.Add(found);

            dynamic installer = session.CreateUpdateInstaller();
            installer.Updates = toInstall;

            // ForceQuiet=true often hangs or fails OEM firmware that expects a UI or reboot prompt.
            // Prefer non-forced install for drivers/firmware; respect Silent only for software.
            var forceQuiet = _config.Config.UpdateBehavior.Silent && !isDriverOrFirmware;
            try { installer.ForceQuiet = forceQuiet; } catch { /* ignore */ }
            try { installer.AllowSourcePrompts = !forceQuiet; } catch { /* ignore */ }

            _log.Info(
                $"WU install starting: {program.Name} " +
                $"(driver/firmware={isDriverOrFirmware}, ForceQuiet={forceQuiet})");

            dynamic installResult = installer.Install();
            var code = (int)installResult.ResultCode;
            // 2 = Succeeded, 3 = SucceededWithErrors, 5 = Abort / cancelled sometimes seen on reboot-needed
            result.Success = code is 2 or 3;
            result.ErrorMessage = result.Success ? string.Empty : $"Install result code {code}";

            var rebootRequired = false;
            try { rebootRequired = (bool)installResult.RebootRequired; } catch { /* ignore */ }

            if (result.Success)
            {
                program.UpdateAvailable = false;
                program.LastUpdated = DateTime.Now;
                program.Version = program.AvailableVersion;
                if (rebootRequired)
                {
                    program.Notes = string.IsNullOrWhiteSpace(program.Notes)
                        ? "Installed — reboot required to finish"
                        : program.Notes + " · Reboot required";
                    result.Output = "RebootRequired";
                    _log.Warn($"{program.Name}: installed successfully but a reboot is required to finish.");
                }
                else
                {
                    _log.Success($"WU install completed: {program.Name}");
                }
            }
            else if (rebootRequired)
            {
                // Some firmware returns a non-success code while still needing reboot to apply.
                result.Success = true;
                result.ErrorMessage = string.Empty;
                result.Output = "RebootRequired";
                program.UpdateAvailable = false;
                program.LastUpdated = DateTime.Now;
                program.Notes = "Reboot required to complete install";
                _log.Warn($"{program.Name}: install reported code {code} with RebootRequired — treating as pending reboot.");
            }
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _log.Error($"WU install {program.Name}: {ex.Message}");
        }

        result.EndTime = DateTime.Now;
        var doneMessage = result.Success
            ? (string.Equals(result.Output, "RebootRequired", StringComparison.Ordinal)
                ? "Installed — reboot required"
                : "Installed")
            : result.ErrorMessage;
        progress?.Report(new UpdateProgress
        {
            ProgramName = program.Name,
            ProgramKey = program.DisplayKey,
            Success = result.Success,
            Completed = completed + 1,
            Total = total,
            ItemPercent = 100,
            OverallPercent = total == 0 ? 100 : (int)((completed + 1) * 100.0 / total),
            Message = doneMessage
        });
        return result;
    }

    private static void TryAcceptEula(dynamic update)
    {
        try
        {
            if (update.EulaAccepted is bool accepted && !accepted)
                update.AcceptEula();
        }
        catch
        {
            try { update.AcceptEula(); } catch { /* ignore */ }
        }
    }

    private static bool LooksLikeFirmwareOrDriver(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        return name.Contains("firmware", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("bios", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("uefi", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("driver", StringComparison.OrdinalIgnoreCase);
    }

    private List<ProgramInfo> SearchStoreAppUpdates(
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        progress?.Report(new ScanProgress { Message = "Querying Microsoft Store update service…", Percent = 20 });
        EnsureUpdateService(WindowsStoreServiceId, "Windows Store");

        try
        {
            dynamic session = CreateSession();
            dynamic searcher = session.CreateUpdateSearcher();
            ConfigureSearcher(searcher, ServerSelectionOthers, WindowsStoreServiceId);
            _log.Info($"WU search [Windows Store]: IsInstalled=0 and IsHidden=0");
            dynamic result = searcher.Search("IsInstalled=0 and IsHidden=0");
            object updatesObj = result.Updates;
            var mapped = MapUpdates(updatesObj, preferSoftware: true, driversOnly: false, progress, ct);
            foreach (var p in mapped)
            {
                p.Source = PackageSource.Appx;
                p.Origin = "Appx";
                p.Category = UpdateCategory.Programs;
            }

            _log.Info($"Windows Store WU service returned {mapped.Count} pending app update(s).");
            return mapped;
        }
        catch (Exception ex)
        {
            _log.Warn($"Windows Store WU search failed: {ex.Message}");
            return [];
        }
    }

    private static dynamic CreateSession()
    {
        var type = Type.GetTypeFromProgID("Microsoft.Update.Session")
                   ?? throw new InvalidOperationException("Microsoft.Update.Session COM is not available on this system.");
        dynamic session = Activator.CreateInstance(type)
               ?? throw new InvalidOperationException("Could not create Windows Update session.");
        try { session.ClientApplicationID = "Windows Patch Manager"; } catch { /* ignore */ }
        return session;
    }

    private static void ConfigureSearcher(dynamic searcher, int serverSelection, string? serviceId)
    {
        try { searcher.Online = true; } catch { /* ignore */ }
        try { searcher.ServerSelection = serverSelection; } catch { /* ignore */ }
        if (serverSelection == ServerSelectionOthers && !string.IsNullOrWhiteSpace(serviceId))
        {
            try { searcher.ServiceID = serviceId; } catch { /* ignore */ }
        }

        try { searcher.IncludePotentiallySupersededUpdates = false; } catch { /* ignore */ }
    }

    private void EnsureUpdateService(string serviceId, string label)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Microsoft.Update.ServiceManager");
            if (type is null)
                return;

            dynamic mgr = Activator.CreateInstance(type)!;
            try { mgr.ClientApplicationID = "Windows Patch Manager"; } catch { /* ignore */ }

            try
            {
                dynamic services = mgr.Services;
                var count = (int)services.Count;
                for (var i = 0; i < count; i++)
                {
                    string id = "";
                    try { id = (string)services.Item(i).ServiceID; } catch { /* ignore */ }
                    if (id.Equals(serviceId, StringComparison.OrdinalIgnoreCase))
                        return;
                }
            }
            catch
            {
                // fall through to AddService2
            }

            // asfAllowPendingRegistration | asfAllowOnlineRegistration | asfRegisterServiceWithAU
            mgr.AddService2(serviceId, 7, "");
            _log.Info($"Registered Windows Update service '{label}' ({serviceId}).");
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not register update service '{label}': {ex.Message}");
        }
    }

    private static string? Safe(Func<string> f)
    {
        try { return f(); }
        catch { return null; }
    }
}

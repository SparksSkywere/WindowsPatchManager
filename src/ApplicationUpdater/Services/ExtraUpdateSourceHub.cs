using System.Collections.Concurrent;
using ApplicationUpdater.Helpers;
using ApplicationUpdater.Models;

namespace ApplicationUpdater.Services;

/// <summary>
/// Runs the extra native updaters (VS Code, Appx, Scoop, Visual Studio, tools)
/// during scan / check / install — in parallel when multiple sources are enabled.
/// </summary>
public sealed class ExtraUpdateSourceHub
{
    private readonly IReadOnlyList<IExtraUpdateSource> _sources;
    private readonly LogService _log;

    public ExtraUpdateSourceHub(
        VsCodeUpdateService vsCode,
        AppxUpdateService appx,
        ScoopService scoop,
        VisualStudioUpdateService visualStudio,
        DotNetToolUpdateService dotNetTool,
        PowerShellGalleryService powerShellGallery,
        LogService log)
    {
        _sources =
        [
            vsCode,
            appx,
            scoop,
            visualStudio,
            dotNetTool,
            powerShellGallery
        ];
        _log = log;
    }

    public bool Handles(PackageSource source) =>
        _sources.Any(s => s.Source == source);

    public async Task<IReadOnlyList<ProgramInfo>> ScanAllAsync(
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var enabled = _sources.Where(s => s.IsEnabled).ToList();
        if (enabled.Count == 0)
            return [];

        progress?.Report(new ScanProgress
        {
            Message = $"Scanning {enabled.Count} extra source(s) in parallel…",
            Percent = 10
        });

        var bag = new ConcurrentBag<ProgramInfo>();
        var done = 0;

        var tasks = enabled.Select(source => Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var label = PackageSourceNames.For(source.Source);
            try
            {
                var items = await source.ScanAsync(progress: null, ct).ConfigureAwait(false);
                foreach (var item in items)
                    bag.Add(item);

                var n = Interlocked.Increment(ref done);
                progress?.Report(new ScanProgress
                {
                    Message = $"{label}: {items.Count} item(s) ({n}/{enabled.Count})",
                    Percent = 10 + (int)(80.0 * n / enabled.Count)
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref done);
                _log.Error($"{label} scan failed: {ex.Message}");
            }
        }, ct)).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        var combined = bag.ToList();
        progress?.Report(new ScanProgress
        {
            Message = $"Extra sources: {combined.Count} item(s)",
            Percent = 100
        });
        return combined;
    }

    public async Task<IReadOnlyList<ProgramInfo>> CheckAllAsync(
        IReadOnlyList<ProgramInfo> existing,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var enabled = _sources.Where(s => s.IsEnabled).ToList();
        if (enabled.Count == 0)
            return [];

        progress?.Report(new ScanProgress
        {
            Message = $"Checking {enabled.Count} extra source(s) in parallel…",
            Percent = 10
        });

        var bag = new ConcurrentBag<ProgramInfo>();
        var done = 0;

        var tasks = enabled.Select(source => Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var label = PackageSourceNames.For(source.Source);
            try
            {
                var items = await source.CheckUpdatesAsync(existing, progress: null, ct).ConfigureAwait(false);
                var updates = items.Count(p => p.UpdateAvailable);
                _log.Info($"{label} check: {items.Count} row(s), {updates} update(s).");
                foreach (var item in items)
                    bag.Add(item);

                var n = Interlocked.Increment(ref done);
                progress?.Report(new ScanProgress
                {
                    Message = $"{label}: {updates} update(s) ({n}/{enabled.Count})",
                    Percent = 10 + (int)(80.0 * n / enabled.Count)
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref done);
                _log.Error($"{label} update check failed: {ex.Message}");
            }
        }, ct)).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return bag.ToList();
    }

    public Task<UpdateResult> UpgradeAsync(
        ProgramInfo program,
        IProgress<UpdateProgress>? progress = null,
        int completed = 0,
        int total = 1,
        CancellationToken ct = default)
    {
        var source = _sources.FirstOrDefault(s => s.Source == program.Source);
        if (source is null)
        {
            return Task.FromResult(new UpdateResult
            {
                Program = program,
                Success = false,
                ErrorMessage = $"No updater is registered for {program.Source}.",
                StartTime = DateTime.Now,
                EndTime = DateTime.Now
            });
        }

        return source.UpgradeAsync(program, progress, completed, total, ct);
    }
}

using ApplicationUpdater.Models;

namespace ApplicationUpdater.Services;

/// <summary>
/// Native / third-party updater that is not winget, Chocolatey, GitHub, or Windows Update.
/// </summary>
public interface IExtraUpdateSource
{
    PackageSource Source { get; }

    bool IsEnabled { get; }

    Task<IReadOnlyList<ProgramInfo>> ScanAsync(
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<ProgramInfo>> CheckUpdatesAsync(
        IReadOnlyList<ProgramInfo> existing,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default);

    Task<UpdateResult> UpgradeAsync(
        ProgramInfo program,
        IProgress<UpdateProgress>? progress = null,
        int completed = 0,
        int total = 1,
        CancellationToken ct = default);
}

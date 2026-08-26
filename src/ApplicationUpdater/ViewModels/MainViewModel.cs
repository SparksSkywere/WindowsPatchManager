using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using ApplicationUpdater.Helpers;
using ApplicationUpdater.Models;
using ApplicationUpdater.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace ApplicationUpdater.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly PatchManagerService _patchManager;
    private readonly SchedulerService _scheduler;
    private readonly LogService _log;
    private CancellationTokenSource? _cts;

    public ObservableCollection<ProgramItemViewModel> Programs { get; } = [];
    public ObservableCollection<ProgramItemViewModel> Drivers { get; } = [];
    public ObservableCollection<ProgramItemViewModel> WindowsUpdates { get; } = [];
    public ObservableCollection<ProgramItemViewModel> InstallResults { get; } = [];
    public ObservableCollection<ProgramItemViewModel> UninstallList { get; } = [];
    public ObservableCollection<string> LogEntries { get; } = [];

    public ICollectionView ProgramsView { get; }
    public ICollectionView DriversView { get; }
    public ICollectionView WindowsUpdatesView { get; }
    public ICollectionView InstallResultsView { get; }
    public ICollectionView UninstallListView { get; }

    [ObservableProperty] private string _statusText = "Ready";
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _catalogQuery = string.Empty;
    [ObservableProperty] private bool _showUpdatesOnly;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private bool _isProgressIndeterminate;
    [ObservableProperty] private string _progressPercentText = string.Empty;
    [ObservableProperty] private string _busyOverlayText = "Working…";
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _updateCount;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private string _summaryText = "No programs loaded";
    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private bool _isShowingHistory;
    [ObservableProperty] private bool _showEmptyState;
    [ObservableProperty] private string _emptyStateTitle = "No updates available";
    [ObservableProperty] private string _emptyStateDetail = "Run Scan or Check updates.";
    [ObservableProperty] private bool _showHistoryButton;
    [ObservableProperty] private bool _isUpdateTab = true;
    [ObservableProperty] private bool _isInstallTab;
    [ObservableProperty] private bool _isUninstallTab;
    [ObservableProperty] private string _selectedSourceFilter = AllSourcesFilter;

    public const string AllSourcesFilter = "All sources";

    public ObservableCollection<string> SourceFilterOptions { get; } = [AllSourcesFilter];

    private bool _rebuildingSourceFilter;

    /// <summary>
    /// Header checkbox: true = all selected, false = none, null = partial.
    /// Writing true/false selects or clears all rows on the active tab.
    /// </summary>
    [ObservableProperty] private bool? _selectAllChecked = false;

    public MainViewModel(PatchManagerService patchManager, SchedulerService scheduler, LogService log)
    {
        _patchManager = patchManager;
        _scheduler = scheduler;
        _log = log;

        ProgramsView = CollectionViewSource.GetDefaultView(Programs);
        ProgramsView.Filter = FilterProgram;
        ProgramsView.SortDescriptions.Add(new SortDescription(nameof(ProgramItemViewModel.UpdateAvailable), ListSortDirection.Descending));
        ProgramsView.SortDescriptions.Add(new SortDescription(nameof(ProgramItemViewModel.Name), ListSortDirection.Ascending));

        DriversView = CollectionViewSource.GetDefaultView(Drivers);
        DriversView.Filter = FilterProgram;
        DriversView.SortDescriptions.Add(new SortDescription(nameof(ProgramItemViewModel.UpdateAvailable), ListSortDirection.Descending));
        DriversView.SortDescriptions.Add(new SortDescription(nameof(ProgramItemViewModel.Name), ListSortDirection.Ascending));

        WindowsUpdatesView = CollectionViewSource.GetDefaultView(WindowsUpdates);
        WindowsUpdatesView.Filter = FilterProgram;
        // Critical / Important security first, then name
        WindowsUpdatesView.SortDescriptions.Add(new SortDescription(nameof(ProgramItemViewModel.SeverityRank), ListSortDirection.Ascending));
        WindowsUpdatesView.SortDescriptions.Add(new SortDescription(nameof(ProgramItemViewModel.IsSecurityUpdate), ListSortDirection.Descending));
        WindowsUpdatesView.SortDescriptions.Add(new SortDescription(nameof(ProgramItemViewModel.Name), ListSortDirection.Ascending));

        InstallResultsView = CollectionViewSource.GetDefaultView(InstallResults);
        InstallResultsView.Filter = FilterProgram;
        InstallResultsView.SortDescriptions.Add(new SortDescription(nameof(ProgramItemViewModel.Name), ListSortDirection.Ascending));

        UninstallListView = CollectionViewSource.GetDefaultView(UninstallList);
        UninstallListView.Filter = FilterProgram;
        UninstallListView.SortDescriptions.Add(new SortDescription(nameof(ProgramItemViewModel.Name), ListSortDirection.Ascending));

        _log.MessageLogged += (_, line) => UiThread.Post(() =>
        {
            LogEntries.Add(line);
            while (LogEntries.Count > 1000)
                LogEntries.RemoveAt(0);
        });
    }

    private ObservableCollection<ProgramItemViewModel> ActiveList => SelectedTabIndex switch
    {
        1 => Drivers,
        2 => WindowsUpdates,
        3 => InstallResults,
        4 => UninstallList,
        _ => Programs
    };

    /// <summary>Bound list for the selected tab.</summary>
    public ICollectionView ActiveView => SelectedTabIndex switch
    {
        1 => DriversView,
        2 => WindowsUpdatesView,
        3 => InstallResultsView,
        4 => UninstallListView,
        _ => ProgramsView
    };

    partial void OnSearchTextChanged(string value) => RefreshAllViews();

    partial void OnSelectedSourceFilterChanged(string value)
    {
        if (_rebuildingSourceFilter)
            return;
        RefreshAllViews();
    }

    private void RefreshAllViews() =>
        UiThread.Post(() =>
        {
            ProgramsView.Refresh();
            DriversView.Refresh();
            WindowsUpdatesView.Refresh();
            InstallResultsView.Refresh();
            UninstallListView.Refresh();
            RefreshSummary();
        });

    partial void OnShowUpdatesOnlyChanged(bool value)
    {
        _patchManager.Config.Config.General.ShowOnlyUpdatable = value;
        _patchManager.Config.Save();
        UiThread.Post(() =>
        {
            ProgramsView.Refresh();
            DriversView.Refresh();
            WindowsUpdatesView.Refresh();
            RefreshSummary();
        });
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        // Tab switch only updates the bound list — no automatic re-scan (initial scan on load covers apps/drivers/WU).
        IsShowingHistory = false;
        IsUpdateTab = value is 0 or 1 or 2;
        IsInstallTab = value == 3;
        IsUninstallTab = value == 4;
        OnPropertyChanged(nameof(ActiveView));
        RebuildSourceFilterOptions();
        RefreshSummary();
        UpdateEmptyState();
        UpdateSelectAllHeader();
    }

    /// <summary>
    /// Header tick-all: if every row is selected, clear selection; otherwise select all.
    /// </summary>
    [RelayCommand]
    private void ToggleSelectAll()
    {
        if (ActiveList.Count > 0 && ActiveList.All(p => p.IsSelected))
            SelectNone();
        else
            SelectAll();
    }

    private bool FilterProgram(object obj)
    {
        if (obj is not ProgramItemViewModel item)
            return false;

        // "Show updates only" only applies to update tabs
        if (IsUpdateTab && ShowUpdatesOnly && !item.UpdateAvailable)
            return false;

        if (!string.IsNullOrWhiteSpace(SelectedSourceFilter) &&
            !SelectedSourceFilter.Equals(AllSourcesFilter, StringComparison.OrdinalIgnoreCase) &&
            !item.Source.Equals(SelectedSourceFilter, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrWhiteSpace(SearchText))
            return true;

        var q = SearchText.Trim();
        return item.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               item.PackageId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               item.Publisher.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               item.Source.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               item.AvailableVersion.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               item.Severity.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               item.CveIds.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               item.KbId.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private async Task LoadedAsync()
    {
        ShowUpdatesOnly = _patchManager.Config.Config.General.ShowOnlyUpdatable;
        _log.Info($"Windows Patch Manager {AppInfo.Version} started.");

        // 1) Application self-update first (prompt; if accepted, install and exit).
        var restartingForUpdate = await CheckAndPromptSelfUpdateAsync().ConfigureAwait(true);
        if (restartingForUpdate)
            return;

        // 2) One pass: programs (+ update check), drivers, and Windows Update together.
        await ScanAllUpdateTabsAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Checks GitHub for a newer app build. Prompts the user; on Yes downloads and
    /// launches the installer then shuts down. Returns true if the app is exiting for update.
    /// </summary>
    private async Task<bool> CheckAndPromptSelfUpdateAsync()
    {
        if (!_patchManager.Config.Config.GitHub.SelfUpdate.Enabled)
        {
            _log.Info("Self-update skipped (disabled in Options).");
            return false;
        }

        ProgramInfo? update = null;
        try
        {
            StatusText = "Checking for application updates…";
            await RunBusyAsync("Checking for application updates…", async (ct, progress) =>
            {
                update = await _patchManager.CheckSelfUpdateAsync(progress, ct).ConfigureAwait(false);
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Warn($"Self-update check error: {ex.Message}");
            StatusText = "Ready";
            return false;
        }

        if (update is null || !update.UpdateAvailable || string.IsNullOrWhiteSpace(update.DownloadUrl))
        {
            StatusText = "Ready";
            return false;
        }

        var assetNote = string.IsNullOrWhiteSpace(update.Notes) ? "" : $"\nPackage: {update.Notes}";
        var answer = MessageBox.Show(
            $"A new version of {AppInfo.ProductName} is available.\n\n" +
            $"Current version:  {AppInfo.Version}\n" +
            $"Available version: {update.AvailableVersion}{assetNote}\n\n" +
            "Do you want to download and install the update now?\n\n" +
            "The application will close so the installer can replace files.",
            "Update available",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information,
            MessageBoxResult.Yes);

        if (answer != MessageBoxResult.Yes)
        {
            _log.Info($"Self-update to {update.AvailableVersion} declined by user.");
            StatusText = $"Update {update.AvailableVersion} available (skipped)";
            return false;
        }

        UpdateResult? result = null;
        try
        {
            await RunBusyAsync($"Downloading {AppInfo.ProductName} {update.AvailableVersion}…", async (ct, progress) =>
            {
                // Map UpdateProgress → busy overlay
                var mapped = new Progress<UpdateProgress>(p =>
                {
                    UiThread.Post(() =>
                    {
                        if (p.ItemPercent >= 0)
                        {
                            IsProgressIndeterminate = false;
                            ProgressValue = p.ItemPercent;
                            ProgressPercentText = $"{p.ItemPercent}%";
                        }
                        if (!string.IsNullOrWhiteSpace(p.Message))
                            BusyOverlayText = p.Message;
                    });
                });
                result = await _patchManager.InstallSelfUpdateAsync(update, mapped, ct).ConfigureAwait(false);
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Error($"Self-update download/install failed: {ex.Message}");
            MessageBox.Show(
                $"Could not install the update:\n\n{ex.Message}",
                "Update failed",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            StatusText = "Update failed";
            return false;
        }

        if (result is null || !result.Success)
        {
            var err = result?.ErrorMessage ?? "Unknown error";
            MessageBox.Show(
                $"Could not install the update:\n\n{err}",
                "Update failed",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            StatusText = "Update failed";
            return false;
        }

        MessageBox.Show(
            "The installer has started.\n\n" +
            "Windows Patch Manager will close now so the update can finish.\n" +
            "Re-open the app after installation completes.",
            "Installing update",
            MessageBoxButton.OK,
            MessageBoxImage.Information);

        _log.Info("Shutting down for self-update installer.");
        Application.Current.Shutdown(0);
        return true;
    }

    /// <summary>Manual: Help → Check for application update…</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task CheckAppUpdateAsync()
    {
        // Temporarily force-enabled check even if auto-check is off; still respects SelfUpdate.Enabled.
        if (!_patchManager.Config.Config.GitHub.SelfUpdate.Enabled)
        {
            MessageBox.Show(
                "Application self-update is disabled in Options.\n\n" +
                "Enable “Check GitHub for Windows Patch Manager self-update” under Options → General.",
                "Self-update disabled",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var restarting = await CheckAndPromptSelfUpdateAsync().ConfigureAwait(true);
        if (restarting)
            return;

        // If no update (or user declined), surface a clear message when nothing was available
        if (StatusText.Contains("skipped", StringComparison.OrdinalIgnoreCase))
            return;

        // Re-check to distinguish "up to date" vs failed
        ProgramInfo? latest = null;
        try
        {
            latest = await _patchManager.CheckSelfUpdateAsync().ConfigureAwait(true);
        }
        catch { /* already logged */ }

        if (latest is null || !latest.UpdateAvailable)
        {
            MessageBox.Show(
                $"{AppInfo.ProductName} is up to date.\n\nCurrent version: {AppInfo.Version}",
                "No update available",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            StatusText = $"Up to date ({AppInfo.Version})";
        }
    }

    /// <summary>
    /// One busy pass: inventory + update check for programs, plus drivers and Windows Update,
    /// all started together.
    /// </summary>
    private async Task ScanAllUpdateTabsAsync()
    {
        IsShowingHistory = false;
        await RunBusyAsync("Scanning for updates…", async (ct, progress) =>
        {
            progress.Report(new ScanProgress { Message = "Scanning for updates…", Percent = 5 });

            // Programs: scan then check (check needs inventory). Drivers + WU run alongside.
            var programsTask = Task.Run(async () =>
            {
                await _patchManager.ScanAsync(progress: null, ct).ConfigureAwait(false);
                return await _patchManager.CheckUpdatesAsync(progress: null, ct).ConfigureAwait(false);
            }, ct);

            var driversTask = _patchManager.ScanDriversAsync(progress: null, ct);
            var wuTask = _patchManager.ScanWindowsUpdatesAsync(progress: null, ct);

            await Task.WhenAll(programsTask, driversTask, wuTask).ConfigureAwait(false);

            var drivers = await driversTask.ConfigureAwait(false);
            var wu = await wuTask.ConfigureAwait(false);
            _ = await programsTask.ConfigureAwait(false);

            UiThread.Send(() =>
            {
                ReplaceList(Programs, _patchManager.Programs);
                ReplaceList(Drivers, drivers);
                ReplaceList(WindowsUpdates, wu);
                var critical = WindowsUpdates.Count(i =>
                    string.Equals(i.Severity, "Critical", StringComparison.OrdinalIgnoreCase));
                var programUpdates = Programs.Count(p => p.UpdateAvailable);
                StatusText =
                    $"Scan complete · {programUpdates} program update(s) · {Drivers.Count} driver(s) · {WindowsUpdates.Count} Windows/CVE" +
                    (critical > 0 ? $" · {critical} Critical" : "");
            });
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ScanAsync()
    {
        IsShowingHistory = false;

        // Programs / Drivers / Windows Update: one combined pass.
        if (SelectedTabIndex is not (3 or 4))
        {
            await ScanAllUpdateTabsAsync().ConfigureAwait(true);
            return;
        }

        await RunBusyAsync("Scanning for updates…", async (ct, progress) =>
        {
            if (SelectedTabIndex == 4)
            {
                var list = await _patchManager.ListWingetInstalledAsync(ct).ConfigureAwait(false);
                UiThread.Send(() => ReplaceList(UninstallList, list));
            }
            else
            {
                await SearchCatalogInternalAsync(ct, progress).ConfigureAwait(false);
            }
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task SearchCatalogAsync()
    {
        if (SelectedTabIndex != 3)
            SelectedTabIndex = 3;

        await RunBusyAsync("Searching winget…", async (ct, progress) =>
        {
            await SearchCatalogInternalAsync(ct, progress).ConfigureAwait(false);
        }).ConfigureAwait(true);
    }

    private async Task SearchCatalogInternalAsync(CancellationToken ct, IProgress<ScanProgress> progress)
    {
        var q = !string.IsNullOrWhiteSpace(CatalogQuery) ? CatalogQuery : SearchText;
        if (string.IsNullOrWhiteSpace(q))
        {
            UiThread.Send(() =>
            {
                StatusText = "Enter a package name or ID to search winget";
                UpdateEmptyState();
            });
            return;
        }

        progress.Report(new ScanProgress { Message = $"Searching winget for \"{q.Trim()}\"…", Percent = 20 });
        var list = await _patchManager.SearchWingetAsync(q.Trim(), ct).ConfigureAwait(false);
        UiThread.Send(() =>
        {
            ReplaceList(InstallResults, list);
            StatusText = list.Count == 0
                ? $"No winget packages matched \"{q.Trim()}\""
                : $"Found {list.Count} package(s)";
        });
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task InstallSelectedAsync()
    {
        if (SelectedTabIndex != 3)
            SelectedTabIndex = 3;

        var selected = InstallResults.Where(p => p.IsSelected).Select(p => p.Model).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(
                "Select one or more packages from the Install tab search results.",
                "Install",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        await RunBusyAsync($"Installing {selected.Count} package(s)…", async (ct, _) =>
        {
            var done = 0;
            foreach (var program in selected)
            {
                ct.ThrowIfCancellationRequested();
                UiThread.Post(() =>
                {
                    SetDeterminateProgress(done * 100.0 / selected.Count, $"Installing {program.Name}…");
                    BusyOverlayText = $"Installing {program.Name}\n{done + 1} of {selected.Count}";
                });

                var result = await _patchManager.InstallPackageAsync(program, ct).ConfigureAwait(false);
                if (result.Success)
                    _log.Success($"Installed {program.Name}");
                else
                    _log.Error($"Install failed {program.Name}: {result.ErrorMessage}");
                done++;
            }

            UiThread.Send(() => StatusText = $"Install finished ({done} package(s))");
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task LoadUninstallListAsync()
    {
        if (SelectedTabIndex != 4)
            SelectedTabIndex = 4;

        await RunBusyAsync("Loading installed packages…", async (ct, progress) =>
        {
            progress.Report(new ScanProgress { Message = "Listing winget packages…", Percent = 30 });
            var list = await _patchManager.ListWingetInstalledAsync(ct).ConfigureAwait(false);
            UiThread.Send(() =>
            {
                ReplaceList(UninstallList, list);
                StatusText = $"Loaded {list.Count} installed package(s)";
            });
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task UninstallSelectedAsync()
    {
        if (SelectedTabIndex != 4)
            SelectedTabIndex = 4;

        var selected = UninstallList.Where(p => p.IsSelected).Select(p => p.Model).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(
                "Select one or more installed packages to uninstall.",
                "Uninstall",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            $"Uninstall {selected.Count} package(s)?\n\n{string.Join("\n", selected.Take(8).Select(p => "• " + p.Name))}" +
            (selected.Count > 8 ? $"\n… and {selected.Count - 8} more" : string.Empty),
            "Confirm uninstall",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
            return;

        await RunBusyAsync($"Uninstalling {selected.Count} package(s)…", async (ct, _) =>
        {
            var done = 0;
            var removed = new List<string>();
            foreach (var program in selected)
            {
                ct.ThrowIfCancellationRequested();
                UiThread.Post(() =>
                {
                    SetDeterminateProgress(done * 100.0 / selected.Count, $"Uninstalling {program.Name}…");
                    BusyOverlayText = $"Uninstalling {program.Name}\n{done + 1} of {selected.Count}";
                });

                var result = await _patchManager.UninstallPackageAsync(program, ct).ConfigureAwait(false);
                if (result.Success)
                {
                    removed.Add(program.PackageId);
                    _log.Success($"Uninstalled {program.Name}");
                }
                else
                    _log.Error($"Uninstall failed {program.Name}: {result.ErrorMessage}");
                done++;
            }

            UiThread.Send(() =>
            {
                foreach (var id in removed)
                {
                    var item = UninstallList.FirstOrDefault(p =>
                        string.Equals(p.PackageId, id, StringComparison.OrdinalIgnoreCase));
                    if (item is not null)
                        UninstallList.Remove(item);
                }

                UninstallListView.Refresh();
                StatusText = $"Uninstall finished ({removed.Count} removed)";
                RefreshSummary();
                UpdateEmptyState();
            });
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task CheckUpdatesAsync()
    {
        IsShowingHistory = false;
        // Same combined pass as Scan — keeps drivers / WU / programs in sync.
        if (SelectedTabIndex is not (3 or 4))
        {
            await ScanAllUpdateTabsAsync().ConfigureAwait(true);
            return;
        }

        await RunBusyAsync("Scanning for updates…", async (ct, progress) =>
        {
            if (_patchManager.Programs.Count == 0)
            {
                var scanned = await _patchManager.ScanAsync(progress, ct).ConfigureAwait(false);
                UiThread.Send(() => ReplaceList(Programs, scanned));
            }

            await _patchManager.CheckUpdatesAsync(progress, ct).ConfigureAwait(false);
            UiThread.Send(() =>
            {
                ReplaceList(Programs, _patchManager.Programs);
                if (_patchManager.Config.Config.Notifications.ShowUpdateAvailable && UpdateCount > 0)
                    StatusText = $"{UpdateCount} update(s) available";
            });
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task ShowUpdateHistoryAsync()
    {
        // Always load history — no confirmation dialogs.
        // If on Programs tab, open Windows Updates history by default.
        if (SelectedTabIndex is not (1 or 2))
            SelectedTabIndex = 2;

        var driversOnly = SelectedTabIndex == 1;
        await RunBusyAsync("Loading update history…", async (ct, progress) =>
        {
            var list = await _patchManager.GetUpdateHistoryAsync(driversOnly, progress, ct).ConfigureAwait(false);
            UiThread.Send(() =>
            {
                IsShowingHistory = true;
                if (driversOnly)
                    ReplaceList(Drivers, list);
                else
                    ReplaceList(WindowsUpdates, list);

                StatusText = list.Count == 0
                    ? "No installed updates found in Windows Update history"
                    : $"Showing {list.Count} installed update(s) from history";
            });
        }).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task BackToAvailableUpdatesAsync()
    {
        IsShowingHistory = false;
        if (SelectedTabIndex == 1 || SelectedTabIndex == 2)
            await CheckUpdatesAsync().ConfigureAwait(true);
        else
            UpdateEmptyState();
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task UpdateSelectedAsync()
    {
        var selected = ActiveList.Where(p => p.IsSelected && p.UpdateAvailable).Select(p => p.Model).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(
                "Select one or more items that have updates available.",
                "Windows Patch Manager",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        await RunUpdatesAsync(selected).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task UpdateAllAsync()
    {
        var all = ActiveList.Where(p => p.UpdateAvailable).Select(p => p.Model).ToList();
        if (all.Count == 0)
        {
            MessageBox.Show(
                "No updates are available on this tab. Run Check for Updates first.",
                "Windows Patch Manager",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        await RunUpdatesAsync(all).ConfigureAwait(true);
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var p in ActiveList)
            p.IsSelected = true;
        RefreshSelectionCount();
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var p in ActiveList)
            p.IsSelected = false;
        RefreshSelectionCount();
    }

    [RelayCommand]
    private void SelectUpdatesOnly()
    {
        foreach (var p in ActiveList)
            p.IsSelected = p.UpdateAvailable;
        RefreshSelectionCount();
    }

    /// <summary>Sync header tick-all checkbox with current row selection.</summary>
    private void UpdateSelectAllHeader()
    {
        if (ActiveList.Count == 0)
        {
            SelectAllChecked = false;
            return;
        }

        var selected = ActiveList.Count(p => p.IsSelected);
        SelectAllChecked = selected == 0
            ? false
            : selected == ActiveList.Count
                ? true
                : null;
    }

    [RelayCommand]
    private void Export()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export list",
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            FileName = $"updates_{DateTime.Now:yyyyMMdd_HHmmss}.json",
            DefaultExt = ".json",
            AddExtension = true
        };

        if (dlg.ShowDialog() != true)
            return;

        try
        {
            _patchManager.Export(dlg.FileName);
            MessageBox.Show($"Exported to:\n{dlg.FileName}", "Export complete",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void OpenConfigFolder()
    {
        var dir = _patchManager.Config.AppDataDirectory;
        Directory.CreateDirectory(dir);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = dir,
            UseShellExecute = true
        });
    }

    [RelayCommand]
    private void CreateSchedule()
    {
        if (_scheduler.CreateDailyTask())
        {
            MessageBox.Show(
                $"Daily scheduled task \"{SchedulerService.TaskName}\" was created.\n\nYou can change the schedule in Task Scheduler (taskschd.msc).",
                "Scheduled task",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        else
        {
            MessageBox.Show(
                "Could not create the scheduled task. Try running Windows Patch Manager as administrator.",
                "Scheduled task",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void RemoveSchedule()
    {
        if (_scheduler.RemoveTask())
        {
            MessageBox.Show("Scheduled task removed.", "Scheduled task",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            MessageBox.Show("Scheduled task was not found or could not be removed.", "Scheduled task",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        _cts?.Cancel();
        StatusText = "Cancelling...";
    }

    [RelayCommand]
    private void ClearLog() => LogEntries.Clear();

    [RelayCommand]
    private void RefreshSelection() => RefreshSelectionCount();

    public void NotifyListChanged()
    {
        ActiveView.Refresh();
        RefreshSummary();
    }

    private bool CanRun() => !IsBusy;

    private async Task RunUpdatesAsync(List<ProgramInfo> programs)
    {
        var tab = SelectedTabIndex;

        await RunBusyAsync($"Updating {programs.Count} item(s)…", async (ct, scanProgress) =>
        {
            var progress = new Progress<UpdateProgress>(p =>
            {
                UiThread.Post(() =>
                {
                    if (p.OverallPercent >= 0)
                        SetDeterminateProgress(p.OverallPercent, p.Message ?? p.ProgramName);
                    else if (p.Total > 0)
                    {
                        var pct = p.Completed * 100.0 / p.Total;
                        if (p.ItemPercent >= 0)
                            pct = (p.Completed + p.ItemPercent / 100.0) * 100.0 / p.Total;
                        SetDeterminateProgress(pct, p.Message ?? $"Updating {p.ProgramName} ({p.Completed}/{p.Total})");
                    }

                    // % is shown under the swirl; keep overlay text to the current step only
                    BusyOverlayText = string.IsNullOrWhiteSpace(p.Message)
                        ? $"Updating {p.ProgramName}\n{p.Completed} of {p.Total}"
                        : $"{p.ProgramName}\n{p.Message}";

                    // Per-row progress cell
                    if (!string.IsNullOrWhiteSpace(p.ProgramKey))
                    {
                        var row = FindRow(p.ProgramKey) ?? FindRowByName(p.ProgramName);
                        if (row is not null)
                        {
                            if (p.ItemPercent >= 0)
                                row.SetProgress(p.ItemPercent, p.Message);
                            if (p.Completed > 0 && p.ItemPercent >= 100)
                            {
                                if (p.Success)
                                    row.SetProgress(100, "Done");
                                else if (!string.IsNullOrWhiteSpace(p.Message))
                                    row.SetProgress(p.ItemPercent < 0 ? 0 : p.ItemPercent, p.Message);
                            }
                        }
                    }

                    if (!p.IsStarting && p.Completed > 0 && p.ItemPercent >= 100)
                    {
                        if (p.Success)
                            _log.Success($"Updated {p.ProgramName}");
                        else if (!string.IsNullOrWhiteSpace(p.Message))
                            _log.Error($"Failed {p.ProgramName}: {p.Message}");
                    }
                });
            });

            var results = await _patchManager.UpdateAsync(programs, progress, ct).ConfigureAwait(false);
            var ok = results.Values.Count(r => r.Success);
            var fail = results.Count - ok;
            var rebootNeeded = results.Values.Count(r =>
                r.Success && string.Equals(r.Output, "RebootRequired", StringComparison.Ordinal));
            _log.Info(
                $"Updates finished: {ok} succeeded, {fail} failed" +
                (rebootNeeded > 0 ? $", {rebootNeeded} need reboot" : "") + ".");

            // Immediately drop successful items from the visible list so firmware/driver
            // installs that leave WU busy don't keep showing as pending while we refresh.
            UiThread.Send(() =>
            {
                foreach (var vm in ActiveList)
                    vm.ClearProgress();

                PruneSuccessfulUpdatesFromUi(results);

                StatusText = rebootNeeded > 0
                    ? $"Updates finished: {ok} ok, {fail} failed, {rebootNeeded} need reboot — refreshing…"
                    : $"Updates finished: {ok} succeeded, {fail} failed — refreshing…";
                BusyOverlayText = "Refreshing lists…";
            });

            // Re-query so lists stay accurate. Drivers/WU can hang after firmware — bound the wait.
            await RefreshListsAfterUpdatesAsync(tab, scanProgress, ct).ConfigureAwait(false);

            UiThread.Send(() =>
            {
                StatusText = rebootNeeded > 0
                    ? $"Updates finished: {ok} ok, {fail} failed — reboot required for {rebootNeeded}"
                    : $"Updates finished: {ok} succeeded, {fail} failed";
                RefreshSummary();
                UpdateEmptyState();
            });
        }).ConfigureAwait(true);
    }

    private void PruneSuccessfulUpdatesFromUi(IReadOnlyDictionary<string, UpdateResult> results)
    {
        foreach (var result in results.Values.Where(r => r.Success))
        {
            var key = result.Program.DisplayKey;
            var id = result.Program.PackageId;

            void Prune(ObservableCollection<ProgramItemViewModel> list)
            {
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    var row = list[i];
                    if (string.Equals(row.Model.DisplayKey, key, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrWhiteSpace(id) &&
                         string.Equals(row.PackageId, id, StringComparison.OrdinalIgnoreCase)))
                    {
                        list.RemoveAt(i);
                    }
                }
            }

            Prune(Programs);
            Prune(Drivers);
            Prune(WindowsUpdates);
        }
    }

    /// <summary>
    /// After an install run, re-scan the affected tab(s) so completed updates clear from the UI.
    /// Driver/WU refresh is time-bounded — OEM firmware often leaves the WU agent busy.
    /// </summary>
    private async Task RefreshListsAfterUpdatesAsync(
        int tab,
        IProgress<ScanProgress> progress,
        CancellationToken ct)
    {
        const int driverOrWuRefreshSeconds = 90;

        if (tab == 1)
        {
            progress.Report(new ScanProgress { Message = "Refreshing driver updates…", Percent = 90 });
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(driverOrWuRefreshSeconds));
                var drivers = await _patchManager.ScanDriversAsync(progress, timeout.Token).ConfigureAwait(false);
                UiThread.Send(() => ReplaceList(Drivers, drivers));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _log.Warn(
                    $"Driver re-scan timed out after {driverOrWuRefreshSeconds}s " +
                    "(Windows Update may still be finishing a firmware install). UI already cleared installed items.");
            }
            catch (Exception ex)
            {
                _log.Warn($"Driver re-scan failed: {ex.Message}");
            }

            return;
        }

        if (tab == 2)
        {
            progress.Report(new ScanProgress { Message = "Refreshing Windows Update / CVE…", Percent = 90 });
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(driverOrWuRefreshSeconds));
                var wu = await _patchManager.ScanWindowsUpdatesAsync(progress, timeout.Token).ConfigureAwait(false);
                UiThread.Send(() => ReplaceList(WindowsUpdates, wu));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _log.Warn(
                    $"Windows Update re-scan timed out after {driverOrWuRefreshSeconds}s. " +
                    "UI already cleared installed items.");
            }
            catch (Exception ex)
            {
                _log.Warn($"Windows Update re-scan failed: {ex.Message}");
            }

            return;
        }

        // Programs (and any other tab): re-check program updates so cleared flags stick.
        progress.Report(new ScanProgress { Message = "Refreshing program updates…", Percent = 85 });
        try
        {
            if (_patchManager.Programs.Count == 0)
            {
                var scanned = await _patchManager.ScanAsync(progress, ct).ConfigureAwait(false);
                UiThread.Send(() => ReplaceList(Programs, scanned));
            }

            await _patchManager.CheckUpdatesAsync(progress, ct).ConfigureAwait(false);
            UiThread.Send(() => ReplaceList(Programs, _patchManager.Programs));
        }
        catch (Exception ex)
        {
            _log.Warn($"Program update refresh failed: {ex.Message}");
        }
    }

    private ProgramItemViewModel? FindRow(string key) =>
        Programs.Concat(Drivers).Concat(WindowsUpdates)
            .FirstOrDefault(p => string.Equals(p.Model.DisplayKey, key, StringComparison.OrdinalIgnoreCase));

    private ProgramItemViewModel? FindRowByName(string name) =>
        ActiveList.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    private async Task RunBusyAsync(string status, Func<CancellationToken, IProgress<ScanProgress>, Task> work)
    {
        if (IsBusy) return;

        _cts = new CancellationTokenSource();
        IsBusy = true;
        SetIndeterminateProgress(status);
        BusyOverlayText = status;
        NotifyBusyCommands();

        var progress = new Progress<ScanProgress>(p =>
        {
            UiThread.Post(() =>
            {
                if (p.Percent >= 0)
                {
                    SetDeterminateProgress(p.Percent, p.Message);
                    BusyOverlayText = p.Message;
                }
                else
                {
                    SetIndeterminateProgress(p.Message);
                    BusyOverlayText = p.Message;
                }
            });
        });

        try
        {
            await work(_cts.Token, progress).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Operation cancelled";
            _log.Warn("Operation cancelled by user.");
        }
        catch (Exception ex)
        {
            StatusText = "Error";
            _log.Error(ex.Message);
            MessageBox.Show(ex.Message, "Windows Patch Manager", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
            if (ProgressValue < 100 &&
                !StatusText.Contains("fail", StringComparison.OrdinalIgnoreCase) &&
                !StatusText.Contains("cancel", StringComparison.OrdinalIgnoreCase) &&
                !StatusText.Contains("Error", StringComparison.OrdinalIgnoreCase))
            {
                ProgressValue = 100;
            }

            ProgressPercentText = ProgressValue >= 100 ? "100%" : $"{(int)Math.Round(ProgressValue)}%";
            BusyOverlayText = "Working…";
            NotifyBusyCommands();
            _cts?.Dispose();
            _cts = null;
            RefreshSummary();
            UpdateEmptyState();
        }
    }

    private void SetIndeterminateProgress(string status)
    {
        IsProgressIndeterminate = true;
        ProgressValue = 0;
        ProgressPercentText = "…";
        StatusText = status;
    }

    private void SetDeterminateProgress(double percent, string status)
    {
        IsProgressIndeterminate = false;
        ProgressValue = Math.Clamp(percent, 0, 100);
        ProgressPercentText = $"{(int)Math.Round(ProgressValue)}%";
        StatusText = status;
    }

    private void NotifyBusyCommands()
    {
        ScanCommand.NotifyCanExecuteChanged();
        CheckUpdatesCommand.NotifyCanExecuteChanged();
        CheckAppUpdateCommand.NotifyCanExecuteChanged();
        UpdateSelectedCommand.NotifyCanExecuteChanged();
        UpdateAllCommand.NotifyCanExecuteChanged();
        ShowUpdateHistoryCommand.NotifyCanExecuteChanged();
        BackToAvailableUpdatesCommand.NotifyCanExecuteChanged();
        SearchCatalogCommand.NotifyCanExecuteChanged();
        InstallSelectedCommand.NotifyCanExecuteChanged();
        LoadUninstallListCommand.NotifyCanExecuteChanged();
        UninstallSelectedCommand.NotifyCanExecuteChanged();
    }

    private void ReplaceList(ObservableCollection<ProgramItemViewModel> target, IReadOnlyList<ProgramInfo> list)
    {
        target.Clear();
        foreach (var p in list)
        {
            var vm = new ProgramItemViewModel(p);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ProgramItemViewModel.IsSelected))
                    RefreshSelectionCount();
            };
            target.Add(vm);
        }

        if (ReferenceEquals(target, Programs))
            ProgramsView.Refresh();
        else if (ReferenceEquals(target, Drivers))
            DriversView.Refresh();
        else if (ReferenceEquals(target, WindowsUpdates))
            WindowsUpdatesView.Refresh();
        else if (ReferenceEquals(target, InstallResults))
            InstallResultsView.Refresh();
        else if (ReferenceEquals(target, UninstallList))
            UninstallListView.Refresh();

        RebuildSourceFilterOptions();
        RefreshSummary();
        UpdateEmptyState();
    }

    private void RebuildSourceFilterOptions()
    {
        var seen = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ActiveList)
        {
            if (!string.IsNullOrWhiteSpace(item.Source) && item.Source != "—")
                seen.Add(item.Source);
        }

        var previous = SelectedSourceFilter;
        _rebuildingSourceFilter = true;
        try
        {
            SourceFilterOptions.Clear();
            SourceFilterOptions.Add(AllSourcesFilter);
            foreach (var label in seen)
                SourceFilterOptions.Add(label);

            SelectedSourceFilter =
                !string.IsNullOrWhiteSpace(previous) &&
                (previous.Equals(AllSourcesFilter, StringComparison.OrdinalIgnoreCase) || seen.Contains(previous))
                    ? previous
                    : AllSourcesFilter;
        }
        finally
        {
            _rebuildingSourceFilter = false;
        }
    }

    private void RefreshSelectionCount()
    {
        SelectedCount = ActiveList.Count(p => p.IsSelected);
        UpdateSelectAllHeader();
        RefreshSummary();
    }

    private int CountVisible()
    {
        var n = 0;
        foreach (var _ in ActiveView)
            n++;
        return n;
    }

    private void RefreshSummary()
    {
        TotalCount = ActiveList.Count;
        UpdateCount = ActiveList.Count(p => p.UpdateAvailable);
        SelectedCount = ActiveList.Count(p => p.IsSelected);
        var visible = CountVisible();

        SummaryText = SelectedTabIndex switch
        {
            1 => IsShowingHistory
                ? $"{visible} driver history · {SelectedCount} selected"
                : $"{visible} drivers · {UpdateCount} updates · {SelectedCount} selected",
            2 => IsShowingHistory
                ? $"{visible} update history · {SelectedCount} selected"
                : $"{visible} Windows updates · {UpdateCount} pending · {SelectedCount} selected",
            3 => $"{visible} search results · {SelectedCount} selected",
            4 => $"{visible} installed · {SelectedCount} selected",
            _ => ShowUpdatesOnly && TotalCount > 0
                ? $"{visible} shown · {TotalCount} total · {UpdateCount} updates · {SelectedCount} selected"
                : $"{visible} programs · {UpdateCount} updates · {SelectedCount} selected"
        };
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        if (IsBusy)
        {
            ShowEmptyState = false;
            return;
        }

        var visible = CountVisible();
        // Empty list OR filter hides everything (e.g. Show updates only with 0 updates)
        var empty = visible == 0;
        ShowEmptyState = empty;

        if (!empty)
        {
            ShowHistoryButton = false;
            return;
        }

        switch (SelectedTabIndex)
        {
            case 1:
                EmptyStateTitle = IsShowingHistory ? "No driver history" : "No driver updates available";
                EmptyStateDetail = IsShowingHistory
                    ? "No successful driver installs found in Windows Update history."
                    : "Nothing pending. You can open update history below.";
                ShowHistoryButton = !IsShowingHistory;
                break;
            case 2:
                EmptyStateTitle = IsShowingHistory ? "No update history" : "No Windows updates available";
                EmptyStateDetail = IsShowingHistory
                    ? "No successful installs found in Windows Update history."
                    : "Nothing pending. You can open update history below.";
                ShowHistoryButton = !IsShowingHistory;
                break;
            case 3:
                EmptyStateTitle = "Search packages to install";
                EmptyStateDetail = "Enter a name or package ID in the catalog box, then Search.";
                ShowHistoryButton = false;
                break;
            case 4:
                EmptyStateTitle = "No packages loaded";
                EmptyStateDetail = "Click Load installed to list winget packages you can uninstall.";
                ShowHistoryButton = false;
                break;
            default:
                if (ActiveList.Count > 0 && ShowUpdatesOnly && UpdateCount == 0)
                {
                    EmptyStateTitle = "No updates available";
                    EmptyStateDetail =
                        $"{ActiveList.Count} programs are loaded, but none have updates.\n" +
                        "Turn off “Show updates only” above to see the full list.";
                }
                else
                {
                    EmptyStateTitle = "No programs loaded";
                    EmptyStateDetail = "Click Scan, then Check updates.";
                }

                ShowHistoryButton = false;
                break;
        }
    }
}

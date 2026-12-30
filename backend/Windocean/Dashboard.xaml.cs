using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Path = System.IO.Path;
using Registry = Microsoft.Win32.Registry;

namespace Windocean;

public partial class Dashboard : Window
{
    private const int PageSize = 200;
    private const string BackgroundComparisonStatus = "Snapshot saved. Comparing changes in the background.";
    private readonly StorageSession session;
    private readonly ScanStore store;
    private ScanScope? scope;
    private ScanStatus? displayedScan;
    private IReadOnlyList<ScanIssue> displayedIssues = [];
    private bool displayedScanHasFileIndex;
    private CancellationTokenSource? cancellation;
    private Task? activeScan;
    private CancellationTokenSource? automaticComparison;
    private Task? activeFileAction;
    private CancellationTokenSource? fileActionCancellation;
    private Task? activeHistoryDeletion;
    private Task? activeExport;
    private readonly HashSet<Task> automaticComparisons = [];
    private Task? activeSnapshotComparison;
    private Task? activeSnapshotMaintenance;
    private string? lastReportPath;
    private bool HasActiveOperation => activeScan is not null || activeRecovery is not null ||
        activeFileAction is not null || activeHistoryDeletion is not null || activeExport is not null || activeRecycleRestore is not null;
    private readonly Dictionary<string, HashSet<long>> deletedFiles = [];
    private string? fileRowsScanId;
    private IReadOnlyList<HistoryPoint> historyPoints = [];
    private HashSet<string> comparableHistory = [];
    private ILookup<DateTime, HistoryPoint> historyByDay = Array.Empty<HistoryPoint>().ToLookup(point => point.LocalFinishedAt.Date);
    private string? calendarScope;
    private DateTime calendarMonth;
    private DateTime calendarDate;
    private bool updatingCalendarMonth;
    private FileQuery fileQuery = new();
    private bool changingFileMode;
    private StorageEntry? folder;
    private int page;
    private int selectionRevision;
    private int scopeLoadRevision;
    private int systemStorageRevision;
    private string? systemStorageScanId;
    private int fileRevision;
    private int appRevision;
    private int detailRevision;
    private int historyRevision;
    private bool updatingCalendarHistory;
    private bool updatingSnapshotPair;
    private CancellationTokenSource? snapshotComparisonCancellation;
    private bool ready;
    private bool refreshingDrives;
    private bool updatingDriveList;
    private bool selectingScope;
    private bool refreshAfterScan;
    private bool closing;
    private bool awaitingShutdown;
    private readonly DispatcherTimer driveRefresh = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer snapshotMaintenance = new() { Interval = TimeSpan.FromSeconds(3) };
    private CancellationTokenSource? snapshotMaintenanceCancellation;
    private HwndSource? windowSource;
    private bool retentionLoaded;
    private StorageUnits displayUnits;
    private bool unitsLoaded;

    internal Dashboard(StorageSession session)
    {
        this.session = session;
        store = session.Store;
        recovery = new(session);
        ApplyControlTheme(-1);
        InitializeComponent();
        LoadUpdateSettings();
        Drives.IsEnabled = FolderPicker.IsEnabled = OtherDrives.IsEnabled = RunScan.IsEnabled = false;
        Navigation.IsEnabled = ExportReport.IsEnabled = false;
        driveRefresh.Tick += RefreshDrivesOnTick;
        snapshotMaintenance.Tick += MaintainSnapshotHistory;
        ApplyTheme();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        windowSource = (HwndSource)PresentationSource.FromVisual(this);
        windowSource.AddHook(OnWindowMessage);
    }

    protected override void OnClosed(EventArgs e)
    {
        driveRefresh.Stop();
        driveRefresh.Tick -= RefreshDrivesOnTick;
        PauseSnapshotMaintenance();
        snapshotMaintenance.Tick -= MaintainSnapshotHistory;
        windowSource?.RemoveHook(OnWindowMessage);
        windowSource = null;
        base.OnClosed(e);
    }

    private IntPtr OnWindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int deviceChange = 0x0219;
        const int nodesChanged = 0x0007, arrival = 0x8000, removalComplete = 0x8004;
        if (message == deviceChange && wParam.ToInt64() is nodesChanged or arrival or removalComplete && !closing)
        {
            driveRefresh.Stop();
            driveRefresh.Start();
        }
        const int settingChange = 0x001A, themeChange = 0x031A;
        if (message is settingChange or themeChange && !closing)
            Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)ApplyTheme);
        return IntPtr.Zero;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        IndexFolder.Text = session.DataDirectory;
        Retention.ItemsSource = new[] { 5, 15, 30 };
        try
        {
            var settings = await Task.Run(() => (store.SnapshotRetention(), store.DisplayUnits()));
            if (closing) return;
            Retention.SelectedItem = settings.Item1;
            ApplyStorageUnits(settings.Item2);
            UnitsPicker.SelectedIndex = (int)settings.Item2;
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        retentionLoaded = true;
        unitsLoaded = true;
        RecoveryToolChoice.ItemsSource = Enum.GetValues<RecoveryTool>().Select(tool => new ToolChoice(tool)).ToArray();
        RecoveryToolChoice.SelectedIndex = 0;
        try { ProjectFolders.ItemsSource = await Task.Run(store.ProjectFolders); }
        catch (Exception ex) { Status.Text = ex.Message; }
        await RefreshDrives();
        if (closing) return;
        ready = true;
        Navigation.IsEnabled = true;
        SetScanning(false);
    }

    private async void RetentionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!retentionLoaded || Retention.SelectedItem is not int count) return;
        try
        {
            Retention.IsEnabled = false;
            await Task.Run(() => store.SetSnapshotRetention(count));
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { Retention.IsEnabled = true; }
    }

    private async void UnitsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!unitsLoaded || UnitsPicker.SelectedIndex < 0 || UnitsPicker.SelectedIndex == (int)displayUnits) return;
        UnitsPicker.IsEnabled = false;
        try
        {
            var units = (StorageUnits)UnitsPicker.SelectedIndex;
            await Task.Run(() => store.SetDisplayUnits(units));
            ApplyStorageUnits(units);
            var file = FileGrid.SelectedItem as StorageEntry;
            var app = Applications.SelectedItem as ApplicationTotal;
            ShowTreemap(mapContents);
            RefreshRecoveryUnits();
            await LoadScope(refreshNavigation: false);
            await Task.WhenAll(LoadFiles(selectedId: file?.Id), LoadApplications(app?.Id));
        }
        catch (Exception ex)
        {
            UnitsPicker.SelectedIndex = (int)displayUnits;
            Status.Text = $"Could not update storage units. {ex.Message}";
        }
        finally { UnitsPicker.IsEnabled = true; }
    }

    private int FilterUnitBytes => displayUnits == StorageUnits.Decimal ? 1_000_000 : 1_048_576;

    private void ApplyStorageUnits(StorageUnits units)
    {
        var previous = FilterUnitBytes;
        displayUnits = units;
        systemStorageScanId = null;
        ((ByteSizeConverter)Resources["Bytes"]).Units = units;
        ((ByteSizeConverter)Resources["SignedBytes"]).Units = units;
        if (recycledItems is not null)
        {
            UpdateRecycleBinSummary();
            RecycleBinItems.Items.Refresh();
        }
        var label = units == StorageUnits.Decimal ? "MB" : "MiB";
        MinimumLabel.Content = $"Minimum {label}";
        AutomationProperties.SetName(Minimum, $"Minimum allocated size in {label}");
        FileFilterError.Text = $"Enter a number of {label}, zero or greater.";
        if (previous != FilterUnitBytes && decimal.TryParse(Minimum.Text, out var amount) &&
            amount >= 0 && amount <= long.MaxValue / (decimal)previous)
            Minimum.Text = (amount * previous / FilterUnitBytes).ToString("0.############################", CultureInfo.CurrentCulture);
    }

    private async Task RefreshDrives()
    {
        if (closing) return;
        if (HasActiveOperation || refreshingDrives)
        {
            refreshAfterScan = true;
            return;
        }
        try
        {
            refreshingDrives = true;
            var current = scope;
            var revision = selectionRevision;
            var other = OtherDrives.IsChecked == true;
            var (drives, folderReady) = await Task.Run(() => (WindowsStorage.Drives(other),
                current is { IsVolume: false } && WindowsStorage.Describe(current.Drive.Root) is not null));
            if (closing) return;
            if (HasActiveOperation || scope != current ||
                selectionRevision != revision || other != (OtherDrives.IsChecked == true))
            {
                refreshAfterScan = true;
                return;
            }
            var choices = drives.Select(drive => new DriveChoice(drive)).ToArray();
            var selection = choices.FirstOrDefault(choice => choice.Value.Root == current?.Drive.Root);
            var fallback = selection is null && !folderReady;
            updatingDriveList = true;
            Drives.ItemsSource = choices;
            Drives.SelectedItem = fallback ? choices.FirstOrDefault() : selection;
            updatingDriveList = false;
            if (fallback)
            {
                scope = null;
                RunScan.IsEnabled = false;
                if (Drives.SelectedItem is DriveChoice choice) await SelectScope(choice.Value.Root);
                if (scope is null)
                {
                    ScopeName.Text = "Choose a folder or connect a drive.";
                    ScopeName.ToolTip = null;
                    await LoadScope();
                }
            }
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            refreshingDrives = false;
            SchedulePendingDriveRefresh();
        }
    }

    private async void RefreshDrivesOnTick(object? sender, EventArgs e)
    {
        driveRefresh.Stop();
        if (ready) await RefreshDrives();
    }

    private void SchedulePendingDriveRefresh()
    {
        if (!refreshAfterScan || HasActiveOperation || closing) return;
        refreshAfterScan = false;
        driveRefresh.Start();
    }

    private async void DriveOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (ready) await RefreshDrives();
    }

    private async void DriveChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && !updatingDriveList && Drives.SelectedItem is DriveChoice choice)
            await SelectScope(choice.Value.Root);
    }

    private async void ChooseFolder(object sender, RoutedEventArgs e)
    {
        if (!ready || closing) return;
        var dialog = new OpenFolderDialog { Title = "Choose a folder to scan", InitialDirectory = scope?.Root };
        if (dialog.ShowDialog(this) == true) await SelectScope(dialog.FolderName);
    }

    private async Task SelectScope(string root)
    {
        var revision = ++selectionRevision;
        selectingScope = true;
        RunScan.IsEnabled = false;
        UpdateRecycleControl();
        try
        {
            var selected = await Task.Run(() => WindowsStorage.GetScope(root, session.DataDirectory));
            if (revision != selectionRevision) return;
            scope = selected;
            ScopeName.Text = selected.IsVolume ? $"{selected.Root} · {selected.Drive.Format}" : selected.Root;
            ScopeName.ToolTip = selected.Root;
            await LoadScope();
            if (revision == selectionRevision)
                Status.Text = displayedScan is null ? "Run a scan to see storage in this scope." : "Showing the latest completed scan.";
        }
        catch (Exception ex)
        {
            if (revision == selectionRevision) Status.Text = ex.Message;
        }
        finally
        {
            if (revision == selectionRevision)
            {
                selectingScope = false;
                SetScanning(cancellation is not null);
            }
        }
    }

    private async Task LoadScope(bool refreshNavigation = true)
    {
        var revision = ++scopeLoadRevision;
        var current = scope;
        var result = current is null
            ? (overview: new Overview(null, null, [], [], []), history: (IReadOnlyList<HistoryPoint>)[],
                comparisons: (IReadOnlyList<string>)[], coverage: (ScopeCoverage?)null,
                comparison: (SnapshotComparison?)null, map: (TreemapContents?)null, removed: (HashSet<long>)[],
                clouds: (IReadOnlyList<CloudStorageTotal>)[])
            : await Task.Run(() =>
        {
            var overview = store.GetOverview(current.Root, null);
            var history = store.History(current.Root);
            var comparisons = store.ComparableHistory(current.Root);
            var id = overview.Scan?.Id;
            return (overview, history, comparisons, coverage: id is null ? null : store.Coverage(id),
                comparison: id is null ? null : store.Comparison(id),
                map: id is null ? null : ReadTreemap(id, 1), removed: id is null ? [] : store.DeletedFileIds(id),
                clouds: id is null ? [] : store.CloudTotals(id));
        });
        if (scope != current || revision != scopeLoadRevision) return;
        refreshNavigation |= displayedScan?.Id != result.overview.Scan?.Id;
        displayedScan = result.overview.Scan;
        var scan = displayedScan;
        displayedScanHasFileIndex = result.history.Any(point => point.Id == scan?.Id && point.ComparisonData == 1);
        if (scan is not null && result.removed.Count > 0)
        {
            if (deletedFiles.TryGetValue(scan.Id, out var deleted)) deleted.UnionWith(result.removed);
            else deletedFiles.Add(scan.Id, result.removed);
        }
        var capacity = result.coverage;
        var total = capacity?.TotalBytes ?? current?.Drive.TotalBytes ?? 0;
        var free = capacity?.FreeBytes ?? current?.Drive.FreeBytes ?? 0;
        var used = total - free;
        VolumeUsed.Text = current is null ? "—" : FormatSize(used);
        VolumeFree.Text = current is null ? "No drive selected" : $"{FormatSize(free)} free of {FormatSize(total)}";
        VolumeUsage.Value = total > 0 ? Math.Clamp(used * 100d / total, 0d, 100d) : 0d;
        VolumeUsage.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
        Indexed.Text = scan is null ? "—" : FormatSize(scan.AllocatedBytes);
        FileCount.Text = scan is null ? "Scan this scope" : $"{scan.Files:N0} files · {scan.Directories:N0} folders";
        Unknown.Text = capacity?.WholeVolume == true && scan is not null && used >= scan.AllocatedBytes
            ? FormatSize(used - scan.AllocatedBytes) : "—";
        CoverageNote.Text = scan is null ? "Available after a volume scan"
            : current?.IsVolume != true ? "Whole-volume scan required"
            : capacity?.WholeVolume != true ? "Run a fresh volume scan"
            : used < scan.AllocatedBytes ? "Volume usage changed during measurement"
            : $"{scan.Issues:N0} unreadable · {scan.ReparsePoints:N0} skipped";
        LatestGrowth.Text = result.comparison is { Limitation: null } change ? SignedBytes(change.NetAllocatedBytes) : "—";
        LastScan.Text = scan is null ? "No completed scan"
            : DateTimeOffset.TryParse(scan.FinishedAt, CultureInfo.InvariantCulture, out var finished)
                ? finished.ToLocalTime().ToString("g") : "Scan time unavailable";
        OverviewNote.Text = scan is null ? "Choose a scope, then select Scan. The scan runs with your Windows permissions."
            : !displayedScanHasFileIndex ? "Showing a historical summary. Run a fresh scan to browse files and rebuild the treemap."
            : "Unexplained usage can include protected data and filesystem overhead.";
        OverviewCoverageButton.Visibility = displayedScanHasFileIndex ? Visibility.Visible : Visibility.Collapsed;
        OverviewCoverageButton.Content = result.overview.Categories.Any(row => row.Category == VirtualDiskDiscovery.Category)
            ? "Inspect virtual _disks" : "Open _Coverage";
        CoverageSummary.Text = scan is null ? "Complete a scan to see coverage."
            : !displayedScanHasFileIndex ? $"{scan.Issues:N0} unreadable and {scan.ReparsePoints:N0} skipped entries in the historical summary. Run a fresh scan to see paths."
            : $"{scan.Issues:N0} unreadable and {scan.ReparsePoints:N0} skipped entries. This list shows up to 200 examples. " +
                $"Attribution rules {capacity?.RuleVersion ?? "unavailable for this scan"}.";
        Categories.ItemsSource = result.overview.Categories;
        TopApps.ItemsSource = result.overview.Applications.Where(app => app.Files > 0);
        displayedIssues = result.overview.Issues;
        Issues.ItemsSource = displayedIssues;
        CloudRows.ItemsSource = result.clouds;
        CloudCoverage.Visibility = result.clouds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var unmeasured = result.clouds.Sum(item => item.UnmeasuredFiles);
        CloudCoverageNote.Text = unmeasured switch
        {
            0 => "Logical size includes cloud content. Local allocation shows bytes measured on this drive.",
            1 => "Local allocation is unknown for 1 cloud file. The totals include measured bytes.",
            _ => $"Local allocation is unknown for {unmeasured:N0} cloud files. The totals include measured bytes."
        };
        ExportReport.IsEnabled = ready && !closing && displayedScanHasFileIndex && cancellation is null && !HasActiveOperation;
        if (refreshNavigation)
        {
            ++mapRevision;
            ShowTreemap(result.map);
            folder = null;
            page = 0;
        }
        UpdateSnapshotNotice();
        SetTimelineHistory(current?.Root, result.history, result.comparisons);
        await Task.WhenAll(refreshNavigation ? LoadFiles() : Task.CompletedTask,
            refreshNavigation ? LoadApplications() : Task.CompletedTask,
            LoadInvestigation(revision, result.overview.Applications, result.map?.Entries ?? [], current is null ? null : used,
                capacity?.WholeVolume == true && scan is not null && used >= scan.AllocatedBytes ? used - scan.AllocatedBytes : null),
            LoadRecoveryHistory(), CoverageTab.IsSelected ? LoadCoverageDetails(scan, displayedIssues) : Task.CompletedTask);
        if (revision != scopeLoadRevision) return;
        if (recoveryScope != scope?.Root)
        {
            recoveryScope = scope?.Root;
            ClearRecoveryPreview();
            RecoveryOutcome.Text = "";
            recoveryResult = null;
        }
        UpdateRecoveryControls();
    }

    private async void Scan(object sender, RoutedEventArgs e)
    {
        if (!ready || closing || scope is not { } selected || HasActiveOperation || selectingScope) return;
        automaticComparison?.Cancel();
        using var source = new CancellationTokenSource();
        string? savedId = null;
        cancellation = source;
        SetScanning(true);
        Status.Text = "Starting scan…";
        var task = RunAsync();
        activeScan = task;
        try { await task; }
        catch (Exception ex) { Status.Text = $"The scan could not be saved. {ex.Message}"; }
        finally
        {
            cancellation = null;
            activeScan = null;
            SetScanning(false);
            SchedulePendingDriveRefresh();
        }

        if (savedId is not null && !closing)
        {
            var comparison = ShowAutomaticComparison(savedId);
            automaticComparisons.Add(comparison);
            try { await comparison; }
            finally { automaticComparisons.Remove(comparison); }
        }

        async Task RunAsync()
        {
            var verified = await Task.Run(() => WindowsStorage.GetScope(selected.Root, session.DataDirectory));
            scope = verified;
            var previous = displayedScan;
            var progress = new Progress<ScanStatus>(scan =>
            {
                if (cancellation != source || source.IsCancellationRequested) return;
                if (scan.Status == "comparing")
                {
                    Status.Text = "Snapshot saved. Loading results.";
                }
                else if (scan.Status == "saving")
                {
                    Status.Text = scan.Message ?? "Saving the snapshot.";
                }
                else Status.Text = $"Scanning · {scan.Files:N0} files · {FormatSize(scan.AllocatedBytes)} indexed";
            });
            var result = await session.ScanAsync(verified, progress, source.Token, deferArchiving: true, deferComparison: true);
            if (result.Status == "completed")
            {
                savedId = result.Id;
                if (previous?.Root == verified.Root) deletedFiles.Remove(previous.Id);
                await LoadScope();
            }
            Status.Text = result.Status switch
            {
                "completed" when source.IsCancellationRequested => "Snapshot saved. See What changed for comparison status.",
                "completed" => $"Scan complete · {result.Files:N0} files · {result.Issues:N0} unreadable entries",
                "cancelled" => "Scan cancelled. The last completed result is still available.",
                _ => $"The scan could not finish. {result.Message}"
            };
        }
    }

    private async Task ShowAutomaticComparison(string scanId)
    {
        using var source = new CancellationTokenSource();
        automaticComparison = source;
        var readyStatus = Status.Text;
        try
        {
            if (!await Task.Run(() => store.IsComparisonPending(scanId))) return;
            if (!closing && automaticComparison == source && displayedScan?.Id == scanId && !HasActiveOperation)
            {
                Status.Text = BackgroundComparisonStatus;
                SetScanning(false);
            }
            var changed = await Task.Run(() => store.FinishPendingComparison(scanId, source.Token));
            if (changed && !closing && automaticComparison == source && displayedScan?.Id == scanId &&
                cancellation is null && activeHistoryDeletion is null)
                await LoadScope(refreshNavigation: false);
        }
        catch (Exception ex) { Trace.TraceWarning("Could not refresh the automatic comparison: {0}", ex); }
        finally
        {
            if (automaticComparison == source)
            {
                automaticComparison = null;
                if (!closing)
                {
                    if (Status.Text == BackgroundComparisonStatus) Status.Text = readyStatus;
                    if (Status.Text == "Skipping comparison. Your snapshot is saved.")
                        Status.Text = "Comparison skipped. Your snapshot is saved.";
                    if (cancellation is null) SetScanning(false);
                }
            }
        }
    }

    private void SetScanning(bool running)
    {
        var busy = running || HasActiveOperation;
        if (busy) PauseSnapshotMaintenance();
        else ScheduleSnapshotMaintenance();
        var canInteract = ready && !closing && !busy;
        Drives.IsEnabled = FolderPicker.IsEnabled = OtherDrives.IsEnabled = canInteract;
        RunScan.IsEnabled = canInteract && !selectingScope && scope is not null;
        var canSkipComparison = !busy && automaticComparison is { IsCancellationRequested: false };
        var canCancelFiles = fileActionCancellation is { IsCancellationRequested: false };
        CancelScan.IsEnabled = running || canSkipComparison || canCancelFiles;
        CancelScan.Content = canSkipComparison ? "Skip _comparison" : canCancelFiles ? "Cancel _remaining" : "_Cancel";
        ExportReport.IsEnabled = canInteract && displayedScanHasFileIndex;
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UpdateRecoveryControls();
        UpdateRecycleControl();
        UpdateRecycleBinSelection();
        UpdateSnapshotPairControls();
    }

    private void ScheduleSnapshotMaintenance()
    {
        if (closing || !ready) return;
        snapshotMaintenance.Stop();
        snapshotMaintenance.Start();
    }

    private void PauseSnapshotMaintenance()
    {
        snapshotMaintenance.Stop();
        snapshotMaintenanceCancellation?.Cancel();
    }

    private async void MaintainSnapshotHistory(object? sender, EventArgs e)
    {
        snapshotMaintenance.Stop();
        if (closing) return;
        if (HasActiveOperation || selectingScope || automaticComparisons.Count != 0 || snapshotComparisonCancellation is not null ||
            snapshotMaintenanceCancellation is not null)
        {
            ScheduleSnapshotMaintenance();
            return;
        }

        using var source = new CancellationTokenSource();
        snapshotMaintenanceCancellation = source;
        try
        {
            activeSnapshotMaintenance = Task.Run(() => store.MaintainSnapshotHistoryAsync(source.Token));
            await activeSnapshotMaintenance;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception ex) { Trace.TraceWarning("Could not tidy snapshot history while idle: {0}", ex); }
        finally
        {
            activeSnapshotMaintenance = null;
            snapshotMaintenanceCancellation = null;
        }
    }

    private void Cancel(object sender, RoutedEventArgs e)
    {
        CancelScan.IsEnabled = false;
        if (cancellation is not null)
        {
            cancellation.Cancel();
            Status.Text = "Cancelling scan.";
        }
        else if (fileActionCancellation is not null)
        {
            fileActionCancellation.Cancel();
            Status.Text = "Stopping after the current file.";
        }
        else if (automaticComparison is not null)
        {
            automaticComparison.Cancel();
            Status.Text = "Skipping comparison. Your snapshot is saved.";
        }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closing)
        {
            e.Cancel = awaitingShutdown;
            return;
        }
        closing = true;
        PauseSnapshotMaintenance();
        automaticComparison?.Cancel();
        snapshotComparisonCancellation?.Cancel();
        Task?[] operations = [activeScan, activeRecovery, activeFileAction, activeHistoryDeletion, activeExport,
            activeRecycleRestore, activeSnapshotComparison, activeSnapshotMaintenance];
        var pending = operations.OfType<Task>().Concat(automaticComparisons).Where(task => !task.IsCompleted).ToArray();
        if (pending.Length == 0) return;
        e.Cancel = true;
        awaitingShutdown = true;
        cancellation?.Cancel();
        recoveryCancellation?.Cancel();
        fileActionCancellation?.Cancel();
        try { await Task.WhenAll(pending); }
        catch (Exception) { }
        awaitingShutdown = false;
        Close();
    }

    private async void Export(object sender, RoutedEventArgs e)
    {
        if (!ready || scope is not { } selected || !displayedScanHasFileIndex || selectingScope || HasActiveOperation || closing) return;
        try
        {
            var privacy = new ReportPrivacyDialog(this);
            if (privacy.ShowDialog() != true) return;
            var lastFolder = Path.GetDirectoryName(lastReportPath);
            var dialog = new SaveFileDialog
            {
                FileName = "WindOcean-storage-report",
                Filter = "JSON report (*.json)|*.json|CSV report (*.csv)|*.csv",
                AddExtension = true,
                DefaultExt = ".json",
                OverwritePrompt = true,
                InitialDirectory = Directory.Exists(lastFolder) ? lastFolder : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Title = "Save storage report"
            };
            if (dialog.ShowDialog(this) != true) return;
            if (!dialog.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                !dialog.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a file name ending in .json or .csv.");

            await SaveReport(dialog.FileName, selected.Root, privacy.IncludePaths);
        }
        catch (Exception ex)
        {
            if (closing) return;
            var reason = ex switch
            {
                UnauthorizedAccessException => "Windows denied access to the save location. Close the report if it is open, or choose another folder or file name.",
                DirectoryNotFoundException => "The selected folder is unavailable. Choose an existing folder and try again.",
                IOException error when (error.HResult & 0xFFFF) is 32 or 33 =>
                    "Another program has the report open. Close it or choose a different file name.",
                _ => ex.Message
            };
            Status.Text = $"Report could not be saved. {reason}";
            MessageBox.Show(this, reason, "Could not export storage report", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task SaveReport(string filename, string root, bool includePaths)
    {
        var path = Path.GetFullPath(filename);
        ReportLocation.Visibility = Visibility.Collapsed;
        Status.Text = "Saving storage report…";
        activeExport = Task.Run(() => session.WriteReport(path, root, includePaths));
        SetScanning(false);
        try
        {
            await activeExport;
            lastReportPath = path;
            if (closing) return;
            Status.Text = $"Report saved to {path}";
            ReportLocation.ToolTip = path;
            ReportLocation.Visibility = Visibility.Visible;
        }
        finally
        {
            activeExport = null;
            if (!closing)
            {
                SetScanning(false);
                SchedulePendingDriveRefresh();
            }
        }
    }

    private void ShowSavedReport(object sender, RoutedEventArgs e)
    {
        if (lastReportPath is { } path) RevealPath(path, directory: false);
    }

    private async void FileModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || changingFileMode || !ReferenceEquals(e.Source, FileMode)) return;
        page = 0;
        await LoadFiles();
    }

    private async void SearchFiles(object sender, RoutedEventArgs e) =>
        await ApplyFileQuery(fileQuery with { Text = FileText.Text.Trim() });

    private async void ApplyFileFilters(object sender, RoutedEventArgs e)
    {
        decimal minimum = 0;
        if (Minimum.Text.Trim().Length != 0 &&
            (!decimal.TryParse(Minimum.Text, out minimum) || minimum < 0 || minimum > long.MaxValue / (decimal)FilterUnitBytes ||
             decimal.Ceiling(minimum * FilterUnitBytes) > long.MaxValue))
        {
            FileFilterError.Visibility = Visibility.Visible;
            Minimum.Focus();
            Minimum.SelectAll();
            return;
        }
        FileFilterError.Visibility = Visibility.Collapsed;
        FileFilterToggle.IsChecked = false;
        FileFilterToggle.Focus();
        await ApplyFileQuery(new FileQuery(FileText.Text.Trim(), Extension: Extension.Text.Trim(),
            MinimumBytes: (long)decimal.Ceiling(minimum * FilterUnitBytes),
            ModifiedBeforeTicks: Modified.SelectedDate?.ToUniversalTime().Ticks, Owner: OwnerFilter.Text.Trim(), Location: Location.Text.Trim()));
    }

    private async Task ApplyFileQuery(FileQuery query)
    {
        fileQuery = query;
        page = 0;
        if (FileMode.SelectedIndex == 0) SelectFileMode(1);
        await LoadFiles();
    }

    private void SelectFileMode(int index)
    {
        changingFileMode = true;
        try { FileMode.SelectedIndex = index; }
        finally { changingFileMode = false; }
    }

    private async void ClearFilters(object sender, RoutedEventArgs e)
    {
        FileText.Clear();
        Extension.Clear();
        Minimum.Clear();
        OwnerFilter.Clear();
        Location.Clear();
        Modified.SelectedDate = null;
        FileFilterError.Visibility = Visibility.Collapsed;
        fileQuery = new();
        page = 0;
        FileText.Focus();
        await LoadFiles();
    }

    private void UpdateFileFilterState()
    {
        var filters = new List<string>();
        if (!string.IsNullOrEmpty(fileQuery.Extension)) filters.Add($".{fileQuery.Extension.TrimStart('.')}");
        if (fileQuery.MinimumBytes > 0) filters.Add($"At least {FormatSize(fileQuery.MinimumBytes)}");
        if (fileQuery.ModifiedBeforeTicks is { } ticks)
            filters.Add($"Modified before {new DateTime(ticks, DateTimeKind.Utc).ToLocalTime():d}");
        if (!string.IsNullOrEmpty(fileQuery.Owner)) filters.Add($"Owner {fileQuery.Owner}");
        if (!string.IsNullOrEmpty(fileQuery.Location)) filters.Add($"Under {fileQuery.Location}");
        FileFilterToggle.Content = filters.Count == 0 ? "Filters" : $"Filters ({filters.Count})";
        System.Windows.Automation.AutomationProperties.SetName(FileFilterToggle,
            filters.Count == 0 ? "Advanced file filters" : $"Advanced file filters, {filters.Count} selected");
        if (!string.IsNullOrEmpty(fileQuery.Text)) filters.Insert(0, $"Search: {fileQuery.Text}");
        FileFilterState.Visibility = filters.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        FileFilterSummary.Text = (FileMode.SelectedIndex == 0 ? "Saved search · " : "") + string.Join(" · ", filters);
    }

    private async Task LoadFiles(long? folderId = null, long? selectedId = null)
    {
        var revision = ++fileRevision;
        fileRowsScanId = null;
        UpdateRecycleControl();
        UpdateFileFilterState();
        if (displayedScan is not { } scan || !displayedScanHasFileIndex)
        {
            FileGrid.ItemsSource = null;
            UpFolder.IsEnabled = NextPage.IsEnabled = PreviousPage.IsEnabled = false;
            PageNote.Text = "";
            Breadcrumb.Text = displayedScan is null ? "Complete a scan to browse this scope."
                : "Run a fresh scan to browse files in this scope.";
            return;
        }
        try
        {
            var mode = FileMode.SelectedIndex;
            var id = folderId ?? folder?.Id ?? 1;
            var offset = page * PageSize;
            IReadOnlyList<StorageEntry> rows;
            bool hasNext;
            if (mode == 0)
            {
                var directory = await Task.Run(() => store.Directory(scan.Id, id, PageSize, offset, selectedId));
                if (revision != fileRevision) return;
                folder = directory?.Directory;
                Breadcrumb.Text = folder?.Path ?? scan.Root;
                rows = directory?.Entries ?? [];
                offset = directory?.Offset ?? offset;
                page = offset / PageSize;
                hasNext = directory?.Total > offset + rows.Count;
            }
            else
            {
                var filter = fileQuery with
                {
                    Mode = mode switch
                    {
                        2 => "hidden",
                        3 => "system",
                        4 => "developer",
                        5 => "cache",
                        6 => "cloud",
                        _ => "all"
                    }
                };
                var matches = await Task.Run(() => store.Search(scan.Id, filter, PageSize + 1, offset));
                if (revision != fileRevision) return;
                Breadcrumb.Text = scan.Root;
                hasNext = matches.Count > PageSize;
                rows = matches.Take(PageSize).ToArray();
            }
            var indexedCount = rows.Count;
            if (deletedFiles.TryGetValue(scan.Id, out var removed))
                rows = rows.Where(row => !removed.Contains(row.Id)).ToArray();
            FileGrid.ItemsSource = rows;
            fileRowsScanId = scan.Id;
            if (selectedId is not null && rows.FirstOrDefault(row => row.Id == selectedId) is { } selected)
            {
                FileGrid.SelectedItem = selected;
                FileGrid.ScrollIntoView(selected);
            }
            UpFolder.IsEnabled = mode == 0 && folder?.ParentId > 0;
            NextPage.IsEnabled = hasNext;
            PreviousPage.IsEnabled = page > 0;
            PageNote.Text = rows.Count != indexedCount ? $"{rows.Count:N0} remaining on this page"
                : rows.Count == 0 ? "No matching entries" : $"Showing {offset + 1:N0}–{offset + rows.Count:N0}";
            UpdateRecycleControl();
        }
        catch (Exception ex) { if (revision == fileRevision) Status.Text = ex.Message; }
    }

    private async void GoUp(object sender, RoutedEventArgs e)
    {
        if (folder?.ParentId is > 0 and var parent) await BrowseFolder(parent);
    }

    private async void GoRoot(object sender, RoutedEventArgs e) => await BrowseFolder(1);

    private async void PageBack(object sender, RoutedEventArgs e)
    {
        if (page > 0) page--;
        await LoadFiles();
    }

    private async void PageForward(object sender, RoutedEventArgs e)
    {
        page++;
        await LoadFiles();
    }

    private async Task BrowseFolder(long id, long? selected = null)
    {
        Navigation.SelectedItem = FilesTab;
        SelectFileMode(0);
        page = 0;
        await LoadFiles(id, selected);
    }

    private async void OpenFileRow(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject element && FindRow(element)) await InspectFileRow();
    }

    private async void OpenFileKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await InspectFileRow();
    }

    private async Task InspectFileRow()
    {
        if (FileGrid.SelectedItem is StorageEntry entry)
        {
            if (entry.Kind == "directory") await BrowseFolder(entry.Id);
            else Reveal(entry);
        }
    }

    private void RevealSelected(object sender, RoutedEventArgs e) => Reveal(FileGrid.SelectedItem as StorageEntry ?? folder);

    private void FileSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateRecycleControl();

    private void UpdateRecycleControl()
    {
        if (RecycleFileButton is null) return;
        var file = FileGrid?.SelectedItem as StorageEntry;
        RevealFileButton.IsEnabled = fileRowsScanId is not null && (file is not null || FileMode.SelectedIndex == 0 && folder is not null);
        RecycleFileButton.IsEnabled = ready && !closing && !selectingScope && cancellation is null &&
            !HasActiveOperation && displayedScan is { } scan && scan.Root == scope?.Root && scan.Id == fileRowsScanId &&
            FileGrid!.SelectedItems.OfType<StorageEntry>().Any(entry => WindowsStorage.CanRecycleScannedFile(entry) &&
                !(deletedFiles.TryGetValue(scan.Id, out var deleted) && deleted.Contains(entry.Id)));
        RecycleFileButton.ToolTip = RecycleFileButton.IsEnabled ? "Review the selected files before recycling them."
            : "Select an eligible file. System, read-only, linked and offline files are excluded.";
    }

    private async void RecycleSelectedFile(object sender, RoutedEventArgs e)
    {
        if (!RecycleFileButton.IsEnabled || scope is not { } selected || displayedScan is not { } scan) return;
        var files = FileGrid.SelectedItems.OfType<StorageEntry>().ToArray();
        var alreadyMoved = deletedFiles.TryGetValue(scan.Id, out var deleted) ? deleted.ToHashSet() : [];

        Status.Text = "Checking which files can be recycled.";
        using var source = new CancellationTokenSource();
        var task = ReviewAndMove();
        activeFileAction = task;
        SetScanning(false);
        try { await task; }
        catch (Exception ex) { Status.Text = $"Could not complete the Recycle Bin action. {ex.Message}"; }
        finally
        {
            activeFileAction = null;
            fileActionCancellation = null;
            SetScanning(false);
            SchedulePendingDriveRefresh();
        }

        async Task ReviewAndMove()
        {
            var review = await Task.Run(() => files.Select(Preview).ToArray());
            if (!StillSelected()) return;
            if (new RecycleFileDialog(this, review, displayUnits).ShowDialog() != true)
            {
                Status.Text = review.Any(item => item.Restriction is null) ? "Move to Recycle Bin cancelled."
                    : "The selected items are unavailable for recycling.";
                return;
            }
            if (!StillSelected()) return;

            var results = new List<RecycleReviewItem>(review.Length);
            fileActionCancellation = source;
            SetScanning(false);
            foreach (var item in review)
            {
                RecycleResult result;
                if (item.Restriction is { } reason) result = new(RecycleOutcome.Skipped, reason);
                else if (source.IsCancellationRequested || closing) result = new(RecycleOutcome.Cancelled);
                else
                {
                    Status.Text = $"Moving {item.File.Name} to the Recycle Bin.";
                    try { result = await WindowsRecycleBin.MoveAsync(selected, item.File, session.DataDirectory); }
                    catch (Exception ex) { result = new(RecycleOutcome.Failed, ex.Message); }
                    if (result.Outcome == RecycleOutcome.Cancelled) source.Cancel();
                }
                results.Add(item with { Result = result });
            }
            fileActionCancellation = null;
            SetScanning(false);

            var moved = results.Where(item => item.Result?.Outcome == RecycleOutcome.Moved).Select(item => item.File.Id).ToArray();
            var skipped = results.Count(item => item.Result?.Outcome == RecycleOutcome.Skipped);
            var cancelled = results.Count(item => item.Result?.Outcome == RecycleOutcome.Cancelled);
            var failed = results.Count(item => item.Result?.Outcome == RecycleOutcome.Failed);
            Status.Text = $"{moved.Length:N0} moved to Recycle Bin · {skipped:N0} skipped · {cancelled:N0} cancelled · {failed:N0} failed";
            if (moved.Length > 0)
            {
                if (!deletedFiles.TryGetValue(scan.Id, out var movedIds)) deletedFiles.Add(scan.Id, movedIds = []);
                movedIds.UnionWith(moved);
                UpdateSnapshotNotice();
                try
                {
                    await Task.Run(() => store.RecordDeletedFiles(scan.Id, moved));
                    if (!closing) await LoadFiles();
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning("Could not refresh the index after recycling files: {0}", ex);
                    Status.Text += ". Scan again to refresh the file list.";
                }
            }
            if (!closing) new RecycleFileDialog(this, results, displayUnits, showResults: true).ShowDialog();
        }

        RecycleReviewItem Preview(StorageEntry file)
        {
            if (alreadyMoved.Contains(file.Id)) return new(file, "Already moved from this snapshot.");
            if (file.Kind != "file") return new(file, "Only individual files are eligible.");
            try
            {
                WindowsStorage.ValidateRecycleTarget(selected, file, session.DataDirectory);
                return new(file, Restriction: null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(file, ex.Message); }
        }

        bool StillSelected() => !closing && scope == selected && displayedScan?.Id == scan.Id && fileRowsScanId == scan.Id &&
            files.SequenceEqual(FileGrid.SelectedItems.OfType<StorageEntry>());
    }

    private void UpdateSnapshotNotice() => SnapshotNotice.Visibility = displayedScan is { } scan && deletedFiles.ContainsKey(scan.Id)
        ? Visibility.Visible : Visibility.Collapsed;

    private async void FindApplication(object sender, RoutedEventArgs e) => await LoadApplications();
    private async void AppSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await LoadApplications();
    }

    private async Task LoadApplications(string? highlight = null)
    {
        var revision = ++appRevision;
        var query = AppSearch.Text;
        try
        {
            var apps = displayedScan is { } scan ? await Task.Run(() => store.Applications(scan.Id, 250, query: query, measuredOnly: true)) : [];
            if (revision != appRevision) return;
            Applications.ItemsSource = apps;
            Applications.SelectedItem = apps.FirstOrDefault(app => app.Id == highlight) ?? apps.FirstOrDefault();
            if (Applications.SelectedItem is null) ShowApp(null);
        }
        catch (Exception ex) { if (revision == appRevision) Status.Text = ex.Message; }
    }

    private async void InspectTopApp(object sender, RoutedEventArgs e)
    {
        if (e is KeyEventArgs key && key.Key != Key.Enter) return;
        if (TopApps.SelectedItem is not ApplicationTotal app) return;
        e.Handled = true;
        Navigation.SelectedItem = AppsTab;
        AppSearch.Text = "";
        await LoadApplications(app.Id);
    }

    private async void ApplicationChanged(object sender, SelectionChangedEventArgs e)
    {
        var revision = ++detailRevision;
        if (displayedScan is not { } scan || Applications.SelectedItem is not ApplicationTotal app)
        {
            if (ready) ShowApp(null);
            return;
        }
        try
        {
            var detail = await Task.Run(() => store.Application(scan.Id, app.Id));
            if (revision == detailRevision) ShowApp(detail);
        }
        catch (Exception ex) { if (revision == detailRevision) Status.Text = ex.Message; }
    }

    private void ShowApp(AppDetails? detail)
    {
        AppTitle.Text = detail?.Application.Name ?? "Application storage";
        AppSource.Text = detail is not null
            ? $"{FormatSize(detail.Application.AllocatedBytes)} allocated · {FormatSize(detail.LogicalBytes)} logical · {detail.Application.Source}"
            : ApplicationStorageEmptyText();
        Components.ItemsSource = detail?.Components;
        AppFiles.ItemsSource = detail?.Entries;
        string? description = detail?.Application.Id switch
        {
            "nvidia" => "Driver downloads are saved installer packages. Games and graphics apps can rebuild shader caches as needed.",
            "hf" => "The Hub cache holds downloaded repository files. Incomplete downloads are listed separately.",
            "ollama" => "The model library includes local model files and supporting data. Incomplete downloads are listed separately.",
            "lmstudio" or "comfyui" => "Model files are kept in the local library. Library data can also include supporting files.",
            "android-sdk" => "Virtual devices can contain app data and settings. SDK components include tools and system images.",
            _ => null
        };
        StorageTypeInfo.Text = description ?? "";
        StorageTypeInfo.Visibility = description is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private string ApplicationStorageEmptyText()
    {
        if (displayedScan is null) return "Scan a drive or folder to see application storage.";
        if (!displayedScanHasFileIndex) return "Run a fresh scan to inspect application storage for this location.";
        if (Applications.Items.Count > 0) return "Choose an application to see what takes up space.";
        return string.IsNullOrWhiteSpace(AppSearch.Text)
            ? "No application storage was identified in this scan."
            : "No applications or storage types match your search.";
    }

    private void RevealAppFile(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject element && FindRow(element)) Reveal(AppFiles.SelectedItem as StorageEntry);
    }

    private static bool FindRow(DependencyObject element)
    {
        for (var node = element; node is Visual; node = VisualTreeHelper.GetParent(node))
            if (node is DataGridRow) return true;
        return false;
    }

    private void Reveal(StorageEntry? entry, bool verifyExists = true)
    {
        if (entry is null) return;
        RevealPath(entry.Path, entry.Kind == "directory", verifyExists);
    }

    private void RevealPath(string path, bool directory, bool verifyExists = true)
    {
        try
        {
            if (verifyExists && !(directory ? Directory.Exists(path) : File.Exists(path)))
                throw new IOException("This path is no longer available.");
            if (!directory)
            {
                WindowsStorage.SelectInExplorer(path);
                return;
            }
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "explorer.exe"))
            { UseShellExecute = false };
            start.ArgumentList.Add(path);
            using var process = Process.Start(start);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private static DateTime MonthStart(DateTime date) => new(date.Year, date.Month, 1);
    private static string ScanCount(int count) => count == 1 ? "1 scan" : $"{count:N0} scans";
    private DateTime LastCalendarDate
    {
        get
        {
            var today = DateTime.Today;
            var latest = historyPoints.LastOrDefault()?.LocalFinishedAt.Date ?? today;
            return latest > today ? latest : today;
        }
    }
    private DateTime FirstCalendarDate => historyPoints.Count == 0 ? MonthStart(DateTime.Today) :
        MonthStart(historyPoints[0].LocalFinishedAt);

    private sealed record CalendarMonthChoice(DateTime Month)
    {
        public string Label => Month.ToString("Y");
    }

    private sealed record CalendarDay(DateTime Date, int Count, bool IsToday, bool IsSelected)
    {
        public string Number => Date.Day.ToString();
        public bool HasScans => Count > 0;
        public string CountLabel => HasScans ? ScanCount(Count) : "";
        public string MarkerCount => Count > 1 ? Count.ToString() : "";
    }

    internal void SetTimelineHistory(string? root, IReadOnlyList<HistoryPoint> points, IReadOnlyList<string> comparisons)
    {
        var newScope = !string.Equals(calendarScope, root, StringComparison.OrdinalIgnoreCase);
        var previousLatest = historyPoints.LastOrDefault();
        var selection = History.SelectedItem as HistoryPoint;
        var latest = points.LastOrDefault();
        var followLatest = latest?.Id != previousLatest?.Id && selection?.Id == previousLatest?.Id &&
            (previousLatest is null || calendarDate == previousLatest.LocalFinishedAt.Date);
        calendarScope = root;
        historyPoints = points;
        comparableHistory = comparisons.ToHashSet(StringComparer.Ordinal);
        historyByDay = points.Reverse().ToLookup(point => point.LocalFinishedAt.Date);
        var defaultDate = latest?.LocalFinishedAt.Date ?? DateTime.Today;
        var preserveSelection = !newScope && !followLatest &&
            calendarDate >= FirstCalendarDate && calendarDate <= LastCalendarDate;
        SelectCalendarDate(preserveSelection ? calendarDate : defaultDate, preserveSelection ? selection?.Id : null);
        TimelineTrend.Visibility = points.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
        DrawHistory();
    }

    private void SelectCalendarDate(DateTime date, string? scanId = null, bool focusDay = false)
    {
        var month = MonthStart(date);
        calendarDate = date;
        calendarMonth = month;
        var dates = CultureInfo.CurrentCulture.DateTimeFormat;
        var firstAvailableDate = FirstCalendarDate;
        var lastAvailableDate = LastCalendarDate;
        if (CalendarDays.Children.Count == 0)
        {
            for (var column = 0; column < 7; column++)
            {
                var weekday = (DayOfWeek)(((int)dates.FirstDayOfWeek + column) % 7);
                var label = new TextBlock
                {
                    Text = dates.GetAbbreviatedDayName(weekday),
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                CalendarWeekdays.Children.Add(label);
            }
            for (var index = 0; index < 42; index++)
            {
                var button = new Button { Style = (Style)CalendarDays.FindResource("CalendarDayButton") };
                button.Click += CalendarDayClicked;
                CalendarDays.Children.Add(button);
            }
        }

        var monthChoices = historyByDay.Select(day => MonthStart(day.Key)).Append(MonthStart(lastAvailableDate))
            .Append(calendarMonth).Distinct().OrderDescending().Select(value => new CalendarMonthChoice(value)).ToArray();
        updatingCalendarMonth = true;
        if (CalendarMonthPicker.ItemsSource is not CalendarMonthChoice[] choices || !choices.SequenceEqual(monthChoices))
            CalendarMonthPicker.ItemsSource = monthChoices;
        if (CalendarMonthPicker.SelectedItem is not CalendarMonthChoice choice || choice.Month != month)
            CalendarMonthPicker.SelectedItem = ((CalendarMonthChoice[])CalendarMonthPicker.ItemsSource).First(value => value.Month == month);
        updatingCalendarMonth = false;
        PreviousMonthButton.IsEnabled = month > firstAvailableDate;
        NextMonthButton.IsEnabled = month < MonthStart(lastAvailableDate);
        LatestScanButton.IsEnabled = historyPoints.Count > 0;

        var firstDayOffset = (7 + (int)month.DayOfWeek - (int)dates.FirstDayOfWeek) % 7;
        var first = month.AddDays(-firstDayOffset);
        var daysInMonth = DateTime.DaysInMonth(month.Year, month.Month);
        CalendarDays.Rows = (firstDayOffset + daysInMonth + 6) / 7;
        var today = DateTime.Today;
        var monthScans = 0;
        Button? selectedButton = null;
        for (var index = 0; index < CalendarDays.Children.Count; index++)
        {
            var value = first.AddDays(index);
            var inMonth = index >= firstDayOffset && index < firstDayOffset + daysInMonth;
            var day = new CalendarDay(value, inMonth ? historyByDay[value].Count() : 0, value == today, value == date);
            var button = (Button)CalendarDays.Children[index];
            button.Content = day;
            button.Visibility = inMonth ? Visibility.Visible :
                index < CalendarDays.Rows * 7 ? Visibility.Hidden : Visibility.Collapsed;
            button.IsEnabled = inMonth && value >= firstAvailableDate && value <= lastAvailableDate;
            button.IsTabStop = day.IsSelected;
            var name = $"{value:D}, {(day.HasScans ? day.CountLabel : "no scans")}";
            AutomationProperties.SetName(button, name);
            AutomationProperties.SetItemStatus(button, day.IsSelected ? "Selected date" : day.IsToday ? "Today" : "");
            monthScans += day.Count;
            if (day.IsSelected) selectedButton = button;
        }
        CalendarMonthSummary.Text = monthScans > 0 ? $"{ScanCount(monthScans)} this month" : "No scans this month";
        var dayScans = historyByDay[date].ToArray();
        CalendarSelectedDate.Text = date.ToString("D");
        CalendarDaySummary.Text = dayScans.Length > 0 ? $"{ScanCount(dayScans.Length)} completed" : "No scans completed";
        var hasScans = dayScans.Length > 0;
        TimelineDayList.Visibility = hasScans ? Visibility.Visible : Visibility.Collapsed;
        TimelineDayEmpty.Visibility = hasScans ? Visibility.Collapsed : Visibility.Visible;
        TimelineEmptyMessage.Text = calendarScope is null ? "Choose a drive or folder to see its scan history." :
            historyPoints.Count == 0 ? "Complete a scan to start tracking this drive or folder." :
            "Choose a marked date to see its saved scans.";
        updatingCalendarHistory = true;
        History.ItemsSource = dayScans;
        History.SelectedItem = dayScans.FirstOrDefault(point => point.Id == scanId) ?? dayScans.FirstOrDefault();
        updatingCalendarHistory = false;
        _ = RefreshTimelineReport();
        if (focusDay) selectedButton?.Focus();
    }

    private void CalendarDayClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Content: CalendarDay day } && day.Date != calendarDate)
            SelectCalendarDate(day.Date, focusDay: true);
    }

    private void PreviousCalendarMonth(object sender, RoutedEventArgs e) => ShowCalendarMonth(calendarMonth.AddMonths(-1));
    private void NextCalendarMonth(object sender, RoutedEventArgs e) => ShowCalendarMonth(calendarMonth.AddMonths(1));

    private void CalendarMonthChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingCalendarMonth && CalendarMonthPicker.SelectedItem is CalendarMonthChoice choice)
            ShowCalendarMonth(choice.Month);
    }

    private void ShowCalendarMonth(DateTime month, bool focusDay = false)
    {
        if (month < FirstCalendarDate || month > MonthStart(LastCalendarDate) || month == calendarMonth) return;
        var latest = historyByDay.Where(day => MonthStart(day.Key) == month).MaxBy(day => day.Key)?.Key;
        SelectCalendarDate(latest ?? (month == MonthStart(DateTime.Today) ? DateTime.Today : month), focusDay: focusDay);
    }

    private void ShowLatestCalendarScan(object sender, RoutedEventArgs e)
    {
        if (historyPoints.LastOrDefault() is { } latest) SelectCalendarDate(latest.LocalFinishedAt.Date, latest.Id);
    }

    private void CalendarKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is not Button { Content: CalendarDay day }) return;
        if (e.Key is Key.PageUp or Key.PageDown)
        {
            ShowCalendarMonth(calendarMonth.AddMonths(e.Key == Key.PageUp ? -1 : 1), focusDay: true);
            e.Handled = true;
            return;
        }
        var delta = e.Key switch { Key.Left => -1, Key.Right => 1, Key.Up => -7, Key.Down => 7, _ => 0 };
        if (delta == 0) return;
        var date = day.Date.AddDays(delta);
        if (date >= FirstCalendarDate && date <= LastCalendarDate) SelectCalendarDate(date, focusDay: true);
        e.Handled = true;
    }

    private sealed record SnapshotChoice(HistoryPoint Point, int Position)
    {
        public string Label => $"{Point.LocalFinishedAt:G}" + (Point.ComparisonData == 0 ? " · Summary only" : "");
    }

    private bool CanManageScanHistory => !closing && !selectingScope && !HasActiveOperation &&
        cancellation is null && snapshotComparisonCancellation is null && scope is { } current &&
        string.Equals(calendarScope, current.Root, StringComparison.OrdinalIgnoreCase);

    private void UpdateHistoryControls()
    {
        if (ClearScanHistoryButton is null || DeleteSavedScanButton is null) return;
        var available = CanManageScanHistory;
        ClearScanHistoryButton.IsEnabled = available && historyPoints.Count > 0;
        DeleteSavedScanButton.IsEnabled = available && History.SelectedItem is HistoryPoint;
    }

    private async void DeleteSavedScan(object sender, RoutedEventArgs e)
    {
        if (CanManageScanHistory && History.SelectedItem is HistoryPoint selected)
            await DeleteScanHistory(selected);
    }

    private async void ClearScanHistory(object sender, RoutedEventArgs e) => await DeleteScanHistory(null);

    private async Task DeleteScanHistory(HistoryPoint? selected)
    {
        if (!CanManageScanHistory || scope is not { } current) return;
        var scanIds = selected is null ? historyPoints.Select(point => point.Id).ToArray() : [selected.Id];
        if (scanIds.Length == 0) return;
        var needsFreshScan = displayedScanHasFileIndex && displayedScan is { } scan && scanIds.Contains(scan.Id);
        var confirmation = new ScanHistoryDialog(this, current.Root, scanIds.Length, selected, needsFreshScan);
        if (confirmation.ShowDialog() != true || !CanManageScanHistory || scope != current) return;

        PauseSnapshotMaintenance();
        var task = Task.Run(() => store.DeleteSnapshots(current.Root, scanIds));
        activeHistoryDeletion = task;
        ++historyRevision;
        ClearSnapshotResult();
        ComparisonNote.Text = "Removing saved scan history.";
        SetScanning(false);
        Status.Text = "Removing saved scan history.";
        try
        {
            var removed = await task;
            foreach (var id in removed) deletedFiles.Remove(id);
            var message = removed.Count == 0 ? "The selected scan history was already removed."
                : $"Removed {ScanCount(removed.Count)} from history.";
            try
            {
                await LoadScope(refreshNavigation: false);
                Status.Text = message;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Could not refresh the scan history after removing scans: {0}", ex);
                Status.Text = $"{message} The displayed results could not be refreshed. {ex.Message}";
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Could not remove saved scans: {0}", ex);
            await RefreshTimelineReport();
            Status.Text = $"Could not remove saved scan history. {ex.Message}";
        }
        finally
        {
            activeHistoryDeletion = null;
            SetScanning(false);
            SchedulePendingDriveRefresh();
        }
    }

    private void ClearSnapshotResult()
    {
        TimelineComparisonDetails.Visibility = Visibility.Collapsed;
        Growth.ItemsSource = Changes.ItemsSource = null;
    }

    private void SetSnapshotPair(HistoryPoint? point)
    {
        snapshotComparisonCancellation?.Cancel();
        var choices = historyPoints.Select((scan, position) => new SnapshotChoice(scan, position)).Reverse().ToArray();
        var later = choices.FirstOrDefault(choice => choice.Point.Id == point?.Id) ?? choices.FirstOrDefault();
        var earlier = choices.FirstOrDefault(choice => choice.Position == later?.Position - 1);
        updatingSnapshotPair = true;
        EarlierSnapshotPicker.ItemsSource = LaterSnapshotPicker.ItemsSource = choices;
        EarlierSnapshotPicker.SelectedItem = earlier;
        LaterSnapshotPicker.SelectedItem = later;
        updatingSnapshotPair = false;
        SnapshotPairControls.Visibility = choices.Length >= 2 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSnapshotPairControls();
    }

    private void UpdateSnapshotPairControls()
    {
        if (CompareSnapshotsButton is null) return;
        var busy = snapshotComparisonCancellation is not null;
        var enabled = !busy && activeHistoryDeletion is null && !selectingScope && !closing;
        EarlierSnapshotPicker.IsEnabled = LaterSnapshotPicker.IsEnabled = enabled;
        CompareSnapshotsButton.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        CancelSnapshotComparisonButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelSnapshotComparisonButton.IsEnabled = busy && snapshotComparisonCancellation?.IsCancellationRequested == false;
        CompareSnapshotsButton.IsEnabled = enabled && EarlierSnapshotPicker.SelectedItem is SnapshotChoice earlier &&
            LaterSnapshotPicker.SelectedItem is SnapshotChoice later && earlier.Position < later.Position;
        UpdateHistoryControls();
    }

    private void SnapshotPairChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingSnapshotPair || EarlierSnapshotPicker is null || LaterSnapshotPicker is null) return;
        ++historyRevision;
        ClearSnapshotResult();
        UpdateSnapshotPairControls();
        ComparisonNote.Text = EarlierSnapshotPicker.SelectedItem is SnapshotChoice earlier &&
            LaterSnapshotPicker.SelectedItem is SnapshotChoice later && earlier.Position >= later.Position
            ? "Choose two different scans in chronological order."
            : "Choose an earlier and a later scan, then select Compare.";
    }

    private async void CompareSelectedSnapshots(object sender, RoutedEventArgs e)
    {
        if (!CompareSnapshotsButton.IsEnabled || EarlierSnapshotPicker.SelectedItem is not SnapshotChoice earlier ||
            LaterSnapshotPicker.SelectedItem is not SnapshotChoice later || earlier.Position >= later.Position) return;
        PauseSnapshotMaintenance();
        using var source = new CancellationTokenSource();
        snapshotComparisonCancellation = source;
        var revision = ++historyRevision;
        ClearSnapshotResult();
        UpdateSnapshotPairControls();
        var period = $"{earlier.Point.LocalFinishedAt:G} to {later.Point.LocalFinishedAt:G}";
        ComparisonNote.Text = $"Comparing {period}.";
        try
        {
            var comparison = Task.Run(() => store.CompareSnapshots(earlier.Point.Id, later.Point.Id, source.Token));
            activeSnapshotComparison = comparison;
            var result = await comparison;
            if (!closing && revision == historyRevision)
            {
                if (source.IsCancellationRequested) ComparisonNote.Text = "Comparison cancelled.";
                else ShowSnapshotResult(result.Comparison, result.Growth, result.Paths, $"Compared {period}. ");
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            if (!closing && revision == historyRevision) ComparisonNote.Text = "Comparison cancelled.";
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Could not compare the selected snapshots: {0}", ex);
            if (!closing && revision == historyRevision) ComparisonNote.Text = "The selected scans could not be compared.";
        }
        finally
        {
            activeSnapshotComparison = null;
            snapshotComparisonCancellation = null;
            if (!closing) UpdateSnapshotPairControls();
            ScheduleSnapshotMaintenance();
        }
    }

    private void CancelSnapshotComparison(object sender, RoutedEventArgs e)
    {
        snapshotComparisonCancellation?.Cancel();
        UpdateSnapshotPairControls();
        ComparisonNote.Text = "Cancelling comparison.";
    }

    private void HistoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingCalendarHistory) _ = RefreshTimelineReport();
    }

    private async Task RefreshTimelineReport()
    {
        var revision = ++historyRevision;
        ClearSnapshotResult();
        var point = History.SelectedItem as HistoryPoint;
        TimelineReport.Visibility = point is null ? Visibility.Collapsed : Visibility.Visible;
        TimelineComparison.Visibility = historyPoints.Count >= 2 || point is not null ? Visibility.Visible : Visibility.Collapsed;
        SetSnapshotPair(point);
        if (point is null)
        {
            ComparisonNote.Text = "Choose an earlier and a later scan, then select Compare.";
            return;
        }
        TimelineReportHeading.Text = $"Scan at {point.LocalFinishedTime}";
        TimelineIndexed.Text = FormatSize(point.IndexedBytes);
        TimelineFree.Text = point.TotalBytes > 0 ? FormatSize(point.FreeBytes) : "Unavailable";
        var facts = $"{point.Files:N0} files · {point.Directories:N0} folders";
        if (point.Issues > 0) facts += $" · {point.Issues:N0} unreadable";
        if (point.ReparsePoints > 0) facts += $" · {point.ReparsePoints:N0} skipped";
        if (DateTimeOffset.TryParse(point.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
        {
            var duration = point.LocalFinishedAt.ToUniversalTime() - start.UtcDateTime;
            if (duration >= TimeSpan.Zero)
                facts += $" · {TimeSpan.FromSeconds(Math.Floor(duration.TotalSeconds)):g} elapsed";
        }
        TimelineScanFacts.Text = facts;
        ComparisonNote.Text = "Loading saved comparison…";
        try
        {
            var result = await Task.Run(() =>
            {
                var comparison = store.Comparison(point.Id);
                return comparison is { Limitation: null } ?
                    (comparison, growth: store.Growth(point.Id), changes: store.Changes(point.Id)) :
                    (comparison, growth: (IReadOnlyList<GrowthTotal>)[], changes: (IReadOnlyList<SnapshotChange>)[]);
            });
            if (closing || revision != historyRevision) return;
            var previous = historyPoints.FirstOrDefault(scan => scan.Id == result.comparison?.PreviousId);
            if (result.comparison is { } saved && (EarlierSnapshotPicker.SelectedItem as SnapshotChoice)?.Point.Id != saved.PreviousId)
            {
                updatingSnapshotPair = true;
                EarlierSnapshotPicker.SelectedItem = EarlierSnapshotPicker.Items.OfType<SnapshotChoice>()
                    .FirstOrDefault(choice => choice.Point.Id == saved.PreviousId);
                updatingSnapshotPair = false;
                UpdateSnapshotPairControls();
            }
            var prefix = previous is null ? "" : $"Compared with {previous.LocalFinishedAt:g}. ";
            ShowSnapshotResult(result.comparison, result.growth, result.changes, prefix);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Could not read the saved timeline comparison: {0}", ex);
            if (revision == historyRevision) ComparisonNote.Text = "The saved comparison could not be loaded.";
        }
    }

    private void ShowSnapshotResult(SnapshotComparison? comparison, IReadOnlyList<GrowthTotal> growth,
        IReadOnlyList<SnapshotChange> paths, string prefix)
    {
        ComparisonNote.Text = comparison switch
        {
            null => "No comparison was saved for this scan.",
            { Limitation: { } limitation } => limitation,
            var result => prefix + $"{SignedBytes(result.NetAllocatedBytes)} indexed allocation · " +
                $"{result.Added:N0} added · {result.Removed:N0} removed · {result.Resized:N0} resized · " +
                $"{result.Renamed:N0} renamed" + (paths.Count >= 200 ? " · showing up to 200 paths" : "")
        };
        Growth.ItemsSource = growth;
        Changes.ItemsSource = paths;
        TimelineComparisonDetails.Visibility = growth.Count > 0 || paths.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DrawHistory(object sender, SizeChangedEventArgs e) => DrawHistory();
    private void DrawHistory()
    {
        HistoryPlot.Children.Clear();
        if (historyPoints.Count == 0 || HistoryPlot.ActualWidth < 18 || HistoryPlot.ActualHeight < 18) return;
        var top = Math.Max(1, historyPoints.Max(point => point.IndexedBytes));
        var brush = (Brush)FindResource("AccentBrush");
        var width = HistoryPlot.ActualWidth - 16;
        var height = HistoryPlot.ActualHeight - 16;
        var previous = new Point();
        for (var i = 0; i < historyPoints.Count; i++)
        {
            var row = historyPoints[i];
            var x = 8 + width * i / Math.Max(1, historyPoints.Count - 1);
            var y = 8 + height * (1 - (double)row.IndexedBytes / top);
            if (i > 0 && comparableHistory.Contains(row.Id))
                HistoryPlot.Children.Add(new Line { X1 = previous.X, Y1 = previous.Y, X2 = x, Y2 = y, Stroke = brush, StrokeThickness = 2 });
            var marker = new Ellipse
            {
                Height = 8,
                Width = 8,
                Fill = brush,
                ToolTip = $"{row.LocalFinishedAt:g} · {FormatSize(row.IndexedBytes)}"
            };
            Canvas.SetLeft(marker, x - 4);
            Canvas.SetTop(marker, y - 4);
            HistoryPlot.Children.Add(marker);
            previous = new Point(x, y);
        }
    }

    private void ThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || !ReferenceEquals(e.Source, Theme)) return;
        ApplyControlTheme(Theme.SelectedIndex);
        ApplyTheme();
    }

    private static void ApplyControlTheme(int selection)
    {
        if (Application.Current is not { } application) return;
#pragma warning disable WPF0001 // ThemeMode applies Fluent to the standard controls and window chrome.
        application.ThemeMode = selection switch
        {
            1 => ThemeMode.Light,
            2 => ThemeMode.Dark,
            _ => ThemeMode.System
        };
#pragma warning restore WPF0001
    }

    private void ApplyTheme()
    {
        var dark = Theme.SelectedIndex == 2;
        if (Theme.SelectedIndex <= 0)
        {
            using var personalization = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            dark = personalization?.GetValue("AppsUseLightTheme") is 0;
        }
        Set("PageBackground", "#F2F5F4", "#151B1A", SystemColors.WindowBrush);
        Set("SurfaceBrush", "#FFFFFF", "#202927", SystemColors.WindowBrush);
        Set("InactiveSurfaceBrush", "#EAF0EE", "#303D39", SystemColors.ControlBrush);
        Set("CapacitySurfaceBrush", "#EAF5F0", "#243933", SystemColors.WindowBrush);
        Set("MeterTrackBrush", "#C7DAD3", "#465D55", SystemColors.ControlDarkBrush);
        Set("ScrollRailBrush", "#E3EBE7", "#2C3834", SystemColors.WindowBrush);
        Set("ScrollThumbBrush", "#637C70", "#89A396", SystemColors.WindowTextBrush);
        Set("ScrollThumbHoverBrush", "#456558", "#A3BEB1", SystemColors.WindowTextBrush);
        Set("TextBrush", "#182722", "#EDF5F0", SystemColors.WindowTextBrush);
        Set("MutedBrush", "#4C5F56", "#B8CDC3", SystemColors.WindowTextBrush);
        Set("BorderBrush", "#D2DFD9", "#3C4E47", SystemColors.WindowTextBrush);
        Set("ControlBorderBrush", "#818E83", "#758C7D", SystemColors.WindowTextBrush);
        Set("AccentBrush", "#13564F", "#A4E2CC", SystemColors.WindowTextBrush);
        Set("AccentFillBrush", "#13564F", "#A4E2CC", SystemColors.HighlightBrush);
        Set("AccentHoverBrush", "#103E39", "#B9EEDC", SystemColors.HighlightBrush);
        Set("AccentTextBrush", "#FFFFFF", "#152B24", SystemColors.HighlightTextBrush);
        Set("DestructiveFillBrush", "#B42318", "#FF938A", SystemColors.HighlightBrush);
        Set("DestructiveHoverBrush", "#8D2119", "#FFADA6", SystemColors.HighlightBrush);
        Set("DestructiveTextBrush", "#FFFFFF", "#281412", SystemColors.HighlightTextBrush);
        Set("SelectionBrush", "#E1F0E9", "#28453C", SystemColors.HighlightBrush);
        Set("SelectionTextBrush", "#143C31", "#EDF9F2", SystemColors.HighlightTextBrush);
        Set("SelectionBorderBrush", "#629282", "#75AB95", SystemColors.HighlightBrush);
        Set("SelectionFocusBrush", "#216B5C", "#A4E2CC", SystemColors.WindowTextBrush);
        DrawTreemap();
        DrawHistory();

        void Set(string key, string light, string night, Brush highContrast) => Resources[key] =
            SystemParameters.HighContrast ? highContrast : BrushFor(dark ? night : light);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            Navigation.SelectedItem = FilesTab;
            FileText.Focus();
            FileText.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && (CancelRecoveryButton.IsEnabled || CancelScan.IsEnabled))
        {
            if (CancelRecoveryButton.IsEnabled) CancelRecovery(sender, e);
            else Cancel(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && FilesTab.IsSelected && FileFilterToggle.IsChecked == true)
        {
            FileFilterToggle.IsChecked = false;
            FileFilterToggle.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && FilesTab.IsSelected && e.OriginalSource is TextBox and not DatePickerTextBox)
        {
            if (ReferenceEquals(e.OriginalSource, FileText)) SearchFiles(sender, e);
            else if (FileFilterToggle.IsChecked == true) ApplyFileFilters(sender, e);
            else return;
            e.Handled = true;
        }
    }

    private void OpenCoverage(object sender, RoutedEventArgs e) => Navigation.SelectedItem = CoverageTab;

    private Task LoadCoverageDetails(ScanStatus? scan, IReadOnlyList<ScanIssue> issues) =>
        Task.WhenAll(LoadSystemStorage(scan, issues), LoadVirtualDisks());

    private async Task LoadSystemStorage(ScanStatus? scan, IReadOnlyList<ScanIssue> issues)
    {
        var revision = ++systemStorageRevision;
        if (scan is not null && displayedScanHasFileIndex && systemStorageScanId == scan.Id) return;

        systemStorageScanId = null;
        SystemRows.ItemsSource = null;
        SystemCoverage.Visibility = Visibility.Collapsed;
        if (scan is null || !displayedScanHasFileIndex) return;
        try
        {
            var locations = SystemStorage.ForScope(scan.Root);
            if (locations.Count == 0) return;
            var rows = await Task.Run(() => store.ReadSystemStorage(scan, issues, locations));
            if (revision != systemStorageRevision || displayedScan?.Id != scan.Id || !displayedScanHasFileIndex || closing) return;
            SystemRows.ItemsSource = rows;
            SystemRows.SelectedItem = rows.FirstOrDefault(row => row.MeasuredBytes > 0) ?? rows.FirstOrDefault();
            SystemCoverage.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            systemStorageScanId = scan.Id;
        }
        catch (Exception ex)
        {
            if (revision == systemStorageRevision && !closing) Status.Text = $"Could not load Windows system storage. {ex.Message}";
        }
    }

    private void SystemStorageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SystemStoragePath is null) return;
        var row = SystemRows.SelectedItem as SystemStorageFinding;
        var path = row?.Location.Path;
        SystemStoragePath.Text = path ?? "";
        SystemStoragePath.Visibility = path is null ? Visibility.Collapsed : Visibility.Visible;
        SystemStorageNote.Text = row?.Note ?? "";
        SystemStorageExplanation.Text = row?.Location.Explanation ?? "";
        var link = SystemStorage.SettingsLink(row?.Location.Settings ?? SystemStorageSettings.None);
        OpenSystemSettingsButton.Content = link?.Label;
        OpenSystemSettingsButton.Visibility = link.HasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenSystemSettings(object sender, RoutedEventArgs e)
    {
        if (SystemRows.SelectedItem is not SystemStorageFinding row ||
            SystemStorage.SettingsLink(row.Location.Settings) is not { } link ||
            !Uri.TryCreate(link.Uri, UriKind.Absolute, out var uri) || uri.Scheme != "ms-settings") return;
        try { using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { Status.Text = $"Could not open Windows Settings. {ex.Message}"; }
    }

    private async void TabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || closing || !ReferenceEquals(e.Source, Navigation)) return;
        if (TimelineTab?.IsSelected == true) DrawHistory();
        if (CoverageTab?.IsSelected == true) await LoadCoverageDetails(displayedScan, displayedIssues);
        if (RecycleBinTab?.IsSelected == true) await LoadRecycleBin();
    }

    private string SignedBytes(long value) => FormatSize(value, signed: true);
    private string FormatSize(long value, bool signed = false) => ByteSizeConverter.Format(value, displayUnits, signed);
    private static Brush BrushFor(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    private sealed record DriveChoice(DriveSummary Value)
    {
        public override string ToString() => $"{Value.Label} ({Value.Root})";
    }

}

public sealed class ByteSizeConverter : IValueConverter
{
    private static readonly string[] BinaryLabels = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
    private static readonly string[] DecimalLabels = ["B", "kB", "MB", "GB", "TB", "PB", "EB"];
    public bool Signed { get; set; }
    public StorageUnits Units { get; set; }

    public static string Format(long bytes, StorageUnits units = StorageUnits.Binary, bool signed = false)
    {
        var value = (double)bytes;
        var labels = units == StorageUnits.Decimal ? DecimalLabels : BinaryLabels;
        var divisor = units == StorageUnits.Decimal ? 1000 : 1024;
        var unit = 0;
        while (Math.Abs(value) >= divisor && unit < labels.Length - 1)
        {
            value /= divisor;
            unit++;
        }
        var prefix = signed && bytes > 0 ? "+" : "";
        return $"{prefix}{value.ToString(unit == 0 ? "N0" : "0.##", CultureInfo.CurrentCulture)} {labels[unit]}";
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is long bytes ? Format(bytes, Units, Signed) : parameter as string ?? "-";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

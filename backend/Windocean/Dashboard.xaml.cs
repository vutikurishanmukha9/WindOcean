using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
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
    private const int TreemapLimit = 24;
    private readonly StorageSession session;
    private readonly ScanStore store;
    private ScanScope? scope;
    private ScanStatus? displayedScan;
    private CancellationTokenSource? cancellation;
    private Task? activeScan;
    private Task? activeFileDeletion;
    private readonly Dictionary<string, HashSet<long>> deletedFiles = [];
    private string? fileRowsScanId;
    private TreemapContents? mapContents;
    private int mapRevision;
    private IReadOnlyList<HistoryPoint> historyPoints = [];
    private HashSet<string> comparableHistory = [];
    private FileQuery fileQuery = new();
    private StorageEntry? folder;
    private int page;
    private int selectionRevision;
    private int fileRevision;
    private int appRevision;
    private int detailRevision;
    private int historyRevision;
    private bool ready;
    private bool refreshingDrives;
    private bool updatingDriveList;
    private bool selectingScope;
    private bool refreshAfterScan;
    private bool closing;
    private readonly DispatcherTimer driveRefresh = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private HwndSource? windowSource;
    private bool retentionLoaded;

    internal Dashboard(StorageSession session, Func<CancellationToken, Task<Version?>>? findLatestRelease = null)
    {
        this.session = session;
        store = session.Store;
        recovery = new(session);
        this.findLatestRelease = findLatestRelease ?? ReleaseUpdates.GetLatestAsync;
        ApplyControlTheme(-1);
        InitializeComponent();
        driveRefresh.Tick += async (_, _) =>
        {
            driveRefresh.Stop();
            await RefreshDrives();
        };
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
        windowSource?.RemoveHook(OnWindowMessage);
        updateCheck?.Cancel();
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
        ready = true;
        var loadUpdates = LoadUpdateSettingsAsync();
        IndexFolder.Text = session.DataDirectory;
        Retention.ItemsSource = new[] { 5, 15, 30 };
        try { Retention.SelectedItem = await Task.Run(store.SnapshotRetention); }
        catch (Exception ex) { Status.Text = ex.Message; }
        retentionLoaded = true;
        Theme.SelectedIndex = 0;
        RecoveryToolChoice.ItemsSource = Enum.GetValues<RecoveryTool>().Select(tool => new ToolChoice(tool)).ToArray();
        RecoveryToolChoice.SelectedIndex = 0;
        try { ProjectFolders.ItemsSource = await Task.Run(store.ProjectFolders); }
        catch (Exception ex) { Status.Text = ex.Message; }
        await Task.WhenAll(RefreshDrives(), loadUpdates);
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

    private async Task RefreshDrives()
    {
        if (closing) return;
        if (activeScan is not null || activeRecovery is not null || activeFileDeletion is not null || refreshingDrives)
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
            if (activeScan is not null || activeRecovery is not null || activeFileDeletion is not null || scope != current ||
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

    private void SchedulePendingDriveRefresh()
    {
        if (!refreshAfterScan || activeScan is not null || activeRecovery is not null || activeFileDeletion is not null || closing) return;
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
        var dialog = new OpenFolderDialog { Title = "Choose a folder to scan", InitialDirectory = scope?.Root };
        if (dialog.ShowDialog(this) == true) await SelectScope(dialog.FolderName);
    }

    private async Task SelectScope(string root)
    {
        var revision = ++selectionRevision;
        selectingScope = true;
        RunScan.IsEnabled = false;
        UpdateDeleteControl();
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

    private async Task LoadScope()
    {
        var current = scope;
        var result = current is null
            ? (overview: new Overview(null, null, [], [], []), history: (IReadOnlyList<HistoryPoint>)[],
                comparisons: (IReadOnlyList<string>)[], coverage: (ScopeCoverage?)null,
                comparison: (SnapshotComparison?)null, map: (TreemapContents?)null, removed: (HashSet<long>)[])
            : await Task.Run(() =>
        {
            var overview = store.GetOverview(current.Root, null);
            var history = store.History(current.Root);
            var comparisons = store.ComparableHistory(current.Root);
            var id = overview.Scan?.Id;
            return (overview, history, comparisons, coverage: id is null ? null : store.Coverage(id),
                comparison: id is null ? null : store.Comparison(id),
                map: id is null ? null : store.Treemap(id, 1, TreemapLimit), removed: id is null ? [] : store.DeletedFileIds(id));
        });
        if (scope != current) return;
        displayedScan = result.overview.Scan;
        var scan = displayedScan;
        if (scan is not null && result.removed.Count > 0)
        {
            if (deletedFiles.TryGetValue(scan.Id, out var deleted)) deleted.UnionWith(result.removed);
            else deletedFiles.Add(scan.Id, result.removed);
        }
        var capacity = result.coverage;
        var total = capacity?.TotalBytes ?? current?.Drive.TotalBytes ?? 0;
        var free = capacity?.FreeBytes ?? current?.Drive.FreeBytes ?? 0;
        var used = total - free;
        VolumeUsed.Text = current is null ? "—" : ByteSizeConverter.Format(used);
        VolumeFree.Text = current is null ? "No drive selected" : $"{ByteSizeConverter.Format(free)} free of {ByteSizeConverter.Format(total)}";
        Indexed.Text = scan is null ? "—" : ByteSizeConverter.Format(scan.AllocatedBytes);
        FileCount.Text = scan is null ? "Scan this scope" : $"{scan.Files:N0} files · {scan.Directories:N0} folders";
        Unknown.Text = capacity?.WholeVolume == true && scan is not null && used >= scan.AllocatedBytes
            ? ByteSizeConverter.Format(used - scan.AllocatedBytes) : "—";
        CoverageNote.Text = scan is null ? "Available after a volume scan"
            : current?.IsVolume != true ? "Whole-volume scan required"
            : capacity?.WholeVolume != true ? "Run a fresh volume scan"
            : used < scan.AllocatedBytes ? "Volume usage changed during measurement"
            : $"{scan.Issues:N0} unreadable · {scan.ReparsePoints:N0} skipped";
        LatestGrowth.Text = result.comparison is { Limitation: null } change ? SignedBytes(change.NetAllocatedBytes) : "—";
        LastScan.Text = scan is null ? "No completed scan"
            : DateTimeOffset.Parse(scan.FinishedAt!, CultureInfo.InvariantCulture).ToLocalTime().ToString("g");
        OverviewNote.Text = scan is null ? "Choose a scope, then select Scan. The scan runs with your Windows permissions."
            : "Unexplained usage can include protected data and filesystem overhead. Open Coverage for details.";
        CoverageSummary.Text = scan is null ? "Complete a scan to see coverage."
            : $"{scan.Issues:N0} unreadable and {scan.ReparsePoints:N0} skipped entries. This list shows up to 200 examples. " +
                $"Attribution rules {capacity?.RuleVersion ?? "unavailable for this scan"}.";
        Categories.ItemsSource = result.overview.Categories;
        TopApps.ItemsSource = result.overview.Applications.Where(app => app.Files > 0);
        Issues.ItemsSource = result.overview.Issues;
        ExportReport.IsEnabled = scan is not null && cancellation is null;
        ++mapRevision;
        ShowTreemap(result.map);
        UpdateSnapshotNotice();
        historyPoints = result.history;
        comparableHistory = result.comparisons.ToHashSet(StringComparer.Ordinal);
        History.ItemsSource = historyPoints.Reverse();
        History.SelectedIndex = historyPoints.Count > 0 ? 0 : -1;
        DrawHistory();
        folder = null;
        page = 0;
        await Task.WhenAll(LoadFiles(), LoadApplications(),
            LoadInvestigation(result.overview.Applications, result.map?.Entries ?? [], current is null ? null : used,
                capacity?.WholeVolume == true && scan is not null && used >= scan.AllocatedBytes ? used - scan.AllocatedBytes : null),
            LoadRecoveryHistory());
        if (recoveryScope != scope?.Root)
        {
            recoveryScope = scope?.Root;
            ClearRecoveryPreview();
            RecoveryOutcome.Text = "";
        }
        UpdateRecoveryControls();
    }

    private async void Scan(object sender, RoutedEventArgs e)
    {
        if (scope is not { } selected || activeScan is not null || activeRecovery is not null || activeFileDeletion is not null || selectingScope) return;
        using var source = new CancellationTokenSource();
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

        async Task RunAsync()
        {
            var verified = await Task.Run(() => WindowsStorage.GetScope(selected.Root, session.DataDirectory));
            scope = verified;
            var progress = new Progress<ScanStatus>(scan =>
            {
                if (cancellation != source || source.IsCancellationRequested) return;
                if (scan.Status == "saving")
                {
                    Status.Text = "Saving the index and comparing snapshots…";
                }
                else Status.Text = $"Scanning · {scan.Files:N0} files · {ByteSizeConverter.Format(scan.AllocatedBytes)} indexed";
            });
            var result = await session.ScanAsync(verified, progress, source.Token);
            if (result.Status == "completed")
            {
                if (displayedScan is { } previous && previous.Root == verified.Root) deletedFiles.Remove(previous.Id);
                await LoadScope();
            }
            Status.Text = result.Status switch
            {
                "completed" => $"Scan complete · {result.Files:N0} files · {result.Issues:N0} unreadable entries",
                "cancelled" => "Scan cancelled. The last completed result is still available.",
                _ => $"The scan could not finish. {result.Message}"
            };
        }
    }

    private void SetScanning(bool running)
    {
        var busy = running || activeRecovery is not null || activeFileDeletion is not null;
        Drives.IsEnabled = FolderPicker.IsEnabled = OtherDrives.IsEnabled = !busy;
        RunScan.IsEnabled = !busy && !selectingScope && scope is not null;
        CancelScan.IsEnabled = running;
        ExportReport.IsEnabled = !busy && displayedScan is not null;
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UpdateRecoveryControls();
        UpdateDeleteControl();
    }

    private void Cancel(object sender, RoutedEventArgs e)
    {
        cancellation?.Cancel();
        CancelScan.IsEnabled = false;
        Status.Text = "Cancelling scan…";
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if ((activeScan ?? activeRecovery ?? activeFileDeletion) is not { IsCompleted: false } task)
        {
            closing = true;
            return;
        }
        e.Cancel = true;
        if (closing) return;
        closing = true;
        cancellation?.Cancel();
        recoveryCancellation?.Cancel();
        try { await task; }
        catch (Exception) { }
        Close();
    }

    private async void Export(object sender, RoutedEventArgs e)
    {
        if (scope is not { } selected || displayedScan is null) return;
        var dialog = new SaveFileDialog
        {
            FileName = "Windocean-storage-report",
            Filter = "JSON report|*.json|CSV report|*.csv",
            Title = "Save storage report"
        };
        if (dialog.ShowDialog(this) != true) return;
        var paths = MessageBox.Show(this, "Include full file and folder paths? Choose No to redact paths.",
            "Report privacy", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
        if (paths == MessageBoxResult.Cancel) return;
        try
        {
            await Task.Run(() => session.WriteReport(dialog.FileName, selected.Root, paths == MessageBoxResult.Yes));
            Status.Text = "Storage report saved.";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async void FileModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        page = 0;
        await LoadFiles();
    }

    private async void SearchFiles(object sender, RoutedEventArgs e)
    {
        long minimum = 0;
        if (Minimum.Text.Trim().Length != 0 &&
            (!long.TryParse(Minimum.Text, out minimum) || minimum < 0 || minimum > long.MaxValue / 1048576))
        {
            Status.Text = "Enter a non-negative whole number for minimum MiB.";
            return;
        }
        fileQuery = new FileQuery(FileText.Text, Extension: Extension.Text, MinimumBytes: minimum * 1048576,
            ModifiedBeforeTicks: Modified.SelectedDate?.ToUniversalTime().Ticks, Owner: OwnerFilter.Text, Location: Location.Text);
        page = 0;
        if (FileMode.SelectedIndex == 0) FileMode.SelectedIndex = 1;
        else await LoadFiles();
    }

    private async void ClearFilters(object sender, RoutedEventArgs e)
    {
        FileText.Clear();
        Extension.Clear();
        Minimum.Clear();
        OwnerFilter.Clear();
        Location.Clear();
        Modified.SelectedDate = null;
        fileQuery = new();
        page = 0;
        await LoadFiles();
    }

    private async Task LoadFiles(long? folderId = null, long? selectedId = null)
    {
        var revision = ++fileRevision;
        fileRowsScanId = null;
        UpdateDeleteControl();
        if (displayedScan is not { } scan)
        {
            FileGrid.ItemsSource = null;
            UpFolder.IsEnabled = NextPage.IsEnabled = PreviousPage.IsEnabled = false;
            PageNote.Text = "";
            Breadcrumb.Text = "Complete a scan to browse this scope.";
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
                        _ => "all"
                    }
                };
                var matches = await Task.Run(() => store.Search(scan.Id, filter, PageSize + 1, offset));
                if (revision != fileRevision) return;
                Breadcrumb.Text = scan.Root + " · largest allocated files first";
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
            UpdateDeleteControl();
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
        FileMode.SelectedIndex = 0;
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

    private void FileSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateDeleteControl();

    private void UpdateDeleteControl()
    {
        if (DeleteFileButton is null) return;
        var file = FileGrid?.SelectedItem as StorageEntry;
        DeleteFileButton.IsEnabled = ready && !closing && !selectingScope && cancellation is null &&
            activeScan is null && activeRecovery is null && activeFileDeletion is null &&
            displayedScan is { } scan && scan.Root == scope?.Root && scan.Id == fileRowsScanId &&
            file is not null && WindowsStorage.CanDeleteScannedFile(file) &&
            !(deletedFiles.TryGetValue(scan.Id, out var deleted) && deleted.Contains(file.Id));
        DeleteFileButton.ToolTip = file switch
        {
            not { Kind: "file" } => "Select an indexed file.",
            { Identity: null or "" } or { ModifiedTicks: <= 0 } => "Scan again to verify this file before deleting it.",
            _ when !WindowsStorage.CanDeleteScannedFile(file) => "System, read-only, linked and offline files are excluded.",
            _ => "Permanently delete the selected file."
        };
    }

    private async void DeleteSelectedFile(object sender, RoutedEventArgs e)
    {
        if (!DeleteFileButton.IsEnabled || displayedScan is not { } scan || FileGrid.SelectedItem is not StorageEntry file) return;
        var approval = MessageBox.Show(this,
            $"Permanently delete this file? This bypasses the Recycle Bin.\n\n{file.Path}\n\n" +
            $"{ByteSizeConverter.Format(file.AllocatedBytes)} allocated at the last scan.",
            "Delete file permanently", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (approval != MessageBoxResult.Yes || !DeleteFileButton.IsEnabled || displayedScan != scan ||
            !ReferenceEquals(FileGrid.SelectedItem, file)) return;

        var task = Task.Run(() =>
        {
            WindowsStorage.DeleteScannedFile(file);
            try
            {
                store.RecordDeletedFile(scan.Id, file.Id);
                return true;
            }
            catch (Microsoft.Data.Sqlite.SqliteException) { return false; }
        });
        activeFileDeletion = task;
        SetScanning(false);
        Status.Text = "Verifying and deleting the selected file…";
        try
        {
            var recorded = await task;
            if (!deletedFiles.TryGetValue(scan.Id, out var deleted)) deletedFiles.Add(scan.Id, deleted = []);
            deleted.Add(file.Id);
            UpdateSnapshotNotice();
            await LoadFiles();
            Status.Text = recorded ? $"Deleted {file.Name}." : $"Deleted {file.Name}. Scan again to update the saved index.";
        }
        catch (Exception ex) { Status.Text = $"Could not delete {file.Name}. {ex.Message}"; }
        finally
        {
            activeFileDeletion = null;
            SetScanning(false);
            SchedulePendingDriveRefresh();
        }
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

    private async void InspectTopApp(object sender, MouseButtonEventArgs e)
    {
        if (TopApps.SelectedItem is not ApplicationTotal app) return;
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
        AppSource.Text = detail is null ? "Choose a measured application to inspect its ownership evidence."
            : $"{ByteSizeConverter.Format(detail.Application.AllocatedBytes)} allocated · {ByteSizeConverter.Format(detail.LogicalBytes)} logical · {detail.Application.Source}";
        Components.ItemsSource = detail?.Components;
        AppFiles.ItemsSource = detail?.Entries;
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

    private void Reveal(StorageEntry? entry)
    {
        if (entry is null) return;
        try
        {
            if (!(entry.Kind == "directory" ? Directory.Exists(entry.Path) : File.Exists(entry.Path)))
                throw new IOException("This path is no longer available.");
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "explorer.exe"))
            { UseShellExecute = false };
            if (entry.Kind != "directory") start.ArgumentList.Add("/select,");
            start.ArgumentList.Add(entry.Path);
            Process.Start(start);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async void HistoryChanged(object sender, SelectionChangedEventArgs e)
    {
        var revision = ++historyRevision;
        ComparisonNote.Text = "Complete two comparable scans of this scope to see changes.";
        Growth.ItemsSource = Changes.ItemsSource = null;
        if (History.SelectedItem is not HistoryPoint point) return;
        try
        {
            var result = await Task.Run(() => (comparison: store.Comparison(point.Id),
                growth: store.Growth(point.Id), changes: store.Changes(point.Id)));
            if (revision != historyRevision || result.comparison is not { } comparison) return;
            ComparisonNote.Text = comparison.Limitation ?? $"{SignedBytes(comparison.NetAllocatedBytes)} indexed allocation · " +
                $"{comparison.Added:N0} added · {comparison.Removed:N0} removed · {comparison.Resized:N0} resized · " +
                $"{comparison.Renamed:N0} renamed · up to 200 changes shown";
            Growth.ItemsSource = result.growth;
            Changes.ItemsSource = result.changes;
        }
        catch (Exception ex) { if (revision == historyRevision) Status.Text = ex.Message; }
    }

    private async void GoMapUp(object sender, RoutedEventArgs e)
    {
        if (mapContents?.Directory.ParentId is > 0 and var parent) await LoadTreemap(parent);
    }

    private async void BrowseMapFolder(object sender, RoutedEventArgs e)
    {
        if (mapContents is { } contents) await BrowseFolder(contents.Directory.Id);
    }

    private async Task LoadTreemap(long directoryId)
    {
        if (displayedScan is not { } scan || scan.Root != scope?.Root) return;
        var revision = ++mapRevision;
        try
        {
            var contents = await Task.Run(() => store.Treemap(scan.Id, directoryId, TreemapLimit));
            if (revision == mapRevision && scan == displayedScan && scan.Root == scope?.Root) ShowTreemap(contents);
        }
        catch (Exception ex) { if (revision == mapRevision) Status.Text = ex.Message; }
    }

    private const string MapInstructions = "Select a folder to drill down or a file to locate it in the list.";

    private void ShowTreemap(TreemapContents? contents)
    {
        mapContents = contents;
        MapPath.Text = contents is null ? "No completed scan" :
            Path.GetFileName(contents.Directory.Path) is { Length: > 0 } name ? name : contents.Directory.Path;
        MapPath.ToolTip = contents?.Directory.Path;
        BrowseMap.IsEnabled = contents is not null;
        MapUp.IsEnabled = contents?.Directory.ParentId > 0;
        MapSummary.Text = contents is null ? "Scan a drive or folder to map its allocated storage."
            : $"{ByteSizeConverter.Format(contents.Directory.AllocatedBytes)} indexed allocation in this folder" +
              (contents.RemainingBytes > 0 ? $" · Other indexed items {ByteSizeConverter.Format(contents.RemainingBytes)}" : "");
        MapDetails.Text = contents?.Entries.Count > 0 ? MapInstructions : "";
        MapDetails.ToolTip = null;
        DrawTreemap();
    }

    private void DrawTreemap(object sender, SizeChangedEventArgs e) => DrawTreemap();

    private void DrawTreemap()
    {
        Treemap.Children.Clear();
        if (Treemap.ActualWidth < 1 || Treemap.ActualHeight < 1) return;
        if (mapContents is not { Entries.Count: > 0 } contents)
        {
            var placeholder = new TextBlock { Text = "No indexed allocation to display." };
            placeholder.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            Treemap.Children.Add(placeholder);
            return;
        }
        var items = contents.Entries.Select(entry => new Tile(entry, entry.AllocatedBytes)).ToList();
        var omitted = contents.RemainingBytes;
        if (omitted > 0) items.Add(new(null, omitted));
        items = items.OrderByDescending(tile => tile.Bytes).ToList();
        var allocatedTotal = items.Sum(tile => (double)tile.Bytes);
        Paint(0, items.Count, new Rect(0, 0, Treemap.ActualWidth, Treemap.ActualHeight));

        void Paint(int first, int last, Rect bounds)
        {
            if (last - first == 1)
            {
                var tile = items[first];
                if (bounds.Width <= 0 || bounds.Height <= 0) return;
                var name = tile.Entry?.Name ?? "Other indexed items";
                var bytes = ByteSizeConverter.Format(tile.Bytes);
                var share = (tile.Bytes / allocatedTotal).ToString("P1", CultureInfo.CurrentCulture);
                var kind = tile.Entry?.Kind == "directory" ? "Folder" : "File";
                var detail = tile.Entry is null ? $"{name} · {bytes} allocated · {share} of this folder"
                    : $"{kind} · {bytes} allocated · {share} of this folder · {tile.Entry.Path}";
                var tooltip = tile.Entry is null ? detail : $"{tile.Entry.Path}\n{kind} · {bytes} allocated · {share} of this folder";
                var highContrast = SystemParameters.HighContrast;
                var button = new Button
                {
                    Width = bounds.Width,
                    Height = bounds.Height,
                    Style = (Style)FindResource("MapTile"),
                    Foreground = highContrast ? SystemColors.HighlightTextBrush : Brushes.White,
                    Background = highContrast ? SystemColors.HighlightBrush : tile.Entry is null ? RemainderColor :
                        tile.Entry.Kind == "directory" ? FolderTileColors[first % FolderTileColors.Length] : FileTileColor,
                    Content = bounds.Width >= 40 && bounds.Height >= 28 ? new TextBlock
                    {
                        Text = bounds.Height >= 46 ? $"{name}\n{bytes}" : name,
                        FontSize = 12,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxWidth = bounds.Width - 14
                    } : null,
                    ToolTip = tooltip
                };
                System.Windows.Automation.AutomationProperties.SetName(button, detail);
                button.MouseEnter += (_, _) => DescribeTile();
                button.IsKeyboardFocusedChanged += (_, _) => { if (button.IsKeyboardFocused) DescribeTile(); };
                button.Click += async (_, _) =>
                {
                    if (displayedScan?.Root != scope?.Root) return;
                    if (tile.Entry is { Kind: "directory" } child) await LoadTreemap(child.Id);
                    else if (tile.Entry is { } file && displayedScan is { } scan &&
                             deletedFiles.TryGetValue(scan.Id, out var removed) && removed.Contains(file.Id))
                        Status.Text = $"{file.Name} was deleted after this scan.";
                    else await BrowseFolder(contents.Directory.Id, tile.Entry?.Id);
                };
                Canvas.SetLeft(button, bounds.Left);
                Canvas.SetTop(button, bounds.Top);
                Treemap.Children.Add(button);
                return;

                void DescribeTile()
                {
                    MapDetails.Text = detail;
                    MapDetails.ToolTip = tooltip;
                }
            }
            var total = items.GetRange(first, last - first).Sum(tile => (double)tile.Bytes);
            var middle = first;
            double sum = 0;
            do { sum += items[middle++].Bytes; } while (sum < total / 2 && middle < last - 1);
            if (bounds.Width >= bounds.Height)
            {
                var cut = bounds.Width * sum / total;
                Paint(first, middle, new Rect(bounds.Left, bounds.Top, cut, bounds.Height));
                Paint(middle, last, new Rect(bounds.Left + cut, bounds.Top, bounds.Width - cut, bounds.Height));
            }
            else
            {
                var cut = bounds.Height * sum / total;
                Paint(first, middle, new Rect(bounds.Left, bounds.Top, bounds.Width, cut));
                Paint(middle, last, new Rect(bounds.Left, bounds.Top + cut, bounds.Width, bounds.Height - cut));
            }
        }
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
                ToolTip = $"{row.LocalFinishedAt:g} · {ByteSizeConverter.Format(row.IndexedBytes)}"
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
        Set("PageBackground", "#F7F7F2", "#171D19", SystemColors.WindowBrush);
        Set("SurfaceBrush", "#FFFFFF", "#222C26", SystemColors.WindowBrush);
        Set("InactiveSurfaceBrush", "#EEF0EB", "#2D3931", SystemColors.ControlBrush);
        Set("TextBrush", "#1C231E", "#F0F5EF", SystemColors.WindowTextBrush);
        Set("MutedBrush", "#535D55", "#BCCAC0", SystemColors.WindowTextBrush);
        Set("BorderBrush", "#DCE0D7", "#405148", SystemColors.WindowTextBrush);
        Set("ControlBorderBrush", "#818E83", "#758C7D", SystemColors.WindowTextBrush);
        Set("AccentBrush", "#13564F", "#A4E2CC", SystemColors.WindowTextBrush);
        Set("AccentFillBrush", "#13564F", "#A4E2CC", SystemColors.HighlightBrush);
        Set("AccentHoverBrush", "#103E39", "#B9EEDC", SystemColors.HighlightBrush);
        Set("AccentTextBrush", "#FFFFFF", "#152B24", SystemColors.HighlightTextBrush);
        Set("SelectionBrush", "#DCECE3", "#304B40", SystemColors.HighlightBrush);
        Set("SelectionTextBrush", "#193F33", "#F0F5EF", SystemColors.HighlightTextBrush);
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
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && (CancelRecoveryButton.IsEnabled || CancelScan.IsEnabled))
        {
            if (CancelRecoveryButton.IsEnabled) CancelRecovery(sender, e);
            else Cancel(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && FilesTab.IsSelected && e.OriginalSource is TextBox and not DatePickerTextBox)
        {
            SearchFiles(sender, e);
            e.Handled = true;
        }
    }

    private void TabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TimelineTab is not null && ReferenceEquals(e.Source, Navigation) &&
            ReferenceEquals(Navigation.SelectedItem, TimelineTab)) DrawHistory();
    }

    private static string SignedBytes(long value) => ByteSizeConverter.Format(value, signed: true);
    private static Brush BrushFor(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    private static readonly Brush[] FolderTileColors = new[] { "#165950", "#316347", "#33656C", "#3D705D" }
        .Select(BrushFor).ToArray();
    private static readonly Brush FileTileColor = BrushFor("#59507B");
    private static readonly Brush RemainderColor = BrushFor("#555E58");

    private sealed record DriveChoice(DriveSummary Value)
    {
        public override string ToString() => $"{Value.Label} ({Value.Root})";
    }

    private sealed record Tile(StorageEntry? Entry, long Bytes);
}

public sealed class ByteSizeConverter : IValueConverter
{
    public bool Signed { get; set; }

    public static string Format(long bytes, bool signed = false)
    {
        var value = (double)bytes;
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        var unit = 0;
        while (Math.Abs(value) >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        var prefix = signed && bytes > 0 ? "+" : "";
        return $"{prefix}{value.ToString(unit == 0 ? "N0" : "0.##", CultureInfo.CurrentCulture)} {units[unit]}";
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is long bytes ? Format(bytes, Signed) : "—";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

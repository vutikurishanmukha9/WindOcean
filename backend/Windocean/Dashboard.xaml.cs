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
    private readonly StorageSession session;
    private readonly ScanStore store;
    private ScanScope? scope;
    private ScanStatus? displayedScan;
    private CancellationTokenSource? cancellation;
    private Task? activeScan;
    private IReadOnlyList<StorageEntry> tiles = [];
    private long treemapTotal;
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
    private bool refreshAfterScan;
    private bool closing;
    private readonly DispatcherTimer driveRefresh = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private HwndSource? windowSource;
    private bool retentionLoaded;

    internal Dashboard(StorageSession session)
    {
        this.session = session;
        store = session.Store;
        recovery = new(session);
        InitializeComponent();
        driveRefresh.Tick += async (_, _) =>
        {
            driveRefresh.Stop();
            await RefreshDrives();
        };
        ApplyTheme(dark: false);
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
        return IntPtr.Zero;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ready = true;
        IndexFolder.Text = session.DataDirectory;
        Retention.ItemsSource = new[] { 5, 15, 30 };
        try { Retention.SelectedItem = await Task.Run(store.SnapshotRetention); }
        catch (Exception ex) { Status.Text = ex.Message; }
        retentionLoaded = true;
        Theme.SelectedIndex = 0;
        FileMode.SelectedIndex = 0;
        RecoveryToolChoice.ItemsSource = Enum.GetValues<RecoveryTool>().Select(tool => new ToolChoice(tool)).ToArray();
        RecoveryToolChoice.SelectedIndex = 0;
        try { ProjectFolders.ItemsSource = await Task.Run(store.ProjectFolders); }
        catch (Exception ex) { Status.Text = ex.Message; }
        await RefreshDrives();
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
        if (activeScan is not null || activeRecovery is not null || refreshingDrives)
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
            if (activeScan is not null || activeRecovery is not null || scope != current ||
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
        if (!refreshAfterScan || activeScan is not null || activeRecovery is not null || closing) return;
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
        RunScan.IsEnabled = false;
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
            if (revision == selectionRevision) RunScan.IsEnabled = scope is not null && activeScan is null && activeRecovery is null;
        }
    }

    private async Task LoadScope()
    {
        var current = scope;
        var result = current is null
            ? (overview: new Overview(null, null, [], [], []), history: (IReadOnlyList<HistoryPoint>)[],
                comparisons: (IReadOnlyList<string>)[], coverage: (ScopeCoverage?)null,
                comparison: (SnapshotComparison?)null, map: (IReadOnlyList<StorageEntry>)[])
            : await Task.Run(() =>
        {
            var overview = store.GetOverview(current.Root, null);
            var history = store.History(current.Root);
            var comparisons = store.ComparableHistory(current.Root);
            var id = overview.Scan?.Id;
            return (overview, history, comparisons, coverage: id is null ? null : store.Coverage(id),
                comparison: id is null ? null : store.Comparison(id),
                map: id is null ? [] : store.Treemap(id, 1, 24));
        });
        if (scope != current) return;
        displayedScan = result.overview.Scan;
        var scan = displayedScan;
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
        tiles = result.map;
        treemapTotal = scan?.AllocatedBytes ?? 0;
        DrawTreemap();
        historyPoints = result.history;
        comparableHistory = result.comparisons.ToHashSet(StringComparer.Ordinal);
        History.ItemsSource = historyPoints.Reverse();
        History.SelectedIndex = historyPoints.Count > 0 ? 0 : -1;
        DrawHistory();
        folder = null;
        page = 0;
        await Task.WhenAll(LoadFiles(), LoadApplications(),
            LoadInvestigation(result.overview.Applications, result.map, current is null ? null : used,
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
        if (scope is not { } selected || activeScan is not null || activeRecovery is not null) return;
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
            if (result.Status == "completed") await LoadScope();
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
        var busy = running || activeRecovery is not null;
        Drives.IsEnabled = FolderPicker.IsEnabled = OtherDrives.IsEnabled = !busy;
        RunScan.IsEnabled = !busy && scope is not null;
        CancelScan.IsEnabled = running;
        ExportReport.IsEnabled = !busy && displayedScan is not null;
        Progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UpdateRecoveryControls();
    }

    private void Cancel(object sender, RoutedEventArgs e)
    {
        cancellation?.Cancel();
        CancelScan.IsEnabled = false;
        Status.Text = "Cancelling scan…";
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if ((activeScan ?? activeRecovery) is not { IsCompleted: false } task)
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
                Breadcrumb.Text = scan.Root + " · filtered results";
                hasNext = matches.Count > PageSize;
                rows = matches.Take(PageSize).ToArray();
            }
            FileGrid.ItemsSource = rows;
            if (selectedId is not null && rows.FirstOrDefault(row => row.Id == selectedId) is { } selected)
            {
                FileGrid.SelectedItem = selected;
                FileGrid.ScrollIntoView(selected);
            }
            UpFolder.IsEnabled = mode == 0 && folder?.ParentId > 0;
            NextPage.IsEnabled = hasNext;
            PreviousPage.IsEnabled = page > 0;
            PageNote.Text = rows.Count == 0 ? "No matching entries" : $"Showing {offset + 1:N0}–{offset + rows.Count:N0}";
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

    private void DrawTreemap(object sender, SizeChangedEventArgs e) => DrawTreemap();

    private void DrawTreemap()
    {
        Treemap.Children.Clear();
        if (Treemap.ActualWidth < 1 || Treemap.ActualHeight < 1) return;
        if (tiles.Count == 0)
        {
            var placeholder = new TextBlock { Text = "No indexed allocation to display." };
            placeholder.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            Treemap.Children.Add(placeholder);
            return;
        }
        var items = tiles.Select(entry => new Tile(entry, entry.AllocatedBytes)).ToList();
        var omitted = treemapTotal - items.Sum(tile => tile.Bytes);
        if (omitted > 0) items.Add(new(null, omitted));
        items.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        Paint(0, items.Count, new Rect(0, 0, Treemap.ActualWidth, Treemap.ActualHeight));

        void Paint(int first, int last, Rect bounds)
        {
            if (last - first == 1)
            {
                var tile = items[first];
                if (bounds.Width < 3 || bounds.Height < 3) return;
                var name = tile.Entry?.Name ?? "Other indexed items";
                var bytes = ByteSizeConverter.Format(tile.Bytes);
                var button = new Button
                {
                    Width = bounds.Width - 2,
                    Height = bounds.Height - 2,
                    Margin = new Thickness(0),
                    Padding = new Thickness(6),
                    Foreground = Brushes.White,
                    BorderThickness = new Thickness(0),
                    Background = TileColors[first % TileColors.Length],
                    Content = bounds.Width >= 65 && bounds.Height >= 30 ? new TextBlock
                    {
                        Text = bounds.Height > 52 ? $"{name}\n{bytes}" : name,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxWidth = Math.Max(0, bounds.Width - 16)
                    } : null,
                    ToolTip = $"{tile.Entry?.Path ?? name}\n{bytes} allocated"
                };
                System.Windows.Automation.AutomationProperties.SetName(button, $"{name}, {bytes} allocated");
                button.Click += async (_, _) =>
                {
                    if (tile.Entry is { Kind: "directory" } child) await BrowseFolder(child.Id);
                    else await BrowseFolder(1, tile.Entry?.Id);
                };
                Canvas.SetLeft(button, bounds.Left + 1);
                Canvas.SetTop(button, bounds.Top + 1);
                Treemap.Children.Add(button);
                return;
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
        if (!ready) return;
        var appUsesLight = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        using (appUsesLight) ApplyTheme(Theme.SelectedIndex == 2 ||
            (Theme.SelectedIndex == 0 && appUsesLight?.GetValue("AppsUseLightTheme") is 0));
        DrawHistory();
    }

    private void ApplyTheme(bool dark)
    {
        Set("PageBackground", "#F2F5F8", "#141B25", SystemColors.WindowBrush);
        Set("SurfaceBrush", "#FFFFFF", "#1F2936", SystemColors.WindowBrush);
        Set("TextBrush", "#172337", "#F0F4FA", SystemColors.WindowTextBrush);
        Set("MutedBrush", "#465A72", "#B6C7DC", SystemColors.WindowTextBrush);
        Set("AccentBrush", "#0858A5", "#1765A9", SystemColors.HighlightBrush);
        Set("BorderBrush", "#CCD7E4", "#475970", SystemColors.WindowTextBrush);
        Resources[SystemColors.WindowTextBrushKey] = Resources["TextBrush"];
        Resources[SystemColors.ControlTextBrushKey] = Resources["TextBrush"];
        Resources[SystemColors.WindowBrushKey] = Resources["SurfaceBrush"];
        Resources[SystemColors.ControlBrushKey] = Resources["SurfaceBrush"];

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

    private static readonly Brush[] TileColors = new[] { "#124C83", "#126466", "#414F89", "#284F61", "#355877", "#466678" }
        .Select(BrushFor).ToArray();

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

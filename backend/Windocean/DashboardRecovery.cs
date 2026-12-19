using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Windocean;

public partial class Dashboard
{
    private readonly RecoveryService recovery;
    private Task? activeRecovery;
    private CancellationTokenSource? recoveryCancellation;
    private RecoveryPreview? recoveryPreview;
    private string? recoveryScope;
    private GrowthInvestigation? investigation;
    private IReadOnlyList<ApplicationTotal> baselineApps = [];
    private IReadOnlyList<StorageEntry> baselinePaths = [];
    private int evidenceRevision;

    private async Task LoadInvestigation(IReadOnlyList<ApplicationTotal> apps, IReadOnlyList<StorageEntry> paths,
        long? usedBytes, long? unknownBytes)
    {
        var scan = displayedScan;
        ++evidenceRevision;
        var result = scan is null ? null : await Task.Run(() => store.Investigation(scan.Id));
        if (displayedScan != scan) return;
        investigation = result;
        var comparisonAvailable = result?.IndexedChange is not null;
        baselineApps = comparisonAvailable ? [] : apps;
        baselinePaths = comparisonAvailable ? [] : paths;
        var previous = result?.PreviousFinishedAt is { } timestamp &&
            DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, out var date) ? date.ToLocalTime().ToString("g") : null;
        InvestigationSummary.Text = result?.Limitation ?? (result?.IndexedChange is not null
            ? (previous is null ? "Compared with the previous scan." : $"Compared with {previous}.") +
                (result.VolumeUsedChange is null ? " Volume changes require comparable whole-volume scans." : "")
            : scan is null ? "Scan a drive or project folder to establish a baseline." :
                "Baseline saved. Scan the same scope again to see growth.");
        IndexedChangeLabel.Text = comparisonAvailable ? "Indexed change" : "Indexed allocation";
        VolumeChangeLabel.Text = comparisonAvailable ? "Volume used change" : "Volume used";
        UnexplainedChangeLabel.Text = comparisonAvailable ? "Unexplained change" : "Unexplained usage";
        IndexedChange.Text = comparisonAvailable ? FormatChange(result?.IndexedChange) : FormatBytes(scan?.AllocatedBytes);
        VolumeChange.Text = comparisonAvailable ? FormatChange(result?.VolumeUsedChange) : FormatBytes(usedBytes);
        UnexplainedChange.Text = comparisonAvailable ? FormatChange(result?.UnexplainedChange) : FormatBytes(unknownBytes);
        InvestigationBytesColumn.Header = comparisonAvailable ? "Net change" : "Allocated";
        InvestigationPathBytesColumn.Header = comparisonAvailable ? "Allocation Δ" : "Allocated";
        InvestigationGroups.ItemsSource = comparisonAvailable ? result!.Groups :
            baselineApps.Select(app => new GrowthTotal("Owner", app.Name, app.AllocatedBytes))
                .Concat(baselinePaths.Where(item => item.Kind == "directory")
                    .Select(item => new GrowthTotal("Folder", item.Path, item.AllocatedBytes)))
                .OrderByDescending(group => group.Bytes).ToArray();
        ShowOverallEvidence();
    }

    private async void InvestigationGroupChanged(object sender, SelectionChangedEventArgs e)
    {
        var revision = ++evidenceRevision;
        if (InvestigationGroups.SelectedItem is not GrowthTotal group || displayedScan is not { } scan)
        {
            ShowOverallEvidence();
            return;
        }
        InvestigationPaths.ItemsSource = null;
        InvestigationEvidenceTitle.Text = "Loading changed paths…";
        try
        {
            IReadOnlyList<SnapshotChange> evidence;
            if (investigation?.IndexedChange is not null)
                evidence = await Task.Run(() => store.GrowthEvidence(scan.Id, group));
            else
            {
                var app = group.Dimension == "Owner" ? baselineApps.FirstOrDefault(item => item.Name == group.Label) : null;
                var path = group.Dimension == "Folder" ? baselinePaths.FirstOrDefault(item => item.Path == group.Label) : null;
                var entries = await Task.Run(() => app is not null ? store.Application(scan.Id, app.Id)?.Entries :
                    path is not null ? store.Directory(scan.Id, path.Id, 30, 0)?.Entries : null);
                evidence = ToBaselineEvidence(entries ?? []);
            }
            if (revision != evidenceRevision) return;
            InvestigationEvidenceTitle.Text = evidence.Count == 0 ? "No retained paths for this group" :
                investigation?.IndexedChange is null ? "Largest indexed paths" : "Changed paths";
            InvestigationPaths.ItemsSource = evidence;
        }
        catch (Exception ex) { if (revision == evidenceRevision) Status.Text = ex.Message; }
    }

    private void ShowOverallEvidence()
    {
        var comparisonAvailable = investigation?.IndexedChange is not null;
        InvestigationEvidenceTitle.Text = comparisonAvailable ? "Changed paths" : "Largest indexed paths";
        InvestigationPaths.ItemsSource = comparisonAvailable ? investigation!.Paths : ToBaselineEvidence(baselinePaths);
    }

    private void ShowAllChanges(object sender, RoutedEventArgs e)
    {
        InvestigationGroups.SelectedItem = null;
        ShowOverallEvidence();
    }

    private void RevealChange(object sender, RoutedEventArgs e)
    {
        if (InvestigationPaths.SelectedItem is not SnapshotChange change) return;
        var path = change.AfterPath ?? change.BeforePath;
        if (path is null) return;
        var file = File.Exists(path);
        while (!file && path is not null && !Directory.Exists(path)) path = Path.GetDirectoryName(path);
        if (path is null) { Status.Text = "This path is no longer available."; return; }
        Reveal(new(0, 0, "", path, file ? "file" : "directory", 0, 0, false, "", null, null, null));
    }

    private async void AddProject(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Track a project folder", InitialDirectory = scope?.Root };
        if (picker.ShowDialog(this) != true) return;
        await SetProject(picker.FolderName, track: true);
    }

    private async void RemoveProject(object sender, RoutedEventArgs e)
    {
        if (ProjectFolders.SelectedItem is string path) await SetProject(path, track: false);
    }

    private async Task SetProject(string path, bool track)
    {
        try
        {
            ProjectFolders.ItemsSource = await Task.Run(() =>
            {
                if (track)
                {
                    var project = WindowsStorage.GetScope(path, session.DataDirectory);
                    if (project.IsVolume) throw new IOException("Choose a project folder within a drive.");
                    path = project.Root;
                }
                store.SetProjectFolder(path, track);
                return store.ProjectFolders();
            });
            Status.Text = "Project tracking updated. Future comparisons use these folders.";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void ShowRecovery(object sender, RoutedEventArgs e) => Navigation.SelectedItem = RecoveryTab;

    private void RecoveryToolChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        ClearRecoveryPreview();
        RecoveryOutcome.Text = "";
    }

    private void ClearRecoveryPreview()
    {
        recoveryPreview = null;
        RecoveryItems.ItemsSource = null;
        RecoverySummary.Text = scope is null ? "Choose a Windows drive or folder to start." :
            "Choose a tool and preview the cache before recovering space.";
        UpdateRecoveryControls();
    }

    private void UpdateRecoveryControls()
    {
        var idle = !closing && activeRecovery is null && activeScan is null && cancellation is null && activeFileDeletion is null;
        RecoveryToolChoice.IsEnabled = idle;
        PreviewRecoveryButton.IsEnabled = idle && scope is not null && RecoveryToolChoice.SelectedItem is ToolChoice;
        ApplyRecoveryButton.IsEnabled = PreviewRecoveryButton.IsEnabled && recoveryPreview?.Inventory.Items.Count > 0;
        CancelRecoveryButton.IsEnabled = activeRecovery is not null && recoveryCancellation?.IsCancellationRequested == false;
    }

    private async void PreviewRecovery(object sender, RoutedEventArgs e)
    {
        if (!PreviewRecoveryButton.IsEnabled || scope is not { } selected || RecoveryToolChoice.SelectedItem is not ToolChoice choice) return;
        ClearRecoveryPreview();
        RecoverySummary.Text = "Measuring the cache…";
        RecoveryOutcome.Text = "";
        await RunRecoveryOperation(async cancellationToken =>
        {
            var preview = await Task.Run(() => recovery.PreviewAsync(choice.Tool, selected, cancellationToken), cancellationToken);
            recoveryPreview = preview;
            RecoveryItems.ItemsSource = preview.Inventory.Items;
            var hostNote = choice.Tool == RecoveryTool.Docker
                ? $"Windows free space will be observed on {preview.WindowsDrive}. Docker's cache estimate is inside its Linux engine."
                : $"Windows free space will be observed on {preview.WindowsDrive}.";
            RecoverySummary.Text = $"{preview.Inventory.Target}\n{preview.Inventory.Items.Count:N0} eligible · " +
                $"{ByteSizeConverter.Format(preview.EstimatedBytes)} estimated · {preview.Inventory.Excluded:N0} excluded · " +
                $"{preview.Inventory.Unreadable:N0} unreadable\n{RecoveryService.Consequence(choice.Tool)} {hostNote}";
        });
    }

    private async void ApplyRecovery(object sender, RoutedEventArgs e)
    {
        if (!ApplyRecoveryButton.IsEnabled || recoveryPreview is not { } preview || preview.Root != scope?.Root) return;
        var approve = MessageBox.Show(this, $"Permanently remove the {preview.Inventory.Items.Count:N0} reviewed cache item(s)?\n\n" +
            $"{RecoveryService.Consequence(preview.Tool)}\n\nEstimated reduction {ByteSizeConverter.Format(preview.EstimatedBytes)}.",
            RecoveryService.Name(preview.Tool), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (approve != MessageBoxResult.Yes || !ApplyRecoveryButton.IsEnabled || recoveryPreview != preview ||
            preview.Root != scope?.Root) return;
        ClearRecoveryPreview();
        RecoverySummary.Text = "Rechecking reviewed items and measuring the result…";
        RecoveryOutcome.Text = "";
        await RunRecoveryOperation(async cancellationToken =>
        {
            var result = await Task.Run(() => recovery.ApplyAsync(preview, cancellationToken), cancellationToken);
            RecoverySummary.Text = $"Saved to Timeline · {result.Provider}";
            RecoveryOutcome.Text = $"{result.State} · Estimated {ByteSizeConverter.Format(result.EstimatedBytes)} · " +
                $"Cache reduction {FormatChange(result.TargetChange)} · Windows free change on {result.WindowsDrive} " +
                $"{FormatChange(result.WindowsFreeChange)}\n{result.Detail}";
            await LoadRecoveryHistory();
        });
    }

    private async Task RunRecoveryOperation(Func<CancellationToken, Task> operation)
    {
        using var source = new CancellationTokenSource();
        recoveryCancellation = source;
        var task = RunAsync();
        activeRecovery = task;
        SetScanning(false);
        try { await task; }
        catch (OperationCanceledException)
        {
            RecoverySummary.Text = source.IsCancellationRequested ? "Recovery cancelled." : "The tool did not respond in time.";
        }
        catch (Exception ex) { RecoverySummary.Text = ex.Message; }
        finally
        {
            recoveryCancellation = null;
            activeRecovery = null;
            SetScanning(false);
            SchedulePendingDriveRefresh();
        }

        async Task RunAsync()
        {
            await Task.Yield();
            await operation(source.Token);
        }
    }

    private void CancelRecovery(object sender, RoutedEventArgs e)
    {
        recoveryCancellation?.Cancel();
        CancelRecoveryButton.IsEnabled = false;
    }

    private async Task LoadRecoveryHistory()
    {
        var current = scope;
        var results = current is null ? [] : await Task.Run(() => store.Recoveries(current.Root));
        if (scope == current) RecoveryHistory.ItemsSource = results;
    }

    private static string FormatChange(long? bytes) => bytes is { } value ? SignedBytes(value) : "—";
    private static string FormatBytes(long? bytes) => bytes is { } value ? ByteSizeConverter.Format(value) : "—";

    private static SnapshotChange[] ToBaselineEvidence(IEnumerable<StorageEntry> paths) =>
        paths.Select(path => new SnapshotChange("Indexed", null, path.Path, path.AllocatedBytes, null)).ToArray();

    private sealed record ToolChoice(RecoveryTool Tool)
    {
        public override string ToString() => RecoveryService.Name(Tool);
    }
}

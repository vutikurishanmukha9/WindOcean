using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace Windocean;

public partial class Dashboard
{
    private int virtualDiskRevision;

    private async Task LoadVirtualDisks()
    {
        var revision = ++virtualDiskRevision;
        var scan = displayedScan;
        var selection = (VirtualDiskRows.SelectedItem as VirtualDiskFinding)?.Path;
        VirtualDiskRows.ItemsSource = null;
        VirtualDiskRows.Visibility = VirtualDockerPreview.Visibility = VirtualDiskNote.Visibility = Visibility.Collapsed;
        VirtualDiskSummary.Text = scan is null ? "Run a scan to find WSL and Docker virtual disks." : "Reading virtual disk measurements.";
        if (scan is null) return;

        try
        {
            var snapshot = await Task.Run(() => store.ReadVirtualDisks(scan.Id));
            if (revision != virtualDiskRevision || displayedScan?.Id != scan.Id || closing) return;
            if (snapshot is null)
            {
                VirtualDiskSummary.Text = "Run a fresh scan to record virtual disk allocation for this location.";
                return;
            }
            if (snapshot.Disks.Count == 0)
            {
                VirtualDiskSummary.Text = scan.Issues > 0 || scan.ReparsePoints > 0
                    ? "No virtual disks were found in the measured paths. Check the skipped or unreadable paths below."
                    : "No virtual disks were found in this scan. To check another location, choose its folder and scan it.";
                return;
            }

            var baseline = DateTimeOffset.TryParse(snapshot.BaselineFinishedAt, CultureInfo.InvariantCulture, out var finished)
                ? $" Compared with the scan from {finished.ToLocalTime():g}." : "";
            VirtualDiskSummary.Text = "Windows allocation shows the space occupied by the disk file." + baseline +
                (snapshot.ComparisonNote is { } note ? $" {note}" : "");
            VirtualDiskRows.ItemsSource = snapshot.Disks;
            VirtualDiskRows.SelectedItem = snapshot.Disks.FirstOrDefault(row =>
                row.Path.Equals(selection, StringComparison.OrdinalIgnoreCase)) ?? snapshot.Disks[0];
            VirtualDiskRows.Visibility = VirtualDiskNote.Visibility = Visibility.Visible;
            VirtualDockerPreview.Visibility = snapshot.Disks.Any(row => row.Owner == VirtualDiskDiscovery.Docker)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.Data.DataException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not load virtual disks: {0}", ex);
            if (revision == virtualDiskRevision && !closing) VirtualDiskSummary.Text = "Could not read virtual disk measurements for this scan.";
        }
    }

    private void VirtualDiskSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VirtualDiskDetails is null) return;
        var disk = VirtualDiskRows.SelectedItem as VirtualDiskFinding;
        VirtualDiskDetails.Visibility = disk is null ? Visibility.Collapsed : Visibility.Visible;
        VirtualDiskPath.Text = disk?.Path ?? "";
        VirtualDiskSource.Text = disk?.Source ?? "";
        ShowVirtualDisk.Visibility = disk?.FileBytes is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RevealVirtualDisk(object sender, RoutedEventArgs e)
    {
        if (VirtualDiskRows.SelectedItem is VirtualDiskFinding { FileBytes: not null } disk)
            RevealPath(disk.Path, directory: false);
    }

    private void OpenDockerPreview(object sender, RoutedEventArgs e)
    {
        RecoveryToolChoice.SelectedIndex = (int)RecoveryTool.Docker;
        Navigation.SelectedItem = RecoveryTab;
    }
}

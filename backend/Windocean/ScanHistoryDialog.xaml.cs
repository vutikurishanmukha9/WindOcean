using System.Windows;

namespace Windocean;

public partial class ScanHistoryDialog : Window
{
    internal ScanHistoryDialog(Window owner, string location, int count, HistoryPoint? selected, bool needsFreshScan)
    {
        InitializeComponent();
        Owner = owner;
        Resources.MergedDictionaries.Add(owner.Resources);

        var clearing = selected is null;
        var scans = count == 1 ? "1 saved scan" : $"{count:N0} saved scans";
        Title = clearing ? "Clear scan history" : "Delete saved scan";
        Heading.Text = clearing ? $"Clear {scans}?" : "Delete this saved scan?";
        ScanLocation.Text = location;
        if (selected is not null)
        {
            ScanTime.Text = selected.LocalFinishedAt.ToString("F");
            ScanTimeDetails.Visibility = Visibility.Visible;
        }

        ImpactDescription.Text = clearing
            ? "This permanently removes the saved scans and their comparisons. Your files stay on disk."
            : "This permanently removes the saved scan and any comparisons that use it. Your files stay on disk.";
        FreshScanHint.Visibility = needsFreshScan ? Visibility.Visible : Visibility.Collapsed;
        ConfirmHistoryAction.Content = clearing ? "Clear history" : "Delete scan";
    }

    private void Accept(object sender, RoutedEventArgs e) => DialogResult = true;
}

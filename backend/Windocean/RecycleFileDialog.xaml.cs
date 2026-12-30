using System.Windows;

namespace Windocean;

internal sealed record RecycleReviewItem(StorageEntry File, string? Restriction, RecycleResult? Result = null)
{
    public string Status => Result?.Outcome switch
    {
        RecycleOutcome.Moved => "Moved to Recycle Bin",
        RecycleOutcome.Cancelled => "Cancelled",
        RecycleOutcome.Skipped => Result.Value.Detail is { } reason ? $"Skipped. {reason}" : "Skipped",
        RecycleOutcome.Failed => $"Failed. {Result.Value.Detail}",
        _ => Restriction ?? "Eligible for the Recycle Bin"
    };
}

public partial class RecycleFileDialog : Window
{
    internal RecycleFileDialog(Window owner, IReadOnlyList<RecycleReviewItem> items, StorageUnits units, bool showResults = false)
    {
        InitializeComponent();
        Owner = owner;
        Resources.MergedDictionaries.Add(owner.Resources);

        Files.ItemsSource = items.Select(item => new
        {
            item.File, item.Status,
            Allocation = item.File.LocalAllocatedBytes is { } size ? ByteSizeConverter.Format(size, units) : "Unknown"
        }).ToArray();
        var counted = items.Where(item => showResults ? item.Result?.Outcome == RecycleOutcome.Moved : item.Restriction is null)
            .ToArray();
        var allocation = ByteSizeConverter.Format(counted.Sum(item => item.File.AllocatedBytes), units);
        if (showResults)
        {
            Title = Heading.Text = "Recycle Bin results";
            Explanation.Text = counted.Length == 0 ? "WindOcean couldn’t confirm a move for any selected file." :
                "You can restore the moved files from the Windows Recycle Bin. They may still use space on this drive.";
            Total.Text = $"{counted.Length:N0} moved · {allocation} of allocation from the last scan";
        }
        else if (counted.Length > 0)
        {
            Heading.Text = counted.Length == 1 ? "Move this file to the Recycle Bin?" :
                $"Move {counted.Length:N0} files to the Recycle Bin?";
            Explanation.Text = counted.Length == items.Count
                ? "You can restore the files from Windows. They may still use space on this drive."
                : "WindOcean will skip the items marked unavailable. You can restore the moved files from Windows.";
            Total.Text = $"Eligible allocation at last scan · {allocation}";
            return;
        }
        else
        {
            Title = Heading.Text = "Files unavailable for recycling";
            Explanation.Text = "Review the reason next to each selected item.";
            Total.Visibility = Visibility.Collapsed;
        }

        ConfirmRecycle.Visibility = Visibility.Collapsed;
        CancelRecycle.Content = "Close";
        CancelRecycle.Margin = new Thickness(0);
    }

    private void Accept(object sender, RoutedEventArgs e) => DialogResult = true;
}

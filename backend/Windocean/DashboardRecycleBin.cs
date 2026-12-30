using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using Path = System.IO.Path;

namespace Windocean;

public partial class Dashboard
{
    private IReadOnlyList<RecycledItem>? recycledItems;
    private Task? activeRecycleRestore;
    private RecycledItem? pendingRecycleRestore;
    private bool readingRecycleBin;

    private async void RefreshRecycleBin(object sender, RoutedEventArgs e) => await LoadRecycleBin();

    private async Task LoadRecycleBin(string? notice = null)
    {
        if (readingRecycleBin || activeRecycleRestore is not null || closing) return;
        readingRecycleBin = true;
        pendingRecycleRestore = null;
        RecycleBinStatus.Text = "Reading the Windows Recycle Bin…";
        UpdateRecycleBinSelection();
        try
        {
            var items = await WindowsRecycleBin.ReadContentsAsync();
            if (closing) return;
            recycledItems = items;
            var view = CollectionViewSource.GetDefaultView(items);
            view.Filter = MatchesRecycleBinSearch;
            RecycleBinItems.ItemsSource = view;
            UpdateRecycleBinSummary();
            RecycleBinStatus.Text = notice ?? "";
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Could not read the Windows Recycle Bin: {0}", ex);
            if (closing) return;
            recycledItems = null;
            RecycleBinItems.ItemsSource = null;
            RecycleBinSummary.Text = "Recycle Bin contents unavailable";
            RecycleBinStatus.Text = (notice is null ? "" : notice + " ") + "Try Refresh or open the Recycle Bin in Windows.";
        }
        finally
        {
            readingRecycleBin = false;
            if (!closing)
            {
                UpdateRecycleBinSelection();
                UpdateRecycleBinEmptyState();
            }
        }
    }

    private bool MatchesRecycleBinSearch(object value)
    {
        if (value is not RecycledItem item) return false;
        var query = RecycleBinSearch.Text.Trim();
        return item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
            item.OriginalFolder?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
    }

    private void RecycleBinSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (RecycleBinItems?.ItemsSource is not System.ComponentModel.ICollectionView view) return;
        view.Refresh();
        UpdateRecycleBinEmptyState();
    }

    private void UpdateRecycleBinSummary()
    {
        if (recycledItems is not { } items) return;
        var knownBytes = items.Where(item => item.Bytes.HasValue).Select(item => item.Bytes!.Value).ToArray();
        var count = items.Count == 1 ? "1 item" : $"{items.Count:N0} items";
        RecycleBinSummary.Text = knownBytes.Length == items.Count ? $"{count} · {FormatSize(knownBytes.Sum())} total item size"
            : knownBytes.Length == 0 ? $"{count} · Item sizes unavailable"
            : $"{count} · {FormatSize(knownBytes.Sum())} in items with known sizes";
    }

    private void UpdateRecycleBinEmptyState() => RecycleBinEmpty.Text = recycledItems?.Count switch
    {
        0 => "The Recycle Bin is empty.",
        > 0 when RecycleBinItems.Items.IsEmpty => "No items match your search.",
        _ => ""
    };

    private void RecycleBinSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        pendingRecycleRestore = null;
        UpdateRecycleBinSelection();
    }

    private void UpdateRecycleBinSelection()
    {
        if (RecycleBinRestore is null) return;
        var item = RecycleBinItems.SelectedItem as RecycledItem;
        var canRestore = item?.Identity is not null && !readingRecycleBin && !HasActiveOperation && !closing;
        RecycleBinRestore.IsEnabled = canRestore && pendingRecycleRestore is null;
        RecycleBinRefresh.IsEnabled = !readingRecycleBin && activeRecycleRestore is null;
        RecycleBinConfirmRestore.IsEnabled = canRestore;
        RecycleBinConfirmation.Visibility = pendingRecycleRestore is null ? Visibility.Collapsed : Visibility.Visible;
        RecycleBinSelection.Text = activeRecycleRestore is not null ? "Waiting for Windows to process the restore…" : item switch
        {
            null => "Select an item to restore it.",
            { Identity: null } => "Windows did not provide enough information to restore this item here.",
            _ when pendingRecycleRestore is not null => $"Restore {item.Name} to {item.OriginalFolder}?",
            _ => $"{item.Name} · {item.OriginalFolder}"
        };
    }

    private void ReviewRecycleBinRestore(object sender, RoutedEventArgs e)
    {
        if (!RecycleBinRestore.IsEnabled || RecycleBinItems.SelectedItem is not RecycledItem item) return;
        pendingRecycleRestore = item;
        UpdateRecycleBinSelection();
        RecycleBinCancelRestore.Focus();
    }

    private void CancelRecycleBinRestore(object sender, RoutedEventArgs e)
    {
        pendingRecycleRestore = null;
        UpdateRecycleBinSelection();
        RecycleBinRestore.Focus();
    }

    private async void ConfirmRecycleBinRestore(object sender, RoutedEventArgs e)
    {
        if (!RecycleBinConfirmRestore.IsEnabled || pendingRecycleRestore is not { } item ||
            !ReferenceEquals(item, RecycleBinItems.SelectedItem)) return;
        pendingRecycleRestore = null;
        var task = WindowsRecycleBin.RestoreAsync(item, new WindowInteropHelper(this).Handle);
        activeRecycleRestore = task;
        SetScanning(false);
        string notice;
        try
        {
            notice = (await task) switch
            {
                RestoreRecycledItemOutcome.Requested => "Restore requested. Check the original folder for the item.",
                RestoreRecycledItemOutcome.Cancelled => "Restore cancelled.",
                _ => "This copy is no longer available in the Recycle Bin."
            };
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Windows could not restore the selected Recycle Bin item: {0}", ex);
            notice = "Windows couldn't complete the restore. Try opening the Recycle Bin in Windows.";
        }
        finally
        {
            activeRecycleRestore = null;
            if (!closing)
            {
                SetScanning(false);
                SchedulePendingDriveRefresh();
            }
        }
        await LoadRecycleBin(notice);
        if (!closing && RecycleBinTab.IsSelected && !IsKeyboardFocusWithin) RecycleBinRefresh.Focus();
    }

    private void OpenWindowsRecycleBin(object sender, RoutedEventArgs e)
    {
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            using var process = Process.Start(new ProcessStartInfo(explorer, "shell:RecycleBinFolder") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Could not open the Windows Recycle Bin: {0}", ex);
            RecycleBinStatus.Text = "Couldn't open the Windows Recycle Bin. Open it from the Windows desktop.";
        }
    }
}

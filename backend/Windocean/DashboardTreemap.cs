using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Windocean;

public partial class Dashboard
{
    private const int TreemapLimit = 24;
    private const int PreviewFolders = 6;
    private const int PreviewLimit = 8;
    private const string MapInstructions = "Select a folder to open it or a file to locate it in the list.";
    private static readonly Brush[] FolderColors = new[] { "#11575A", "#2B5D50", "#285974", "#36566A" }
        .Select(BrushFor).ToArray();
    private static readonly Brush[] PreviewColors = new[] { "#286A70", "#326666", "#376980", "#3B695A" }
        .Select(BrushFor).ToArray();
    private static readonly Brush[] DetailColors = new[] { "#234F67", "#377466", "#395E86", "#416A70" }
        .Select(BrushFor).ToArray();
    private static readonly Brush FileColor = BrushFor("#514F79");
    private static readonly Brush OtherColor = BrushFor("#485D5C");
    private TreemapContents? mapContents;
    private int mapRevision;

    private sealed record MapTile(StorageEntry? Entry, long Bytes);
    private sealed record MapTarget(long FolderId, long? EntryId);

    private TreemapContents? ReadTreemap(string scanId, long directoryId) =>
        store.Treemap(scanId, directoryId, TreemapLimit, PreviewFolders, PreviewLimit);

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
            var contents = await Task.Run(() => ReadTreemap(scan.Id, directoryId));
            if (revision == mapRevision && scan == displayedScan && scan.Root == scope?.Root)
                ShowTreemap(contents);
        }
        catch (Exception ex) { if (revision == mapRevision) Status.Text = ex.Message; }
    }

    private void ShowTreemap(TreemapContents? contents)
    {
        mapContents = contents;
        MapPath.Text = contents?.Directory.Path ?? "No completed scan";
        MapPath.ToolTip = contents?.Directory.Path;
        BrowseMap.IsEnabled = contents is not null;
        MapUp.IsEnabled = contents?.Directory.ParentId > 0;
        MapSummary.Text = contents is null ? "" :
            $"{FormatSize(contents.Directory.AllocatedBytes)} indexed · Tile area shows allocated space";
        ResetMapDetails();
        DrawTreemap();
    }

    private void DrawTreemap(object sender, SizeChangedEventArgs e) => DrawTreemap();

    private void DrawTreemap()
    {
        var hadFocus = Treemap.IsKeyboardFocusWithin;
        var selected = hadFocus && Keyboard.FocusedElement is FrameworkElement element ? element.Tag as MapTarget : null;
        Treemap.Children.Clear();
        var hasEntries = mapContents is { Entries.Count: > 0 };
        MapPlaceholder.Visibility = hasEntries ? Visibility.Collapsed : Visibility.Visible;
        MapPlaceholder.Text = mapContents is null ? "Scan a drive or folder to see how its files use space."
            : "This folder has no indexed allocation to display.";
        if (!hasEntries || Treemap.ActualWidth < 1 || Treemap.ActualHeight < 1) return;

        PaintMapLevel(mapContents!, new(0, 0, Treemap.ActualWidth, Treemap.ActualHeight), depth: 0);
        if (hadFocus)
        {
            var buttons = Treemap.Children.OfType<Button>();
            var target = buttons.FirstOrDefault(button => Equals(button.Tag, selected)) ?? buttons.FirstOrDefault();
            target?.Focus();
        }
    }

    private void PaintMapLevel(TreemapContents contents, Rect bounds, int depth)
    {
        if (!TreemapLayout.IsDrawable(bounds)) return;
        var tiles = new List<MapTile>();
        var other = contents.RemainingBytes;
        var allocated = contents.Entries.Where(entry => entry.AllocatedBytes > 0);
        var total = allocated.Sum(entry => (double)entry.AllocatedBytes) + other;
        if (total <= 0) return;
        var minimumBytes = total * (280 / bounds.Width / bounds.Height);
        foreach (var entry in allocated)
        {
            if (entry.AllocatedBytes < minimumBytes) other += entry.AllocatedBytes;
            else tiles.Add(new(entry, entry.AllocatedBytes));
        }
        if (other > 0) tiles.Add(new(null, other));
        tiles = tiles.OrderByDescending(tile => tile.Bytes).ToList();
        var rectangles = TreemapLayout.Squarify(tiles.Select(tile => tile.Bytes).ToArray(), bounds);
        var palette = depth switch { 0 => FolderColors, 1 => PreviewColors, _ => DetailColors };
        for (var index = 0; index < tiles.Count; index++)
        {
            var tile = tiles[index];
            var rectangle = rectangles[index];
            if (!TreemapLayout.IsDrawable(rectangle)) continue;
            rectangle.Inflate(-Math.Min(1.5, rectangle.Width / 8), -Math.Min(1.5, rectangle.Height / 8));
            var color = tile.Entry?.Kind switch
            {
                "directory" => palette[index % palette.Length],
                "file" => FileColor,
                _ => OtherColor
            };
            if (rectangle.Width >= 160 && rectangle.Height >= 110 && tile.Entry is { } folder &&
                contents.Previews.TryGetValue(folder.Id, out var children) && children.Entries.Count > 0)
            {
                const double headerHeight = 36, padding = 4;
                PlaceMapVisual(new Border
                {
                    Background = MapColor(color),
                    CornerRadius = new CornerRadius(7),
                    IsHitTestVisible = false
                }, rectangle);
                AddMapButton(contents.Directory, tile, total,
                    new(rectangle.Left + padding, rectangle.Top + padding, rectangle.Width - 2 * padding, headerHeight),
                    color, isHeader: true);
                PaintMapLevel(children, new(rectangle.Left + padding, rectangle.Top + headerHeight + padding,
                    rectangle.Width - 2 * padding, rectangle.Height - headerHeight - 2 * padding), depth + 1);
            }
            else AddMapButton(contents.Directory, tile, total, rectangle, color, isHeader: false);
        }
    }

    private void AddMapButton(StorageEntry directory, MapTile tile, double total, Rect bounds, Brush color, bool isHeader)
    {
        var name = tile.Entry?.Name ?? "Other indexed items";
        var bytes = FormatSize(tile.Bytes);
        var share = (total > 0 ? tile.Bytes / total : 0).ToString("P1", CultureInfo.CurrentCulture);
        var path = tile.Entry?.Path ?? directory.Path;
        var kind = tile.Entry?.Kind == "directory" ? "Folder" : "File";
        var label = tile.Entry is null ? name : $"{kind}: {name}";
        var detail = $"{label} · {bytes} · {share} of {directory.Name}";
        var tooltip = $"{detail}\n{path}";
        var button = new Button
        {
            Style = (Style)FindResource("MapTile"),
            Foreground = SystemParameters.HighContrast ? SystemColors.HighlightTextBrush : Brushes.White,
            Background = MapColor(color),
            Cursor = Cursors.Hand,
            Padding = isHeader ? new Thickness(7, 4, 7, 8) : new Thickness(bounds.Width >= 110 ? 9 : 5, 5, 5, 4),
            Content = MapLabel(name, bytes, share, bounds, isHeader),
            ToolTip = tooltip,
            Tag = new MapTarget(directory.Id, tile.Entry?.Id)
        };
        AutomationProperties.SetName(button, detail);
        AutomationProperties.SetHelpText(button, path);
        button.MouseEnter += (_, _) => DescribeTile();
        button.MouseLeave += (_, _) => { if (!button.IsKeyboardFocused) ResetMapDetails(); };
        button.IsKeyboardFocusedChanged += (_, _) =>
        {
            if (button.IsKeyboardFocused) DescribeTile();
            else if (!button.IsMouseOver) ResetMapDetails();
        };
        button.Click += async (_, _) =>
        {
            if (displayedScan?.Root != scope?.Root) return;
            if (tile.Entry is { Kind: "directory" } folder) await LoadTreemap(folder.Id);
            else if (tile.Entry is { } file && displayedScan is { } scan &&
                     deletedFiles.TryGetValue(scan.Id, out var removed) && removed.Contains(file.Id))
                Status.Text = $"{file.Name} was deleted after this scan.";
            else await BrowseFolder(directory.Id, tile.Entry?.Id);
        };
        PlaceMapVisual(button, bounds);

        void DescribeTile()
        {
            MapDetails.Text = detail;
            MapDetails.ToolTip = tooltip;
        }
    }

    private static FrameworkElement? MapLabel(string name, string bytes, string share, Rect bounds, bool isHeader)
    {
        if (bounds.Width < 38 || bounds.Height < 27) return null;
        var title = new TextBlock
        {
            Text = name,
            FontSize = bounds.Width >= 130 ? 14 : 11,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        if (isHeader)
        {
            var line = new DockPanel();
            var size = new TextBlock
            {
                Text = bounds.Width >= 210 ? $"{bytes} · {share}" : bytes,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            DockPanel.SetDock(size, Dock.Right);
            line.Children.Add(size);
            line.Children.Add(title);
            return line;
        }
        if (bounds.Height < 44) return title;
        var body = new StackPanel();
        body.Children.Add(title);
        body.Children.Add(new TextBlock
        {
            Text = bounds.Width >= 135 ? $"{bytes} · {share}" : bytes,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        return body;
    }

    private void PlaceMapVisual(FrameworkElement element, Rect bounds)
    {
        if (!TreemapLayout.IsDrawable(bounds)) return;
        element.Width = bounds.Width;
        element.Height = bounds.Height;
        Canvas.SetLeft(element, bounds.Left);
        Canvas.SetTop(element, bounds.Top);
        Treemap.Children.Add(element);
    }

    private static Brush MapColor(Brush color) => SystemParameters.HighContrast ? SystemColors.HighlightBrush : color;

    private void ResetMapDetails()
    {
        MapDetails.Text = mapContents?.Entries.Count > 0 ? MapInstructions : "";
        MapDetails.ToolTip = null;
    }
}

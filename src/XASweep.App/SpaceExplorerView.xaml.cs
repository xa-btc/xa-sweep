using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using XASweep.Core;

namespace XASweep.App;

public partial class SpaceExplorerView : UserControl
{
    private StorageScanReport? report;
    private Dictionary<string, StorageDirectory> directories = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, StorageDirectory[]> children = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> labels = new(StringComparer.OrdinalIgnoreCase);
    private List<SpaceRow> currentRows = [];
    private List<SpaceRow> blocks = [];
    public string? CurrentPath { get; private set; }
    public StorageScanReport? Report => report;
    public int DisplayedChildCount => currentRows.Count;
    private static readonly string[] Palette = ["#315D99", "#276F80", "#60539C", "#92613A", "#33745E", "#7C486F", "#4B6485", "#506C3D"];

    public SpaceExplorerView() { InitializeComponent(); }

    public void SetLabels(IEnumerable<SweepProject> projects)
    {
        labels = new(StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects)
        {
            try { if (!string.IsNullOrWhiteSpace(project.RootPath) && Path.IsPathFullyQualified(project.RootPath)) labels.TryAdd(Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.RootPath)), project.Name); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { }
        }
    }

    public void SetReport(StorageScanReport? value)
    {
        report = value;
        directories = value?.Directories.ToDictionary(d => d.Path, StringComparer.OrdinalIgnoreCase) ?? new(StringComparer.OrdinalIgnoreCase);
        children = value?.Directories.Where(d => d.ParentPath != null).GroupBy(d => d.ParentPath!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.Bytes).ToArray(), StringComparer.OrdinalIgnoreCase) ?? new(StringComparer.OrdinalIgnoreCase);
        Coverage.Text = value == null ? "No scan yet." : $"{(value.Complete ? "Complete metadata traversal" : "Scan has coverage limits — inspect the notes below")}\n{value.FileCount:N0} files · {value.DirectoryCount:N0} directories\nStarted: {value.StartedUtc.ToLocalTime():g}\nFinished: {value.FinishedUtc.ToLocalTime():g}\n\nSizes are logical file lengths. Compression, sparse files and hard links can differ from allocated disk space. Drive used/free space comes from Windows and includes content the scan cannot read. Links and cloud placeholders are skipped. No file content is hashed for a drive scan.\n\nLargest-file details are bounded; folder totals include other counted files.\n\n" + string.Join("\n", value.Warnings);
        if (value != null)
        {
            Coverage.Text += $"\n\nSkipped files: {value.SkippedFiles:N0}\nSkipped directories: {value.SkippedDirectories:N0}\nAdditional warnings suppressed: {value.SuppressedWarnings:N0}\nFile detail limited: {value.FileDetailsTruncated}\nScan limit reached: {value.LimitReached}";
            Navigate(value.Root);
        }
        else { CurrentPath = null; currentRows = []; blocks = []; ChildrenGrid.ItemsSource = LargestGrid.ItemsSource = null; Breadcrumb.Text = "Choose a drive or folder to explore its storage."; LocationSummary.Text = "Folder totals and largest files"; UpButton.IsEnabled = false; SelectionDetails.Text = "Click a folder block to explore after scanning."; DrawMap(); }
    }

    public bool Navigate(string path)
    {
        if (report == null || !directories.TryGetValue(path, out var folder)) return false;
        CurrentPath = folder.Path;
        Breadcrumb.Text = folder.Path;
        UpButton.IsEnabled = folder.ParentPath != null && directories.ContainsKey(folder.ParentPath);
        LocationSummary.Text = folder.Complete ? $"{MainWindow.Size(folder.Bytes)} · {folder.FileCount:N0} files" : $"{MainWindow.Size(folder.Bytes)} observed · {folder.FileCount:N0} files observed · Partial";
        currentRows = (children.GetValueOrDefault(path) ?? []).Select(d => new SpaceRow(d.Path, labels.GetValueOrDefault(Path.TrimEndingDirectorySeparator(d.Path)) ?? d.Name, "Folder", d.Bytes, d.FileCount, d.Bytes * 100d / Math.Max(1, folder.Bytes), true, d.Complete)).ToList();
        currentRows.AddRange(folder.LargestFiles.Select(f => new SpaceRow(f.Path, f.Name, "File", f.Bytes, 1, f.Bytes * 100d / Math.Max(1, folder.Bytes), false)));
        if (folder.OtherFileCount > 0) currentRows.Add(new(folder.Path, $"Other files ({folder.OtherFileCount:N0})", "Summary", folder.OtherFileBytes, folder.OtherFileCount, folder.OtherFileBytes * 100d / Math.Max(1, folder.Bytes), false, folder.Complete));
        currentRows = currentRows.OrderByDescending(r => r.Bytes).ThenBy(r => r.Name).ToList();
        ChildrenGrid.ItemsSource = currentRows;
        var prefix = path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        LargestGrid.ItemsSource = report.Directories.Where(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase) || d.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).SelectMany(d => d.LargestFiles).Concat(report.LargestFiles.Where(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase).OrderByDescending(f => f.Bytes).Take(100).Select(f => new { f.Path, f.Bytes, Size = MainWindow.Size(f.Bytes), f.LastWriteUtc }).ToArray();
        blocks = currentRows.Where(r => r.Bytes > 0).Take(30).ToList();
        var remaining = currentRows.Where(r => r.Bytes > 0).Skip(30).ToArray();
        if (remaining.Length > 0) blocks.Add(new(path, $"{remaining.Length:N0} smaller items", "Summary", remaining.Sum(r => r.Bytes), remaining.Sum(r => r.Files), remaining.Sum(r => r.Percent), false, remaining.All(row => row.Complete)));
        SelectionDetails.Text = "Click a folder block to open it. Select a file for its full path; nothing is modified.";
        DrawMap();
        return true;
    }

    private void DrawMap()
    {
        MapCanvas.Children.Clear();
        EmptyMap.Visibility = blocks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyMap.Text = report == null || CurrentPath == null || !directories.TryGetValue(CurrentPath, out var currentFolder)
            ? "Scan a drive, folder or project to build the space map."
            : !currentFolder.Complete
                ? currentFolder.FileCount == 0 ? "Partial scan: no files were inventoried here. This does not establish that the folder is empty." : "Partial scan: inventoried files total 0 B. Unvisited content may still use space."
                : currentFolder.FileCount == 0 ? "No files were found in this folder. Any empty subfolders remain available in the list." : $"The {currentFolder.FileCount:N0} inventoried files total 0 B. Files remain available in the list.";
        foreach (var box in TreemapLayout.Arrange(blocks.Select(b => b.Bytes).ToArray(), MapCanvas.ActualWidth, MapCanvas.ActualHeight))
        {
            var row = blocks[box.Index];
            var stack = new StackPanel { Margin = new Thickness(10), IsHitTestVisible = false };
            if (box.Width > 64 && box.Height > 35)
            {
                stack.Children.Add(new TextBlock { Text = row.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap });
                if (box.Height > 65) stack.Children.Add(new TextBlock { Text = row.Size + " · " + row.PercentText, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 5, 0, 0), FontSize = 12 });
                if (box.Height > 95 && row.IsDirectory) stack.Children.Add(new TextBlock { Text = $"{row.Files:N0} files  →", Opacity = .75, FontSize = 11, Margin = new Thickness(0, 7, 0, 0) });
            }
            var border = new Border { Width = Math.Max(0, box.Width - 3), Height = Math.Max(0, box.Height - 3), Background = (Brush)new BrushConverter().ConvertFromString(Palette[box.Index % Palette.Length])!, CornerRadius = new CornerRadius(5), Child = stack, Cursor = Cursors.Hand, ToolTip = row.Details };
            border.MouseLeftButtonUp += (_, _) => { if (row.IsDirectory) Navigate(row.Path); else { SelectionDetails.Text = row.Details; ChildrenGrid.SelectedItem = row; ChildrenGrid.ScrollIntoView(row); SpaceTabs.SelectedIndex = 0; } };
            Canvas.SetLeft(border, box.X); Canvas.SetTop(border, box.Y); MapCanvas.Children.Add(border);
        }
    }

    private void Map_SizeChanged(object sender, SizeChangedEventArgs e) => DrawMap();
    private void Up_Click(object sender, RoutedEventArgs e) { if (CurrentPath != null && directories[CurrentPath].ParentPath is { } parent) Navigate(parent); }
    private void Root_Click(object sender, RoutedEventArgs e) { if (report != null) Navigate(report.Root); }
    private void Child_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter && ChildrenGrid.SelectedItem is SpaceRow { IsDirectory: true } row) { Navigate(row.Path); e.Handled = true; } }
    private void Child_DoubleClick(object sender, MouseButtonEventArgs e) { if (ChildrenGrid.SelectedItem is SpaceRow { IsDirectory: true } row) Navigate(row.Path); }
    private void Child_Selected(object sender, SelectionChangedEventArgs e) { if (ChildrenGrid.SelectedItem is SpaceRow row) SelectionDetails.Text = row.Details; }
    private void Largest_Selected(object sender, SelectionChangedEventArgs e) { if (LargestGrid.SelectedItem is { } item) SelectionDetails.Text = item.GetType().GetProperty("Path")?.GetValue(item)?.ToString(); }

    public sealed record SpaceRow(string Path, string Name, string Kind, long Bytes, long Files, double Percent, bool IsDirectory, bool Complete = true)
    {
        public string Size => MainWindow.Size(Bytes) + (Complete ? "" : " observed");
        public string FilesText => $"{Files:N0}" + (Complete ? "" : " observed");
        public string Coverage => Complete ? IsDirectory ? "Complete" : "Observed" : "Partial";
        public string PercentText => $"{Percent:0.0}%";
        public string Details => $"{Path}\n{Size} · {FilesText} files · {PercentText} of this folder's observed size · {Coverage}" + (Complete ? "" : "\nCoverage is incomplete; observed zero does not establish an empty folder.");
    }
}

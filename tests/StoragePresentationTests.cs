using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using XASweep.App;
using XASweep.Core;
using Xunit;

namespace XASweep.Tests;

public sealed class StoragePresentationTests
{
    private const string Root = @"C:\SyntheticStorage";
    private static readonly DateTime Stamp = new(2026, 10, 25, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Tracked (publication unknown)")]
    [InlineData("Unavailable")]
    [InlineData("Not checked")]
    public void FileDetailsRetainExactGitEvidenceAndItsPublicationBoundary(string git)
    {
        var file = new FileEntry(Path.Combine(Root, "backups", "copy.cs"), @"backups\copy.cs", 19, Stamp, "Backups", git);
        var report = new ScanReport(Root, Stamp, Stamp, 19, 1, true, [], [file], [], [], []);
        var detail = Assert.Single(ProjectReviewModel.Create(report).Filter().Files).Details();
        Assert.Contains("Git: " + git, detail);
        Assert.Contains("does not establish publication or safe removal", detail);
    }

    [Fact]
    public void PartialStorageRowsKeepObservedValuesAndDrillDownExplainsCoverage()
    {
        RunSta(() =>
        {
            var partial = Directory("partial", Root, 0, 0, false);
            var observed = Directory("observed", Root, 11, 1, false);
            var empty = Directory("empty", Root, 0, 0, true);
            var root = new StorageDirectory(Root, null, "SyntheticStorage", 11, 1, 3, 0, 0, [], 0, 0, false);
            var view = new SpaceExplorerView { Width = 900, Height = 620 };
            view.SetReport(Report(root, partial, observed, empty));
            Render(view);
            var grid = (DataGrid)view.FindName("ChildrenGrid");
            var row = grid.Items.OfType<SpaceExplorerView.SpaceRow>().Single(item => item.Path == partial.Path);
            Assert.Equal(0, row.Bytes);
            Assert.Equal(0, row.Files);
            Assert.Equal("Partial", row.Coverage);
            Assert.Contains("observed", row.Size);
            Assert.Contains("observed", row.FilesText);
            grid.SelectedItem = row;
            Assert.Contains("does not establish an empty folder", ((TextBlock)view.FindName("SelectionDetails")).Text);
            Assert.True(view.Navigate(partial.Path));
            Assert.Contains("Partial", ((TextBlock)view.FindName("LocationSummary")).Text);
            Assert.Contains("no files were inventoried", ((TextBlock)view.FindName("EmptyMap")).Text);
            ((Button)view.FindName("UpButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Root, view.CurrentPath);
            Assert.True(view.Navigate(empty.Path));
            Assert.Contains("No files were found", ((TextBlock)view.FindName("EmptyMap")).Text);
            Assert.DoesNotContain("Partial", ((TextBlock)view.FindName("LocationSummary")).Text);
            view.SetReport(null);
            Assert.Contains("Scan a drive", ((TextBlock)view.FindName("EmptyMap")).Text);
        });
    }

    [Fact]
    public void ZeroLengthFilesHaveADifferentEmptyMapMessageFromAnEmptyFolder()
    {
        RunSta(() =>
        {
            var zero = new StorageFile(Path.Combine(Root, "zero.bin"), "zero.bin", 0, Stamp);
            var root = new StorageDirectory(Root, null, "SyntheticStorage", 0, 1, 0, 0, 1, [zero], 0, 0, true);
            var view = new SpaceExplorerView { Width = 900, Height = 620 };
            view.SetReport(Report(root));
            Render(view);
            Assert.Contains("1 inventoried files total 0 B", ((TextBlock)view.FindName("EmptyMap")).Text);
            Assert.Single(((DataGrid)view.FindName("ChildrenGrid")).Items.OfType<SpaceExplorerView.SpaceRow>());
        });
    }

    [Theory]
    [InlineData(960, 540)]
    [InlineData(800, 450)]
    public void DiscoveryPickerFitsScaledWorkAreaAndKeepsListScrollable(double width, double height)
    {
        RunSta(() =>
        {
            var projects = Enumerable.Range(0, 250).Select(index => new ProjectLocation($@"C:\Projects\Example-{index:D3}", "1. build.py")).ToList();
            var picker = new ProjectPicker(projects, new Rect(0, 0, width, height));
            Assert.InRange(picker.Width, 1, width - 24);
            Assert.InRange(picker.Height, 1, height - 24);
            var panel = Assert.IsType<DockPanel>(picker.Content);
            panel.Measure(new Size(picker.Width - 20, picker.Height - 40));
            panel.Arrange(new Rect(0, 0, picker.Width - 20, picker.Height - 40));
            panel.UpdateLayout();
            var list = Assert.Single(panel.Children.OfType<ListBox>());
            var analyze = Assert.Single(panel.Children.OfType<Button>());
            Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetVerticalScrollBarVisibility(list));
            Assert.True(list.ActualHeight > 0);
            Assert.False(analyze.IsEnabled);
            list.SelectedIndex = 249;
            Assert.True(analyze.IsEnabled);
            Assert.InRange(analyze.TranslatePoint(new Point(0, analyze.ActualHeight), panel).Y, 0, panel.ActualHeight);
            picker.Close();
        });
    }

    private static StorageDirectory Directory(string name, string parent, long bytes, long files, bool complete) => new(Path.Combine(parent, name), parent, name, bytes, files, 0, bytes, files, [], bytes, files, complete);
    private static StorageScanReport Report(params StorageDirectory[] directories) => new(Root, Stamp, Stamp, directories[0].Bytes, directories[0].FileCount, directories.Length, directories.All(item => item.Complete), false, false, 0, 0, [], 0, directories, [], null, false);
    private static void Render(FrameworkElement view)
    {
        view.Measure(new Size(view.Width, view.Height));
        view.Arrange(new Rect(0, 0, view.Width, view.Height));
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)view.Width, (int)view.Height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(view);
        Assert.Equal((int)view.Width, bitmap.PixelWidth);
    }
    private static void RunSta(Action work)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { work(); } catch (Exception error) { failure = error; } }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Storage presentation fixture did not finish.");
        if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}

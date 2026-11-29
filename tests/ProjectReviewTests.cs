using XASweep.App;
using XASweep.Core;
using Xunit;
using System.Windows;
using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;

namespace XASweep.Tests;

public sealed class ProjectReviewTests
{
    private const string Root = @"C:\ReviewFixture";
    private static readonly DateTime Stamp = new(2026, 10, 25, 12, 0, 0, DateTimeKind.Utc);
    private static FileEntry Entry(string relative, long bytes) => new(Path.Combine(Root, relative), relative, bytes, Stamp, Rules.Category(relative), "Not checked");
    private static ScanReport Report(List<FileEntry> files, List<Finding>? findings = null, bool complete = true) => new(Root, Stamp, Stamp, files.Sum(file => file.Bytes), files.Count, complete, [], files, findings ?? [], [], []);

    [Fact]
    public void AggregatesCountUniqueFilesInsteadOfRepeatedFindings()
    {
        var first = Entry(@"backups\old.zip", 400);
        var docs = Entry(@"docs\notes.md", 80);
        var findings = new List<Finding>
        {
            new(first.Path, first.Bytes, "Exact duplicate", "Same bytes", true, @"C:\ReviewFixture\current.zip", "abc", Stamp),
            new(first.Path, first.Bytes, "Retained history", "Keep history", false, null, null, Stamp)
        };
        var model = ProjectReviewModel.Create(Report([first, docs, first], findings));
        var view = model.Filter();
        Assert.Equal(2, model.FileCount);
        Assert.Equal(480, view.Root.Bytes);
        Assert.Equal(2, view.Root.FileCount);
        Assert.Equal(2, view.Root.FindingCount);
        Assert.Equal(1, view.Root.PreservedFileCount);
        Assert.Equal(80, view.Root.PreservedBytes);
        Assert.Contains("PRESERVED", view.Files.Single(file => file.RelativePath.EndsWith("notes.md")).Details());
        var duplicateDetails = view.Files.Single(file => file.RelativePath.EndsWith("old.zip")).Details();
        Assert.Contains("Retained / comparison copy: C:\\ReviewFixture\\current.zip", duplicateDetails);
        Assert.Contains("SHA-256: abc", duplicateDetails);
    }

    [Fact]
    public void FiltersKeepFullMatchingTotalsAndCorrectPreservationGroups()
    {
        var cache = Entry(@"build\cache.bin", 500);
        var source = Entry(@"src\code.cs", 90);
        var files = new List<FileEntry> { cache, source, Entry(@"docs\note.md", 50), Entry(@"xapr\private.bin", 25) };
        var model = ProjectReviewModel.Create(Report(files, [new(cache.Path, cache.Bytes, "Exact duplicate", "Same bytes", false, @"C:\keep\copy.bin", "hash", Stamp)]));
        Assert.Equal(75, model.PreservedBytes);
        Assert.Equal(500, model.Filter(search: "KEEP\\COPY").Root.Bytes);
        Assert.Equal(cache.Path, Assert.Single(model.Filter(search: "identical FILE contents").Files).Path);
        Assert.Single(model.Filter(category: "Documents & data").Files);
        Assert.Equal(3, model.Filter(kind: ProjectReviewModel.WithoutFindings).Files.Count);
        Assert.Single(model.Filter(kind: "Exact duplicate").Files);
        Assert.Empty(model.Filter(search: "not present").Files);
    }

    [Fact]
    public void FolderNodesAreSortedByAggregateBytesAndLoadOnlyExplicitPages()
    {
        var view = ProjectReviewModel.Create(Report([Entry(@"small\one.bin", 10), Entry(@"large\one.bin", 50), Entry(@"large\two.bin", 40), Entry("direct.bin", 500)])).Filter();
        var root = new ReviewTreeNode(view.Root, 1);
        Assert.Single(root.Children);
        Assert.True(root.Children[0].IsPlaceholder);
        root.IsExpanded = true;
        Assert.Equal("large", root.Children[0].Name);
        Assert.Equal(90, root.Children[0].Bytes);
        Assert.Equal(2, root.Children[0].FileCount);
        Assert.True(root.Children[^1].IsMore);
        Assert.Equal(2, root.RemainingChildCount);
        root.Children[^1].LoadMore();
        Assert.Equal("small", root.Children[1].Name);
        Assert.Equal(600, root.Bytes);
        root.Children[^1].LoadMore();
        Assert.Equal("direct.bin", root.Children[2].Name);
        Assert.Equal(0, root.RemainingChildCount);
        Assert.DoesNotContain(root.Children, node => node.IsMore);
    }

    [Fact]
    public void LargeFolderDoesNotCreateAllFilePresentationNodes()
    {
        var files = Enumerable.Range(0, 279000).Select(index => Entry($@"build\file-{index:D6}.bin", 1)).ToList();
        var view = ProjectReviewModel.Create(Report(files)).Filter();
        var root = new ReviewTreeNode(view.Root, 25) { IsExpanded = true };
        var build = root.Children.Single();
        Assert.Equal(279000, build.FileCount);
        Assert.Single(build.Children);
        build.IsExpanded = true;
        Assert.Equal(26, build.Children.Count);
        Assert.Equal(278975, build.RemainingChildCount);
        Assert.Equal(279000, view.Root.Bytes);
        Assert.Equal(279000, view.Files.Count);
    }

    [Fact]
    public void IncompleteInventoryAndCancellationRemainVisible()
    {
        var model = ProjectReviewModel.Create(Report([Entry("one.bin", 3)], complete: false));
        Assert.False(model.Filter().Complete);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => model.Filter(cancellationToken: cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => ProjectReviewModel.Create(Report([]), cancelled.Token));
    }

    [Fact]
    public void ReadOnlyControlDefaultsToTreeAndSupportsInspectionFiltersOnSta()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    var control = new ProjectReviewView { Width = 1100, Height = 650, MaxDisplayedFileChildren = 2 };
                    control.SetReport(Report([Entry(@"docs\note.md", 4), Entry(@"build\one.bin", 20), Entry(@"build\two.bin", 10)]));
                    await control.PresentationReady;
                    control.Measure(new Size(1100, 650));
                    control.Arrange(new Rect(0, 0, 1100, 650));
                    control.UpdateLayout();
                    Assert.Equal(3, control.CurrentView!.Root.FileCount);
                    Assert.Equal(Visibility.Visible, ((TreeView)control.FindName("FolderTree")).Visibility);
                    var grid = (DataGrid)control.FindName("FlatGrid");
                    Assert.True(grid.IsReadOnly);
                    Assert.False(grid.CanUserDeleteRows);
                    ((RadioButton)control.FindName("FlatMode")).IsChecked = true;
                    Assert.Equal(Visibility.Visible, grid.Visibility);
                    Assert.Equal(2, grid.Items.Count);
                    ((ComboBox)control.FindName("CategoryBox")).SelectedValue = "Documents & data";
                    await control.PresentationReady;
                    Assert.Single(control.CurrentView!.Files);
                    Assert.Equal(1, control.CurrentView.Root.PreservedFileCount);
                    grid.SelectedIndex = 0;
                    Assert.Contains("PRESERVED", ((TextBox)control.FindName("DetailsBox")).Text);
                    control.SetReport(null);
                    control.SetReport(Report([Entry("next.cs", 2)]));
                    await control.PresentationReady;
                    Assert.Single(control.CurrentView!.Files);
                    Assert.Equal(Visibility.Visible, ((TreeView)control.FindName("FolderTree")).Visibility);
                }
                catch (Exception error) { failure = error; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Read-only review control did not finish its STA verification.");
        if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}

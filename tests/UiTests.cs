using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using XASweep.App;
using XASweep.Control;
using XASweep.Core;
using Xunit;

namespace XASweep.Tests;

public sealed class UiTests
{
    [Fact]
    public void ToolkitNavigationProjectTreesStorageMapsAndReadOnlyControlsWorkOnSta()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var app = new XASweep.App.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var resourceFile = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../src/XASweep.App/App.xaml"));
            var markup = System.Xml.Linq.XDocument.Load(resourceFile);
            System.Xml.Linq.XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var resources = new System.Xml.Linq.XElement(presentation + "ResourceDictionary", new System.Xml.Linq.XAttribute(System.Xml.Linq.XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), markup.Root!.Element(presentation + "Application.Resources")!.Elements());
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(resources.ToString());
            app.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    using var fixture = new Fixture();
                    fixture.Add("main.cs", "source remains here");
                    fixture.Add("backups/main.cs", "source remains here");
                    fixture.Add("docs/notes.md", "unique document");
                    fixture.Add("build/large.bin", new string('x', 10000));
                    fixture.Add("1. build.py", "shutil.copytree(source, backup)");
                    var window = new MainWindow(Path.Combine(fixture.Root, "app-data")); window.Show();
                    Assert.Equal(Visibility.Visible, ((ScrollViewer)window.FindName("OverviewPage")).Visibility);
                    var desktopTools = (DesktopToolsView)window.FindName("DesktopTools");
                    await window.NavigateFromUserAsync("apps");
                    Assert.NotNull(desktopTools.CurrentSnapshot);
                    Assert.Equal("completed", desktopTools.RefreshStatus);
                    var loadedRefresh = desktopTools.CurrentRefreshId;
                    await window.NavigateFromUserAsync("apps");
                    Assert.Equal(loadedRefresh, desktopTools.CurrentRefreshId);
                    typeof(MainWindow).GetMethod("SetBusy", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [true]);
                    await window.NavigateFromUserAsync("processes");
                    Assert.False(desktopTools.CanRefresh);
                    Assert.False(desktopTools.IsRefreshing);
                    Assert.Null(desktopTools.CurrentSnapshot);
                    typeof(MainWindow).GetMethod("SetBusy", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [false]);
                    window.ShowPage("overview");
                    Assert.True(JsonSerializer.SerializeToElement(await window.ExecuteAsync(SweepAction.GetState, new(), default)).GetProperty("readOnly").GetBoolean());
                    var added = (SweepProject)(await window.ExecuteAsync(SweepAction.AddManualProject, new() { Name = "Fixture", Path = fixture.Root }, default))!;
                    await window.ExecuteAsync(SweepAction.SelectProject, new() { ProjectId = added.Id }, default);
                    Assert.Equal(Visibility.Visible, ((Grid)window.FindName("ProjectsPage")).Visibility);
                    var started = JsonSerializer.SerializeToElement(await window.ExecuteAsync(SweepAction.StartScan, new() { ProjectId = added.Id }, default));
                    var operationId = started.GetProperty("OperationId").GetString()!;
                    await Idle(window);
                    var review = (ProjectReviewView)window.FindName("ProjectReview"); await review.PresentationReady;
                    Assert.NotNull(review.CurrentView);
                    Assert.Equal(Visibility.Visible, ((TreeView)review.FindName("FolderTree")).Visibility);
                    var space = (SpaceExplorerView)window.FindName("ProjectSpace");
                    Assert.True(space.Navigate(Path.Combine(fixture.Root, "build")));
                    Assert.Equal(10000, space.Report!.Directories.Single(d => d.Path == space.CurrentPath).Bytes);
                    Assert.Single(((DataGrid)space.FindName("LargestGrid")).Items);
                    ((TabControl)window.FindName("ProjectTabs")).SelectedIndex = 1;
                    window.UpdateLayout();
                    space.Navigate(fixture.Root);
                    var spaceRows = (DataGrid)space.FindName("ChildrenGrid");
                    spaceRows.SelectedItem = spaceRows.Items.Cast<SpaceExplorerView.SpaceRow>().Single(row => row.Path == Path.Combine(fixture.Root, "build"));
                    spaceRows.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
                    Assert.Equal(Path.Combine(fixture.Root, "build"), space.CurrentPath);
                    ((TabControl)window.FindName("ProjectTabs")).SelectedIndex = 0;
                    Assert.Throws<NotSupportedException>(() => new CleanupReview(null!));
                    var result = JsonSerializer.SerializeToElement(await window.ExecuteAsync(SweepAction.GetScan, new() { OperationId = operationId }, default));
                    Assert.Equal("completed", result.GetProperty("Status").GetString());
                    var denied = await Assert.ThrowsAsync<SweepControlException>(() => window.ExecuteAsync(SweepAction.OpenCleanupReview, new() { OperationId = operationId, FindingIndexes = [0] }, default));
                    Assert.Equal(403, denied.StatusCode);
                    Assert.Throws<NotSupportedException>(() => new ShellRecycler().Recycle(Path.Combine(fixture.Root, "main.cs")));
                    Assert.True(File.Exists(Path.Combine(fixture.Root, "main.cs")));
                    var exported = JsonSerializer.SerializeToElement(await window.ExecuteAsync(SweepAction.ExportReport, new() { OperationId = operationId }, default));
                    Assert.True(File.Exists(exported.GetProperty("path").GetString()));
                    await Assert.ThrowsAsync<SweepControlException>(() => window.ExecuteAsync(SweepAction.ExportReport, new() { OperationId = operationId }, default));
                    var storage = JsonSerializer.SerializeToElement(await window.ExecuteAsync(SweepAction.StartStorageScan, new() { Path = fixture.Root }, default));
                    var storageId = storage.GetProperty("OperationId").GetString()!;
                    await Idle(window);
                    var storageState = JsonSerializer.SerializeToElement(await window.ExecuteAsync(SweepAction.GetStorageScan, new() { OperationId = storageId }, default));
                    Assert.Equal("completed", storageState.GetProperty("Status").GetString());
                    var children = JsonSerializer.SerializeToElement(await window.ExecuteAsync(SweepAction.GetStorageChildren, new() { OperationId = storageId, Limit = 1 }, default));
                    Assert.Single(children.GetProperty("items").EnumerateArray());
                    await Assert.ThrowsAsync<SweepControlException>(() => window.ExecuteAsync(SweepAction.GetStorageScan, new() { OperationId = "stale" }, default));
                    space.SetLabels([new("devhub:1", "Bad path", "bad\0path", "DevHub", 1, false, "InvalidPath")]);
                    foreach (var page in new[] { "overview", "storage", "projects", "apps", "processes", "desktop" })
                        await window.ExecuteAsync(SweepAction.ShowPage, new() { Name = page }, default);
                    var importedSource = new MutableSource { Projects = [new(700, "Imported fixture", fixture.Root, false)] };
                    var data = Path.Combine(fixture.Root, "app-data");
                    typeof(MainWindow).GetField("catalog", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, new ProjectCatalogService(data, importedSource));
                    await window.ExecuteAsync(SweepAction.ImportDevHub, new(), default);
                    await window.ExecuteAsync(SweepAction.SelectProject, new() { ProjectId = "devhub:700" }, default);
                    var original = JsonSerializer.SerializeToElement(await window.ExecuteAsync(SweepAction.StartScan, new() { ProjectId = "devhub:700" }, default));
                    var oldId = original.GetProperty("OperationId").GetString()!;
                    await Idle(window);
                    ((TextBox)window.FindName("ProjectSearch")).Text = "no matching project";
                    var newRoot = Path.GetDirectoryName(fixture.Add("new-project/main.cs", "preserve this new root"))!;
                    importedSource.Projects = [new(700, "Imported fixture", newRoot, false)];
                    await window.ExecuteAsync(SweepAction.ImportDevHub, new(), default);
                    var changedState = JsonSerializer.SerializeToElement(await window.ExecuteAsync(SweepAction.GetState, new(), default));
                    Assert.Equal(JsonValueKind.Null, changedState.GetProperty("scan").ValueKind);
                    Assert.Equal(newRoot, ((TextBox)window.FindName("FolderPath")).Text);
                    Assert.Empty(((ListBox)window.FindName("ProjectList")).Items);
                    Assert.Equal(404, (await Assert.ThrowsAsync<SweepControlException>(() => window.ExecuteAsync(SweepAction.GetScan, new() { OperationId = oldId }, default))).StatusCode);
                    await window.ExecuteAsync(SweepAction.SelectProject, new() { ProjectId = "devhub:700" }, default);
                    Assert.Equal(JsonValueKind.Null, JsonSerializer.SerializeToElement(await window.ExecuteAsync(SweepAction.GetState, new(), default)).GetProperty("scan").ValueKind);
                    window.Width = 960; window.Height = 540;
                    window.UpdateLayout();
                    Assert.Equal(Visibility.Collapsed, ((Border)window.FindName("ProjectCatalogPanel")).Visibility);
                    var catalogToggle = (Button)window.FindName("CatalogToggleButton");
                    Assert.Equal(Visibility.Visible, catalogToggle.Visibility);
                    catalogToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(Visibility.Visible, ((Border)window.FindName("ProjectCatalogPanel")).Visibility);
                    catalogToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    window.UpdateLayout();
                    var pageScroll = (ScrollViewer)window.FindName("PageScroll");
                    Assert.True(pageScroll.ExtentHeight > pageScroll.ViewportHeight);
                    Assert.Equal(Visibility.Visible, ((TextBlock)window.FindName("CompactProjectMetrics")).Visibility);
                    pageScroll.ScrollToBottom(); window.UpdateLayout();
                    Assert.True(pageScroll.VerticalOffset > 0);
                    window.ShowPage("storage"); window.UpdateLayout();
                    Assert.Equal(0, pageScroll.VerticalOffset);
                    window.ShowPage("projects");
                    var dialogDepth = typeof(MainWindow).GetField("nativeDialogDepth", BindingFlags.NonPublic | BindingFlags.Instance)!;
                    dialogDepth.SetValue(window, 1);
                    foreach (var blockedAction in new[] { SweepAction.StartScan, SweepAction.StartStorageScan, SweepAction.SelectProject, SweepAction.ImportDevHub, SweepAction.ShutdownApp })
                        Assert.Equal(409, (await Assert.ThrowsAsync<SweepControlException>(() => window.ExecuteAsync(blockedAction, new() { ProjectId = added.Id, Path = fixture.Root }, default))).StatusCode);
                    dialogDepth.SetValue(window, 0);
                    Assert.Equal("1 KiB", MainWindow.Size(1024));
                    window.Close();
                }
                catch (Exception e) { failure = e; }
                finally { app.Shutdown(); }
            });
            app.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "WPF toolkit verification timed out.");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class MutableSource : IDevHubProjectSource
    {
        public IReadOnlyList<DevHubProject> Projects { get; set; } = [];
        public Task<IReadOnlyList<DevHubProject>> GetProjectsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Projects);
    }

    private static async Task Idle(MainWindow window)
    {
        var busy = typeof(MainWindow).GetField("busy", BindingFlags.NonPublic | BindingFlags.Instance)!;
        for (var i = 0; i < 1000 && (bool)busy.GetValue(window)!; i++) await Task.Delay(10);
        Assert.False((bool)busy.GetValue(window)!);
    }
}

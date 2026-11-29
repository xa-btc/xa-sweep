using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using XASweep.App;
using XASweep.Core;
using Xunit;

namespace XASweep.Desktop.Tests;

public sealed class DesktopRefreshTests
{
    [Fact]
    public Task FirstVisitLoadsOnceAndMainWorkBlocksRefreshAndAnalysis() => OnDispatcher(async () =>
    {
        var source = new InventorySource();
        var view = new DesktopToolsView(source) { CanRefresh = false };
        Assert.Null(await view.EnsureLoadedAsync());
        Assert.Equal("busy", (await view.RefreshAsync()).Status);
        Assert.Equal(0, source.ApplicationReads);
        Assert.False(Control<Button>(view, "RefreshButton").IsEnabled);
        Assert.Contains("Wait", Control<TextBlock>(view, "EmptyInventoryMessage").Text);

        view.CanRefresh = true;
        Assert.Equal("completed", (await view.EnsureLoadedAsync())!.Status);
        Assert.Null(await view.EnsureLoadedAsync());
        Assert.Equal(1, source.ApplicationReads);
        Assert.Equal(Visibility.Collapsed, Control<TextBlock>(view, "EmptyInventoryMessage").Visibility);
        Assert.Contains("1 of 1", Control<TextBlock>(view, "MatchStatus").Text);
    });

    [Fact]
    public Task FirstVisitToNewModeWaitsForReplacedRefreshAndNavigationCanCancelIt() => OnDispatcher(async () =>
    {
        var source = new InventorySource();
        var pending = new TaskCompletionSource<DesktopSnapshot<InstalledApplication>>(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Applications = _ => pending.Task;
        var view = new DesktopToolsView(source);
        var oldRefresh = view.RefreshAsync();
        view.Mode = DesktopToolsMode.Processes;
        using var navigation = new CancellationTokenSource();
        var waiting = view.EnsureLoadedAsync(navigation.Token);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(0, source.ProcessReads);
        navigation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(view.IsRefreshing);
        var newRefresh = view.EnsureLoadedAsync();
        pending.SetResult(source.ApplicationSnapshot);
        Assert.Equal("replaced", (await oldRefresh).Status);
        Assert.Equal("completed", (await newRefresh)!.Status);
        Assert.Equal(1, source.ProcessReads);
        Assert.IsType<DesktopSnapshot<RunningProcess>>(view.CurrentSnapshot);
    });

    [Fact]
    public Task SearchExplainsEmptyResultsResetsAcrossModesAndKeepsSelectedIdentity() => OnDispatcher(async () =>
    {
        var source = new InventorySource();
        var view = new DesktopToolsView(source);
        await view.EnsureLoadedAsync();
        var grid = Control<DataGrid>(view, "InventoryGrid");
        grid.SelectedItem = source.ApplicationSnapshot.Items[0];
        Assert.Contains("Fixture", Control<TextBox>(view, "SelectedDetails").Text);
        var replacement = source.ApplicationSnapshot.Items[0] with { Version = "2" };
        source.ApplicationSnapshot = new(DateTime.UtcNow, [replacement], [], true);
        await view.RefreshAsync();
        Assert.Same(replacement, grid.SelectedItem);
        Assert.Contains("Version: 2", Control<TextBox>(view, "SelectedDetails").Text);

        var search = Control<TextBox>(view, "SearchBox");
        search.Text = "no matching fixture";
        Assert.Empty(grid.Items.Cast<object>());
        Assert.Contains("No rows match", Control<TextBlock>(view, "EmptyInventoryMessage").Text);
        Assert.Contains("0 of 1", Control<TextBlock>(view, "MatchStatus").Text);
        view.Mode = DesktopToolsMode.Processes;
        Assert.Equal("", search.Text);
        await view.EnsureLoadedAsync();
        Assert.Contains("No entries were returned", Control<TextBlock>(view, "EmptyInventoryMessage").Text);
        Assert.False(Control<Button>(view, "AnalyzeButton").IsEnabled);
    });

    [Fact]
    public Task FailedFirstLoadAndCancellationOfferExplicitRetry() => OnDispatcher(async () =>
    {
        var source = new InventorySource { Applications = _ => throw new IOException("Fixture read failure") };
        var view = new DesktopToolsView(source);
        Assert.Equal("failed", (await view.EnsureLoadedAsync())!.Status);
        Assert.Null(view.CurrentSnapshot);
        Assert.Contains("Fixture read failure", view.CurrentStatus);
        Assert.Contains("retry", Control<TextBlock>(view, "EmptyInventoryMessage").Text);
        source.Applications = async token => { await Task.Delay(Timeout.Infinite, token); return source.ApplicationSnapshot; };
        var cancelled = view.RefreshAsync();
        Assert.True(Control<Button>(view, "CancelRefreshButton").IsEnabled);
        Control<Button>(view, "CancelRefreshButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("cancelled", (await cancelled).Status);
        Assert.Contains("stopped", Control<TextBlock>(view, "EmptyInventoryMessage").Text);
        source.Applications = null;
        Assert.Equal("completed", (await view.RefreshAsync()).Status);
    });

    [Fact]
    public Task SelectedLocationExplainsUnavailablePathsAndOnlyEmitsAllowedReadOnlyAnalysis() => OnDispatcher(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "XASweep-desktop-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root); // Retained: test cleanup must never remove files or directories.
        var keep = Path.Combine(root, "keep.md");
        await File.WriteAllTextAsync(keep, "preserve this fixture");
        var source = new InventorySource
        {
            ApplicationSnapshot = new(DateTime.UtcNow,
            [new("valid", "Valid", "Fixture", "1", root, null, "Fixture", false, false, ""),
             new("missing", "Missing", "Fixture", "1", Path.Combine(root, "missing"), null, "Fixture", false, false, ""),
             new("absent", "Absent", "Fixture", "1", null, null, "Fixture", false, false, ""),
             new("remote", "Remote", "Fixture", "1", @"\\server\share", null, "Fixture", false, false, "")], [], true)
        };
        var view = new DesktopToolsView(source);
        var emitted = new List<string>();
        view.AnalyzeFolderRequested += emitted.Add;
        await view.EnsureLoadedAsync();
        var grid = Control<DataGrid>(view, "InventoryGrid");
        var analyze = Control<Button>(view, "AnalyzeButton");
        grid.SelectedItem = source.ApplicationSnapshot.Items[0];
        Assert.True(analyze.IsEnabled);
        analyze.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(root, Assert.Single(emitted));
        view.CanRefresh = false;
        analyze.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Single(emitted);
        view.CanRefresh = true;
        foreach (var item in source.ApplicationSnapshot.Items.Skip(1))
        {
            grid.SelectedItem = item;
            Assert.False(analyze.IsEnabled);
            Assert.Contains("Storage explorer", Control<TextBlock>(view, "LocationHint").Text);
            analyze.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        Assert.Single(emitted);
        Assert.Equal("preserve this fixture", await File.ReadAllTextAsync(keep));
    });

    [Fact]
    public async Task CancelledFailedAndReplacedRefreshCannotReturnPreviousSnapshotAsSuccess()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    var source = new InventorySource();
                    var view = new DesktopToolsView(source);
                    var states = new List<bool>();
                    view.RefreshStateChanged += () => states.Add(view.IsRefreshing);
                    var initial = await view.RefreshAsync();
                    Assert.Equal("completed", initial.Status);
                    Assert.Equal(1, initial.Count);
                    Assert.Same(source.ApplicationSnapshot, initial.Snapshot);

                    source.Applications = _ => throw new IOException("Fixture metadata unavailable");
                    var failure = await view.RefreshAsync();
                    Assert.Equal("failed", failure.Status);
                    Assert.Null(failure.Snapshot);
                    Assert.Same(source.ApplicationSnapshot, view.CurrentSnapshot);
                    Assert.NotEqual(initial.RefreshId, failure.RefreshId);

                    using var cancelled = new CancellationTokenSource();
                    source.Applications = async token => { await Task.Delay(Timeout.Infinite, token); return source.ApplicationSnapshot; };
                    var waiting = view.RefreshAsync(cancelled.Token);
                    Assert.True(view.IsRefreshing);
                    cancelled.Cancel();
                    var stopped = await waiting;
                    Assert.Equal("cancelled", stopped.Status);
                    Assert.Null(stopped.Snapshot);
                    Assert.Same(source.ApplicationSnapshot, view.CurrentSnapshot);
                    Assert.False(view.IsRefreshing);

                    var pending = new TaskCompletionSource<DesktopSnapshot<InstalledApplication>>(TaskCreationOptions.RunContinuationsAsynchronously);
                    source.Applications = _ => pending.Task; // Simulate an OS metadata call that ignores cancellation until it returns.
                    var replaced = view.RefreshAsync();
                    view.Mode = DesktopToolsMode.Processes;
                    Assert.True(view.IsRefreshing);
                    Assert.Null(view.CurrentSnapshot);
                    Assert.Equal("busy", (await view.RefreshAsync()).Status);
                    Assert.Equal(0, source.ProcessReads);
                    pending.SetResult(source.ApplicationSnapshot);
                    Assert.Equal("replaced", (await replaced).Status);
                    Assert.False(view.IsRefreshing);
                    Assert.Null(view.CurrentSnapshot);
                    var processes = await view.RefreshAsync();
                    Assert.Equal("completed", processes.Status);
                    Assert.IsType<DesktopSnapshot<RunningProcess>>(processes.Snapshot);
                    Assert.Equal(1, source.ProcessReads);
                    Assert.True(states.Count >= 10);
                    Assert.False(states[^1]);
                    done.SetResult();
                }
                catch (Exception error) { done.SetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private sealed class InventorySource : IDesktopInventory
    {
        public DesktopSnapshot<InstalledApplication> ApplicationSnapshot { get; set; } = new(DateTime.UtcNow,
            [new("one", "Fixture", "Publisher", "1", null, null, "Fixture", false, false, "Read-only")], [], true);
        public Func<CancellationToken, Task<DesktopSnapshot<InstalledApplication>>>? Applications { get; set; }
        public int ProcessReads { get; private set; }
        public int ApplicationReads { get; private set; }
        public Task<DesktopSnapshot<InstalledApplication>> ReadApplicationsAsync(CancellationToken cancellationToken = default)
        {
            ApplicationReads++;
            return Applications?.Invoke(cancellationToken) ?? Task.FromResult(ApplicationSnapshot);
        }
        public Task<DesktopSnapshot<RunningProcess>> ReadProcessesAsync(CancellationToken cancellationToken = default)
        {
            ProcessReads++;
            return Task.FromResult(new DesktopSnapshot<RunningProcess>(DateTime.UtcNow, [], [], true));
        }
        public Task<DesktopSnapshot<DesktopLocationReview>> ReadDesktopAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DesktopSnapshot<DesktopLocationReview>(DateTime.UtcNow, [], [], true));
    }

    private static T Control<T>(DesktopToolsView view, string name) => (T)view.FindName(name);

    private static async Task OnDispatcher(Func<Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try { await action(); done.SetResult(); }
                catch (Exception error) { done.SetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}

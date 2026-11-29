using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using XASweep.Core;

namespace XASweep.App;

public enum DesktopToolsMode { Applications, Processes, DesktopReview }
public sealed record DesktopRefreshResult(string RefreshId, DesktopToolsMode Mode, string Status, object? Snapshot, int Count, string? Error);

public partial class DesktopToolsView : UserControl
{
    private readonly IDesktopInventory inventory;
    private CancellationTokenSource? refreshCancellation;
    private DesktopToolsMode mode;
    private long generation;
    private long refreshGeneration;
    private TaskCompletionSource? refreshFinished;
    private bool canRefresh = true;
    public event Action<string>? AnalyzeFolderRequested;
    public event Action? RefreshStateChanged;
    public int CurrentSnapshotCount { get; private set; }
    public string CurrentStatus => InventoryStatus.Text;
    public bool IsRefreshing => refreshCancellation != null;
    public object? CurrentSnapshot { get; private set; }
    public string? CurrentRefreshId { get; private set; }
    public string RefreshStatus { get; private set; } = "idle";
    public string? RefreshError { get; private set; }
    public DateTime? SnapshotCapturedUtc { get; private set; }
    public bool CanRefresh
    {
        get => canRefresh;
        set { Dispatcher.VerifyAccess(); canRefresh = value; if (IsInitialized) { UpdateControls(); UpdateEmptyState(); } }
    }

    public DesktopToolsMode Mode
    {
        get => mode;
        set
        {
            if (mode == value) return;
            mode = value;
            generation++;
            refreshCancellation?.Cancel();
            CurrentSnapshot = null;
            CurrentSnapshotCount = 0;
            SnapshotCapturedUtc = null;
            InventoryGrid.ItemsSource = null;
            SearchBox.Text = "";
            if (!IsRefreshing) { CurrentRefreshId = null; RefreshStatus = "idle"; RefreshError = null; }
            ConfigureView();
        }
    }

    public DesktopToolsView() : this(new DesktopInventory()) { }

    public DesktopToolsView(IDesktopInventory inventory)
    {
        this.inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        InitializeComponent();
        ConfigureView();
        Unloaded += (_, _) => refreshCancellation?.Cancel();
    }

    private void ConfigureView()
    {
        InventoryGrid.Columns.Clear();
        ViewTitle.Text = mode switch { DesktopToolsMode.Applications => "Installed applications", DesktopToolsMode.Processes => "Running processes", _ => "Desktop storage review" };
        ViewDescription.Text = mode switch
        {
            DesktopToolsMode.Applications => "Read registered applications and publisher estimates. Store packages and portable apps may be absent. No uninstall actions.",
            DesktopToolsMode.Processes => "Inspect a momentary process snapshot with sampled CPU and working-set memory. No process control actions.",
            _ => "Review Temp, Downloads, Desktop, and Recycle Bin metadata. Everything is preserved; no cleanup actions."
        };
        switch (mode)
        {
            case DesktopToolsMode.Applications:
                Column("Application", "Name", 230); Column("Publisher", "Publisher", 180); Column("Version", "Version", 120);
                Column("Estimated size", "EstimatedBytes", 130, bytes: true); Column("Registration", "Source", 200);
                Column("Uninstall registered", "UninstallAvailable", 150); break;
            case DesktopToolsMode.Processes:
                Column("Process", "Name", 220); Column("PID", "ProcessId", 85); Column("Memory", "WorkingSetBytes", 130, bytes: true);
                Column("CPU %", "CpuPercent", 110, format: "{0:F1}"); Column("Status", "Status", 310); break;
            default:
                Column("Location", "Name", 220); Column("Files", "Files", 90); Column("Logical size", "Bytes", 130, bytes: true);
                Column("Older than 30 days", "OlderThan30Days", 150); Column("Protected inputs", "ProtectedFiles", 130);
                Column("Complete", "Complete", 85); Column("Disposition", "Classification", 110); break;
        }
        InventoryStatus.Text = "Select Refresh inventory to read this view.";
        SelectedDetails.Text = "Select a row for details and coverage limits.";
        CoverageNotes.Text = "Read-only inventory. No files, applications, or processes are modified.";
        if (IsRefreshing) InventoryStatus.Text = "Cancelling the previous view's refresh. Wait before refreshing this view.";
        MatchStatus.Text = "";
        UpdateControls();
        UpdateEmptyState();
    }

    private void Column(string title, string path, int width, bool bytes = false, string? format = null)
    {
        var binding = new Binding(path) { TargetNullValue = "Unavailable" };
        if (bytes) binding.Converter = ByteDisplay.Instance;
        if (format != null) binding.StringFormat = format;
        InventoryGrid.Columns.Add(new DataGridTextColumn { Header = title, Binding = binding, Width = width, SortMemberPath = path, IsReadOnly = true });
    }

    public async Task<DesktopRefreshResult> RefreshAsync(CancellationToken cancellationToken = default)
    {
        Dispatcher.VerifyAccess();
        if (refreshCancellation != null) return new(CurrentRefreshId!, mode, "busy", null, 0, "Another inventory refresh has not finished.");
        if (!CanRefresh) return new("", mode, "busy", null, 0, "Wait for the current application operation to finish.");
        var currentGeneration = generation;
        refreshGeneration = currentGeneration;
        var finished = refreshFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestedMode = mode;
        var refreshId = Guid.NewGuid().ToString("N");
        CurrentRefreshId = refreshId;
        RefreshStatus = "running";
        RefreshError = null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        refreshCancellation = cancellation;
        InventoryStatus.Text = "Reading local metadata…";
        UpdateControls();
        UpdateEmptyState();
        RefreshStateChanged?.Invoke();
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            switch (requestedMode)
            {
                case DesktopToolsMode.Applications:
                    var applications = await inventory.ReadApplicationsAsync(cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (currentGeneration == generation) Display(applications);
                    break;
                case DesktopToolsMode.Processes:
                    var processes = await inventory.ReadProcessesAsync(cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (currentGeneration == generation) Display(processes);
                    break;
                default:
                    var desktop = await inventory.ReadDesktopAsync(cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (currentGeneration == generation) Display(desktop);
                    break;
            }
            if (currentGeneration != generation) return Finish("replaced", "The inventory view changed during refresh.");
            RefreshStatus = "completed";
            UpdateEmptyState();
            return new(refreshId, requestedMode, "completed", CurrentSnapshot, CurrentSnapshotCount, null);
        }
        catch (OperationCanceledException)
        {
            if (currentGeneration == generation) InventoryStatus.Text = "Refresh cancelled. The previous snapshot, if any, remains available.";
            return Finish(currentGeneration == generation ? "cancelled" : "replaced", "The refresh was cancelled or its view changed.");
        }
        catch (Exception error)
        {
            if (currentGeneration == generation) InventoryStatus.Text = "Inventory unavailable: " + error.Message;
            return Finish("failed", error.Message);
        }
        finally
        {
            refreshCancellation = null;
            UpdateControls();
            UpdateEmptyState();
            if (currentGeneration != generation) InventoryStatus.Text = "Previous view's refresh stopped. Select Refresh inventory for this view.";
            finished.TrySetResult();
            RefreshStateChanged?.Invoke();
        }

        DesktopRefreshResult Finish(string status, string error)
        {
            RefreshStatus = status;
            RefreshError = error;
            return new(refreshId, requestedMode, status, null, 0, error);
        }
    }

    public async Task<DesktopRefreshResult?> EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        Dispatcher.VerifyAccess();
        if (!CanRefresh || CurrentSnapshot != null) return null;
        var expectedGeneration = generation;
        if (IsRefreshing)
        {
            if (refreshGeneration == expectedGeneration) return null;
            if (refreshFinished is { } pending) await pending.Task.WaitAsync(cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (expectedGeneration != generation || !CanRefresh || CurrentSnapshot != null) return null;
        return await RefreshAsync(cancellationToken);
    }

    private void Display<T>(DesktopSnapshot<T> snapshot)
    {
        var selectedIdentity = RowIdentity(InventoryGrid.SelectedItem);
        CurrentSnapshot = snapshot;
        SnapshotCapturedUtc = snapshot.CapturedUtc;
        CurrentSnapshotCount = snapshot.Items.Count;
        InventoryGrid.ItemsSource = snapshot.Items;
        CoverageNotes.Text = string.Join("\n", snapshot.Warnings);
        InventoryStatus.Text = $"{snapshot.Items.Count:N0} rows · {snapshot.CapturedUtc.ToLocalTime():HH:mm:ss} · {(snapshot.Complete ? "Snapshot complete within stated coverage" : "Partial snapshot — review coverage notes")}";
        ApplySearch();
        if (selectedIdentity != null)
            InventoryGrid.SelectedItem = InventoryGrid.Items.Cast<object>().FirstOrDefault(item => RowIdentity(item) == selectedIdentity);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void Cancel_Click(object sender, RoutedEventArgs e) => refreshCancellation?.Cancel();
    private void Search_Changed(object sender, TextChangedEventArgs e) { if (IsInitialized) ApplySearch(); }
    private void ApplySearch()
    {
        if (InventoryGrid.ItemsSource == null) { if (MatchStatus != null) MatchStatus.Text = ""; return; }
        var query = SearchBox.Text.Trim();
        CollectionViewSource.GetDefaultView(InventoryGrid.ItemsSource).Filter = row => SearchText(row).Contains(query, StringComparison.OrdinalIgnoreCase);
        MatchStatus.Text = $"Showing {InventoryGrid.Items.Count:N0} of {CurrentSnapshotCount:N0} rows" + (query.Length == 0 ? "." : " · search filter applied.");
        UpdateEmptyState();
    }

    private static string? RowIdentity(object? row) => row switch
    {
        InstalledApplication app => app.Id,
        RunningProcess process => $"{process.ProcessId}/{process.StartedUtc:O}",
        DesktopLocationReview location => location.Path,
        _ => null
    };

    private void UpdateEmptyState()
    {
        if (EmptyInventoryMessage == null) return;
        EmptyInventoryMessage.Visibility = InventoryGrid.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyInventoryMessage.Text = CurrentSnapshot != null
            ? SearchBox.Text.Trim().Length > 0 ? "No rows match this search. Clear the search to see the inventory." : "No entries were returned within this inventory's coverage. Review the coverage notes or refresh again."
            : IsRefreshing ? "Reading local metadata… You can cancel this refresh."
            : !CanRefresh ? "Wait for the current operation to finish, then refresh this inventory."
            : RefreshStatus == "failed" ? "Inventory could not be read. Select Refresh inventory to retry; the error is shown above."
            : RefreshStatus is "cancelled" or "replaced" ? "The refresh stopped without a new snapshot. Select Refresh inventory to try again."
            : "Select Refresh inventory to load this read-only view.";
    }

    private void UpdateControls()
    {
        RefreshButton.IsEnabled = CanRefresh && !IsRefreshing;
        CancelRefreshButton.IsEnabled = IsRefreshing;
        RefreshProgress.Visibility = IsRefreshing ? Visibility.Visible : Visibility.Collapsed;
        var location = SelectedDirectory();
        AnalyzeButton.IsEnabled = CanRefresh && !IsRefreshing && location.Path != null;
        LocationHint.Text = IsRefreshing ? "Wait for this refresh before analyzing a location."
            : !CanRefresh ? "Wait for the current application operation before refreshing or analyzing a location."
            : location.Reason;
        AnalyzeButton.ToolTip = LocationHint.Text;
    }

    private static string SearchText(object row) => row switch
    {
        InstalledApplication app => string.Join(" ", app.Name, app.Publisher, app.Version, app.InstallLocation, app.Source, app.Notes),
        RunningProcess process => string.Join(" ", process.ProcessId, process.Name, process.ExecutablePath, process.Status),
        DesktopLocationReview location => string.Join(" ", location.Name, location.Path, location.Classification, location.Recommendation),
        _ => ""
    };

    private void Inventory_Selected(object sender, SelectionChangedEventArgs e)
    {
        SelectedDetails.Text = InventoryGrid.SelectedItem switch
        {
            InstalledApplication app => $"{app.Name}\nPublisher: {app.Publisher} · Version: {app.Version}\nInstall location: {app.InstallLocation ?? "Unavailable"}\nPublisher size estimate: {FormatBytes(app.EstimatedBytes)} · Source: {app.Source}\nUninstall registration: {(app.UninstallAvailable ? "Present (information only)" : "Not present")}\n{app.Notes}",
            RunningProcess process => $"{process.Name} · PID {process.ProcessId}\nExecutable: {process.ExecutablePath ?? "Unavailable"}\nWorking set: {FormatBytes(process.WorkingSetBytes)} · Sampled CPU: {(process.CpuPercent is { } cpu ? cpu.ToString("F1", CultureInfo.CurrentCulture) + "%" : "Unavailable")}\nStarted: {(process.StartedUtc is { } started ? started.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "Unavailable")}\n{process.Status}",
            DesktopLocationReview location => $"{location.Name}\n{location.Path}\nFiles: {location.Files?.ToString("N0") ?? "Unavailable"} · Logical size: {FormatBytes(location.Bytes)} · Complete: {(location.Complete ? "Yes, within stated coverage" : "No — partial or unavailable")}\n{location.Classification}: {location.Recommendation}",
            _ => "Select a row for details and coverage limits."
        };
        UpdateControls();
    }

    private (string? Path, string Reason) SelectedDirectory()
    {
        try
        {
            var path = InventoryGrid.SelectedItem switch
            {
                InstalledApplication app => app.InstallLocation,
                RunningProcess process when process.ExecutablePath != null => Path.GetDirectoryName(process.ExecutablePath),
                DesktopLocationReview location => location.Path,
                _ => null
            };
            if (InventoryGrid.SelectedItem == null) return (null, "Select a row to inspect its details and available folder analysis.");
            if (string.IsNullOrWhiteSpace(path)) return (null, "This entry has no available folder path. Use Storage explorer to choose its folder manually.");
            path = Environment.ExpandEnvironmentVariables(path);
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
                new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
                return (null, "This entry does not identify a folder on a local fixed drive. Choose a local folder in Storage explorer.");
            if (!Directory.Exists(path)) return (null, "The recorded folder is missing or inaccessible. Choose its current folder in Storage explorer.");
            PathSafety.NoLinks(path);
            return (path, "Analyze selected location opens a read-only storage scan of this folder.");
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        { return (null, "This folder is unavailable or excluded (linked, cloud, or device content). Choose a local folder in Storage explorer."); }
    }

    private void Analyze_Click(object sender, RoutedEventArgs e)
    {
        if (!CanRefresh || IsRefreshing) return;
        if (SelectedDirectory().Path is { } path) AnalyzeFolderRequested?.Invoke(path);
        else UpdateControls();
    }

    private static string FormatBytes(long? bytes)
    {
        if (bytes is null) return "Unavailable";
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var value = (double)bytes.Value;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    private sealed class ByteDisplay : IValueConverter
    {
        public static readonly ByteDisplay Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => FormatBytes(value is long bytes ? bytes : null);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}

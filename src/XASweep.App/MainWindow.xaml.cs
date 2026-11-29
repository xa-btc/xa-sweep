using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XASweep.Core;
using MessageBox = System.Windows.MessageBox;

namespace XASweep.App;

public partial class MainWindow : Window
{
    private ScanReport? report;
    private CancellationTokenSource? cancellation;
    private bool busy;
    private bool savingReport;
    private CancellationTokenSource? userNavigationCancellation;
    private readonly Dictionary<string, (ScanReport Report, ScanOperation Operation, StorageScanReport Space)> projectReports = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> projectSummaries = new(StringComparer.OrdinalIgnoreCase);
    private string page = "overview";
    public MainWindow() : this(App.DataDirectory, enableControl: true) { }

    public MainWindow(string directory, bool enableControl = false)
    {
        InitializeComponent();
        VersionText.Text = "Version " + App.ProductVersion;
        Title = "XA Sweep · " + App.ProductVersion;
        InitializeCatalog(directory);
        InitializeResponsiveLayout();
        RefreshDrives();
        DesktopTools.RefreshStateChanged += () => { SetBusy(busy); if (!busy) StatusText.Text = DesktopTools.CurrentStatus; };
        ShowPage("overview");
        DesktopTools.AnalyzeFolderRequested += async path => { try { RequireIdle(); ShowPage("storage"); await ScanStorage(path); } catch (Exception e) { ShowError(e); } };
        Closing += (_, e) =>
        {
            userNavigationCancellation?.Cancel();
            if (savingReport) { e.Cancel = true; StatusText.Text = "Wait for the report to finish saving before closing."; }
            else if (busy) { cancellation?.Cancel(); e.Cancel = true; StatusText.Text = "Cancelling scan; close after it stops."; }
            else if (nativeDialogDepth != 0 || DesktopTools.IsRefreshing) { e.Cancel = true; StatusText.Text = "Wait for the open dialog or inventory refresh to finish."; }
        };
        Closed += (_, _) => { if (controlHost != null) Task.Run(async () => await controlHost.DisposeAsync()).GetAwaiter().GetResult(); };
        Loaded += async (_, _) =>
        {
            if (App.VerificationProfile is { } profile) { await CaptureProfile(profile); return; }
            if (enableControl) await InitializeControl();
            var args = Environment.GetCommandLineArgs();
            if (args.Length == 4 && args[1].StartsWith("--smoke", StringComparison.Ordinal))
            {
                if (args[1] == "--smoke-storage") { ShowPage("storage"); await ScanStorage(args[2]); }
                else if (args[1] == "--smoke-page") { ShowPage(args[2]); if (args[2] is "apps" or "processes" or "desktop") await DesktopTools.RefreshAsync(); }
                else { ShowPage("projects"); await Scan(args[2]); await Task.Delay(250); if (args[1] == "--smoke-project-space") ProjectTabs.SelectedIndex = 1; }
                await Task.Delay(150);
                UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(this);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = new FileStream(args[3], FileMode.CreateNew)) encoder.Save(stream);
                Close();
            }
        };
    }

    public void ShowPage(string name)
    {
        var previousPage = page;
        OverviewPage.Visibility = StoragePage.Visibility = ProjectsPage.Visibility = DesktopTools.Visibility = Visibility.Collapsed;
        page = name;
        (PageTitle.Text, PageSubtitle.Text) = name switch
        {
            "storage" => ("Storage explorer", "Follow the space from a whole drive down to one folder."),
            "projects" => ("AI projects", "Organized backup, documentation and build analysis for each project."),
            "desktop" => ("Desktop review", "Inspect common storage locations before deciding what needs attention."),
            "apps" => ("Apps & uninstall", "Read-only application inventory. Review size, publisher and installation details."),
            "processes" => ("Processes", "Read-only snapshots of running processes, memory and CPU."),
            _ => ("Overview", "Your drives, projects and desktop at a glance.")
        };
        switch (name)
        {
            case "storage": StoragePage.Visibility = Visibility.Visible; break;
            case "projects": ProjectsPage.Visibility = Visibility.Visible; break;
            case "desktop": DesktopTools.Mode = DesktopToolsMode.DesktopReview; DesktopTools.Visibility = Visibility.Visible; break;
            case "apps": DesktopTools.Mode = DesktopToolsMode.Applications; DesktopTools.Visibility = Visibility.Visible; break;
            case "processes": DesktopTools.Mode = DesktopToolsMode.Processes; DesktopTools.Visibility = Visibility.Visible; break;
            default: page = "overview"; OverviewPage.Visibility = Visibility.Visible; break;
        }
        ApplyResponsiveLayout();
        if (previousPage != page)
        {
            userNavigationCancellation?.Cancel();
            PageScroll.ScrollToTop();
        }
        foreach (var button in Navigation.Children.OfType<Button>())
        {
            var active = string.Equals(button.Tag as string, page, StringComparison.Ordinal);
            button.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(active ? "#294B7B" : "#162337"));
            button.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(active ? "#619CF3" : "#263952"));
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    public async Task NavigateFromUserAsync(string name)
    {
        ShowPage(name);
        if (name is "apps" or "processes" or "desktop" && !busy && nativeDialogDepth == 0 && OwnedWindows.Count == 0)
        {
            if (userNavigationCancellation is { IsCancellationRequested: false }) return;
            using var navigation = new CancellationTokenSource();
            userNavigationCancellation = navigation;
            try { await DesktopTools.EnsureLoadedAsync(navigation.Token); }
            catch (OperationCanceledException) when (navigation.IsCancellationRequested) { }
            finally { if (ReferenceEquals(userNavigationCancellation, navigation)) userNavigationCancellation = null; }
        }
    }

    private async void Navigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name }) return;
        try { await NavigateFromUserAsync(name); }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void SelectFolder_Click(object sender, RoutedEventArgs e)
    {
        using var picker = new System.Windows.Forms.FolderBrowserDialog { Description = "Select AI Project Folder", UseDescriptionForTitle = true };
        if (ShowNativeDialog(() => picker.ShowDialog()) != System.Windows.Forms.DialogResult.OK) return;
        try { SaveManualProject(picker.SelectedPath); await Scan(picker.SelectedPath); }
        catch (Exception ex) { ShowError(ex); }
    }

    private async void Discover_Click(object sender, RoutedEventArgs e)
    {
        using var picker = new System.Windows.Forms.FolderBrowserDialog { Description = "Select a workspace to discover projects", UseDescriptionForTitle = true };
        if (ShowNativeDialog(() => picker.ShowDialog()) != System.Windows.Forms.DialogResult.OK) return;
        SetBusy(true); cancellation = new();
        try
        {
            StatusText.Text = "Discovering project entry points…";
            var projects = await Task.Run(() => ProjectDiscovery.Discover(picker.SelectedPath, cancellation.Token));
            SetBusy(false);
            var dialog = new ProjectPicker(projects) { Owner = this };
            if (dialog.ShowDialog() == true && dialog.SelectedPath != null) { SaveManualProject(dialog.SelectedPath); await Scan(dialog.SelectedPath); }
            else StatusText.Text = $"Found {projects.Count} project entry points.";
        }
        catch (OperationCanceledException) { StatusText.Text = "Discovery cancelled."; }
        catch (Exception ex) { ShowError(ex); }
        finally { SetBusy(false); }
    }

    private Task Scan(string path) => ScanCore(path, true);
    private async Task ScanCore(string path, bool showErrors)
    {
        RequireIdle();
        operation = new ScanOperation(Guid.NewGuid().ToString("N"), selectedProject?.Id, path);
        var active = operation;
        SetBusy(true); report = null; ProjectReview.SetReport(null); ProjectSpace.SetReport(null);
        if (selectedProject != null)
        {
            projectReports.Remove(selectedProject.Id);
            projectSummaries[selectedProject.Id] = "Scanning…";
            RefreshProjects(selectedProject.Id);
        }
        ScriptsGrid.ItemsSource = null; ScriptDetails.Text = WarningsText.Text = "";
        TotalSize.Text = EligibleSize.Text = DocsSize.Text = "—"; FileCount.Text = "Scanning…";
        CompactProjectMetrics.Text = "Scanning project…";
        FolderPath.Text = path; ProjectTitle.Text = selectedProject?.Name ?? new DirectoryInfo(path).Name;
        ProjectTitle.ToolTip = path;
        cancellation = new();
        var progress = new Progress<ScanProgress>(p => { if (active.Status != "running") return; active.Progress = p; StatusText.Text = $"{p.Stage} · {p.Files:N0} files · {Size(p.Bytes)} · {p.Path}"; });
        try
        {
            var result = await Task.Run(() => new ProjectScanner().Scan(path, progress: progress, cancellation: cancellation.Token));
            var space = await Task.Run(() => StorageScanner.FromProjectReport(result, cancellation.Token));
            cancellation.Token.ThrowIfCancellationRequested();
            report = result; active.Status = "completed";
            PresentProjectReport(result, space);
            ProjectSelectionPresented();
            if (selectedProject != null)
            {
                projectReports[selectedProject.Id] = (result, active, space);
                projectSummaries[selectedProject.Id] = $"{Size(result.TotalBytes)} · {result.FileCount:N0} files · {(result.Complete ? "scanned" : "partial")}";
                while (projectReports.Count > 3) projectReports.Remove(projectReports.OrderBy(p => p.Value.Report.FinishedUtc).First().Key);
                RefreshProjects(selectedProject.Id);
            }
            StatusText.Text = $"{(result.Complete ? "Scan complete" : "Partial scan")} · {result.Findings.Count:N0} findings · read-only";
        }
        catch (OperationCanceledException) { active.Status = "cancelled"; FileCount.Text = CompactProjectMetrics.Text = "Scan cancelled. Select Analyze project to try again."; StatusText.Text = "Project scan cancelled."; }
        catch (Exception ex) { active.Status = "failed"; active.Error = ex.Message; FileCount.Text = CompactProjectMetrics.Text = "Scan failed. Select Analyze project to try again."; if (showErrors) ShowError(ex); else StatusText.Text = ex.Message; }
        finally
        {
            active.FinishedUtc = DateTime.UtcNow;
            if (selectedProject != null && active.Status is "cancelled" or "failed")
            {
                projectSummaries[selectedProject.Id] = active.Status == "cancelled" ? "Scan cancelled · analyze to retry" : "Scan failed · analyze to retry";
                RefreshProjects(selectedProject.Id);
            }
            SetBusy(false);
        }
    }

    private void PresentProjectReport(ScanReport value, StorageScanReport space)
    {
        ProjectReview.SetReport(value); ProjectSpace.SetReport(space);
        ScriptsGrid.ItemsSource = value.ScriptFindings;
        TotalSize.Text = Size(value.TotalBytes); FileCount.Text = $"{value.FileCount:N0} files inventoried";
        EligibleSize.Text = Size(value.ReviewBytes);
        DocsSize.Text = Size(value.Files.Where(f => Rules.IsDocumentation(f.RelativePath) || Rules.IsRecovery(f.RelativePath)).Sum(f => f.Bytes));
        CompactProjectMetrics.Text = $"Inventoried: {TotalSize.Text} · {value.FileCount:N0} files  |  With findings: {EligibleSize.Text}  |  Documents / data: {DocsSize.Text}";
        WarningsText.Text = $"{(value.Complete ? "Project scan completed within its stated coverage" : "Project scan has coverage limits")} · {value.FinishedUtc.ToLocalTime():g}\n\nRead-only review. Documents, data and recovery inputs remain preserved. Script findings are static evidence; they do not prove a build ran or an artifact was uploaded. Git internals and linked/cloud content are excluded.\n\n" + (value.Warnings.Count == 0 ? "No scan warnings." : string.Join("\n", value.Warnings));
    }

    private void SetBusy(bool value)
    {
        busy = value;
        var working = value || DesktopTools.IsRefreshing;
        DesktopTools.CanRefresh = !value && nativeDialogDepth == 0;
        SelectButton.IsEnabled = DiscoverButton.IsEnabled = ImportButton.IsEnabled = ProjectList.IsEnabled = !working;
        ScanProjectButton.IsEnabled = !working && selectedProject != null;
        RescanButton.IsEnabled = ExportButton.IsEnabled = !working && report != null;
        DriveScanButton.IsEnabled = StorageFolderButton.IsEnabled = DriveCombo.IsEnabled = !working;
        CancelButton.IsEnabled = StorageCancelButton.IsEnabled = value;
        ScanProgressBar.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }
    private async void Rescan_Click(object sender, RoutedEventArgs e) { if (report != null) await Scan(report.Root); }
    private void Cancel_Click(object sender, RoutedEventArgs e) => cancellation?.Cancel();
    private void Script_Selected(object sender, SelectionChangedEventArgs e) { if (ScriptsGrid.SelectedItem is ScriptFinding f) ScriptDetails.Text = $"{f.Path}:{f.Line}\n{f.Evidence}\n\n{f.Advice}"; }
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (report == null) return;
        var exporting = report;
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "JSON report|*.json", FileName = $"XA Sweep-{DateTime.Now:yyyyMMdd-HHmmss}.json" };
        try
        {
            if (ShowNativeDialog(() => dialog.ShowDialog(this)) != true) return;
            await SaveProjectReportAsync(exporting, dialog.FileName);
            StatusText.Text = "Report saved: " + dialog.FileName;
        }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task SaveProjectReportAsync(ScanReport exporting, string destination, CancellationToken ct = default)
    {
        RequireIdle();
        savingReport = true;
        SetBusy(true);
        StatusText.Text = "Saving project report…";
        // Export is a bounded-owned write, not a scan; do not expose a stale scan cancellation source.
        CancelButton.IsEnabled = StorageCancelButton.IsEnabled = false;
        try { await Task.Run(() => ProjectScanner.SaveReport(exporting, destination), ct); }
        finally { savingReport = false; SetBusy(false); }
    }
    private void ShowError(Exception ex) { StatusText.Text = ex.Message; MessageBox.Show(this, ex.Message, "XA Sweep", MessageBoxButton.OK, MessageBoxImage.Warning); }
    public static string Size(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var value = (double)bytes; var index = 0;
        while (value >= 1024 && index < units.Length - 1) { value /= 1024; index++; }
        return $"{value:0.##} {units[index]}";
    }
}

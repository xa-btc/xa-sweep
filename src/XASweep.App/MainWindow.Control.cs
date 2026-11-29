using System.IO;
using System.Windows;
using System.Windows.Controls;
using XASweep.Control;
using XASweep.Core;

namespace XASweep.App;

public partial class MainWindow : ISweepControl
{
    private ProjectCatalogService catalog = null!;
    private string dataDirectory = "";
    private SweepProject? selectedProject;
    private SweepControlHost? controlHost;
    private ScanOperation? operation;
    private bool refreshingCatalog;
    private string? catalogError;
    private int nativeDialogDepth;

    private void InitializeCatalog(string directory)
    {
        dataDirectory = directory;
        catalog = new ProjectCatalogService(directory);
        try { catalog.Load(); RefreshProjects(); }
        catch (Exception e) { catalogError = e.Message; CatalogStatus.Text = "Saved project catalog could not be loaded: " + e.Message; }
    }

    private async Task InitializeControl()
    {
        try { controlHost = await SweepControlHost.StartAsync(this, dataDirectory, CancellationToken.None); }
        catch (Exception e) { CatalogStatus.Text += " · Local controls unavailable: " + e.Message; }
    }

    private void RefreshProjects(string? selectId = null)
    {
        refreshingCatalog = true;
        try
        {
            var projects = catalog.GetProjects();
            // Reconcile against all catalog entries, even when search hides the selected row.
            foreach (var cached in projectReports.ToArray())
            {
                if (!projects.Any(project => project.Id == cached.Key && string.Equals(project.RootPath, cached.Value.Report.Root, StringComparison.OrdinalIgnoreCase)))
                {
                    projectReports.Remove(cached.Key);
                    projectSummaries.Remove(cached.Key);
                }
            }
            if (selectedProject is { } previous)
            {
                var refreshed = projects.FirstOrDefault(project => project.Id == previous.Id);
                if (refreshed == null || !string.Equals(previous.RootPath, refreshed.RootPath, StringComparison.OrdinalIgnoreCase))
                {
                    ClearScanView();
                    selectedProject = refreshed;
                    FolderPath.Text = refreshed?.RootPath ?? "No folder configured";
                    ProjectTitle.Text = refreshed?.Name ?? "Select a project";
                    StatusText.Text = "The saved project folder changed. Scan its current folder before reviewing files.";
                }
                else selectedProject = refreshed;
            }
            var preferredId = selectId ?? selectedProject?.Id;
            ProjectList.ItemsSource = projects.Where(p => p.Name.Contains(ProjectSearch.Text, StringComparison.OrdinalIgnoreCase) || (p.RootPath?.Contains(ProjectSearch.Text, StringComparison.OrdinalIgnoreCase) ?? false)).Select(p => new ProjectChoice(p, projectSummaries.GetValueOrDefault(p.Id) ?? "Not scanned this session")).ToList();
            ProjectList.SelectedItem = ((IEnumerable<ProjectChoice>)ProjectList.ItemsSource).FirstOrDefault(p => p.Project.Id == preferredId);
            if (ProjectList.SelectedItem is ProjectChoice current)
            {
                if (selectedProject != null && !string.Equals(selectedProject.RootPath, current.Project.RootPath, StringComparison.OrdinalIgnoreCase))
                {
                    ClearScanView();
                    StatusText.Text = "The saved project folder changed. Scan its current folder before reviewing files.";
                }
                selectedProject = current.Project;
                FolderPath.Text = current.Project.RootPath ?? "No folder configured";
            }
            CatalogStatus.Text = $"{projects.Count} projects · {projects.Count(p => p.Availability != "Available")} unavailable";
            OverviewProjects.Text = $"{projects.Count} saved projects. Review backups, documents and release preparation by folder.";
            ProjectSpace.SetLabels(projects); StorageExplorer.SetLabels(projects);
        }
        finally { refreshingCatalog = false; }
    }

    private void EnsureCatalog()
    {
        if (catalogError != null) throw new SweepControlException(409, "catalog_unavailable", catalogError);
    }

    private void SaveManualProject(string path)
    {
        EnsureCatalog();
        var project = catalog.AddManual(new DirectoryInfo(path).Name, path);
        SelectProject(project);
    }

    private void SelectProject(SweepProject project)
    {
        RequireIdle();
        if (selectedProject?.Id != project.Id || !string.Equals(selectedProject?.RootPath, project.RootPath, StringComparison.OrdinalIgnoreCase)) ClearScanView();
        selectedProject = project;
        ProjectTitle.Text = project.Name;
        if (projectReports.TryGetValue(project.Id, out var cached) && string.Equals(cached.Report.Root, project.RootPath, StringComparison.OrdinalIgnoreCase))
        {
            report = cached.Report; operation = cached.Operation;
            PresentProjectReport(report, cached.Space);
        }
        ShowPage("projects");
        FolderPath.Text = project.RootPath ?? "No folder configured";
        StatusText.Text = report != null ? $"Showing saved session results from {report.FinishedUtc.ToLocalTime():g}. Select Rescan for current files." : project.Availability == "Available" ? "Project selected. Start a scan to review its storage." : "Project folder is unavailable: " + project.Availability;
        RefreshProjects(project.Id);
        SetBusy(false);
        ProjectSelectionPresented();
    }

    private void ClearScanView()
    {
        report = null;
        operation = null;
        ProjectReview.SetReport(null); ProjectSpace.SetReport(null);
        ScriptsGrid.ItemsSource = null;
        TotalSize.Text = EligibleSize.Text = DocsSize.Text = "—";
        FileCount.Text = "Waiting for scan";
        CompactProjectMetrics.Text = "No scan yet";
        WarningsText.Text = ScriptDetails.Text = "";
    }

    private void Project_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (refreshingCatalog || busy || ProjectList.SelectedItem is not ProjectChoice choice) return;
        SelectProject(choice.Project);
    }

    private void ProjectSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized || catalog == null || busy || DesktopTools.IsRefreshing) return;
        try { RefreshProjects(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            CatalogStatus.Text = "Project catalog could not be refreshed: " + error.Message;
        }
    }

    private async Task<object> ImportProjects(CancellationToken ct = default)
    {
        RequireIdle(); EnsureCatalog(); SetBusy(true);
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            CatalogStatus.Text = "Reading the complete DevHub project catalog…";
            var projects = await catalog.ImportDevHubAsync(cancellation.Token);
            RefreshProjects();
            return new { count = projects.Count, projects };
        }
        catch (OperationCanceledException) { CatalogStatus.Text = "Import cancelled; saved projects were retained."; throw; }
        catch (Exception ex) { CatalogStatus.Text = "DevHub import failed; saved projects were retained. " + ex.Message; throw new SweepControlException(409, "import_failed", ex.Message); }
        finally { SetBusy(false); }
    }

    private async void ImportDevHub_Click(object sender, RoutedEventArgs e)
    {
        try { await ImportProjects(); }
        catch (Exception ex) { CatalogStatus.Text = "DevHub import failed; saved projects were retained. " + ex.Message; }
    }

    private async void ScanProject_Click(object sender, RoutedEventArgs e)
    {
        try { await Scan(SelectedRoot()); }
        catch (Exception ex) { ShowError(ex); }
    }

    private string SelectedRoot()
    {
        if (selectedProject == null || string.IsNullOrWhiteSpace(selectedProject.RootPath)) throw new SweepControlException(409, "project_unavailable", "Select a project with a configured folder first.");
        try { return PathSafety.Root(selectedProject.RootPath); }
        catch (IOException ex) { throw new SweepControlException(409, "project_unavailable", ex.Message); }
        catch (UnauthorizedAccessException ex) { throw new SweepControlException(409, "project_unavailable", ex.Message); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { throw new SweepControlException(409, "project_unavailable", "The configured project folder is invalid: " + ex.Message); }
    }

    private void RequireIdle()
    {
        if (busy || DesktopTools.IsRefreshing || nativeDialogDepth != 0 || OwnedWindows.Count != 0) throw new SweepControlException(409, "busy", "Wait for the current operation or close its dialog first.");
    }

    private T ShowNativeDialog<T>(Func<T> show)
    {
        RequireIdle();
        nativeDialogDepth++;
        try { return show(); }
        finally { nativeDialogDepth--; }
    }

    private ScanOperation ExactOperation(string? operationId, bool completed = false)
    {
        if (string.IsNullOrWhiteSpace(operationId)) throw new SweepControlException(400, "operation_required", "An exact operationId is required.");
        if (operation == null || operation.OperationId != operationId) throw new SweepControlException(404, "operation_not_found", "This scan operation is no longer current.");
        if (completed && (operation.Status != "completed" || report == null)) throw new SweepControlException(409, "scan_incomplete", "Wait for this scan to complete.");
        return operation;
    }

    private object ScanState(ScanOperation active) => new
    {
        active.OperationId, active.ProjectId, active.Root, active.Status, active.StartedUtc, active.FinishedUtc, active.Progress, active.Error,
        summary = active.Status == "completed" && report != null ? new { report.Complete, report.FileCount, report.TotalBytes, report.ReviewBytes, report.EligibleBytes, findingCount = report.Findings.Count, scriptFindingCount = report.ScriptFindings.Count, report.Warnings } : null
    };

    public async Task<object?> ExecuteAsync(SweepAction action, SweepRequest request, CancellationToken ct) =>
        await Dispatcher.InvokeAsync(() => ExecuteControlOnUi(action, request, ct)).Task.Unwrap();

    private async Task<object?> ExecuteControlOnUi(SweepAction action, SweepRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        switch (action)
        {
            case SweepAction.GetState:
                return new { app = "XA Sweep", version = App.ProductVersion, readOnly = true, page, busy = busy || DesktopTools.IsRefreshing, nativeDialogOpen = nativeDialogDepth != 0, selectedProjectId = selectedProject?.Id, operationId = operation?.OperationId, status = StatusText.Text, catalogError, desktop = new { mode = DesktopTools.Mode.ToString(), refreshing = DesktopTools.IsRefreshing, refreshId = DesktopTools.CurrentRefreshId, count = DesktopTools.CurrentSnapshot == null ? (int?)null : DesktopTools.CurrentSnapshotCount, status = DesktopTools.RefreshStatus, error = DesktopTools.RefreshError, snapshotCapturedUtc = DesktopTools.SnapshotCapturedUtc, hasSnapshot = DesktopTools.CurrentSnapshot != null }, storage = storageOperation == null ? null : StorageState(), scan = operation == null ? null : ScanState(operation) };
            case SweepAction.GetProjects:
                EnsureCatalog();
                var projects = catalog.GetProjects();
                return new { count = projects.Count, projects };
            case SweepAction.ImportDevHub:
                return await ImportProjects(ct);
            case SweepAction.AddManualProject:
                RequireIdle(); EnsureCatalog();
                if (string.IsNullOrWhiteSpace(request.Path)) throw new SweepControlException(400, "path_required", "A project folder is required.");
                SweepProject added;
                try { added = catalog.AddManual(request.Name ?? new DirectoryInfo(request.Path).Name, request.Path); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { throw new SweepControlException(400, "invalid_project", ex.Message); }
                catch (IOException ex) { throw new SweepControlException(409, "catalog_unavailable", ex.Message); }
                RefreshProjects();
                return added;
            case SweepAction.SelectProject:
                RequireIdle(); EnsureCatalog();
                var selected = catalog.GetProjects().SingleOrDefault(p => p.Id == request.ProjectId) ?? throw new SweepControlException(404, "project_not_found", "Unknown saved project ID.");
                SelectProject(selected);
                return selected;
            case SweepAction.StartScan:
                RequireIdle();
                if (request.ProjectId != null)
                {
                    EnsureCatalog();
                    SelectProject(catalog.GetProjects().SingleOrDefault(p => p.Id == request.ProjectId) ?? throw new SweepControlException(404, "project_not_found", "Unknown saved project ID."));
                }
                var path = SelectedRoot();
                _ = ScanCore(path, false);
                return ScanState(operation!);
            case SweepAction.GetScan:
                return ScanState(ExactOperation(request.OperationId));
            case SweepAction.GetFindings:
                ExactOperation(request.OperationId, completed: true);
                if (request.Offset < 0 || request.Limit is < 1 or > 500) throw new SweepControlException(400, "invalid_page", "offset must be nonnegative; limit must be between 1 and 500.");
                return new { request.OperationId, request.Offset, request.Limit, total = report!.Findings.Count, items = report.Findings.Skip(request.Offset).Take(request.Limit).Select((f, i) => new { index = request.Offset + i, f.Path, f.Bytes, f.Kind, f.Reason, f.CanRecycle, f.Survivor, f.Hash, f.LastWriteUtc }).ToArray() };
            case SweepAction.CancelScan:
                var cancel = ExactOperation(request.OperationId);
                if (cancel.Status != "running") throw new SweepControlException(409, "scan_not_running", "This scan is already finished.");
                cancellation?.Cancel();
                return new { cancel.OperationId, cancellationRequested = true };
            case SweepAction.ExportReport:
                RequireIdle(); ExactOperation(request.OperationId, completed: true);
                var reportDirectory = Path.Combine(dataDirectory, "Reports");
                PathSafety.NoLinks(dataDirectory);
                Directory.CreateDirectory(reportDirectory);
                PathSafety.NoLinks(reportDirectory);
                var destination = Path.Combine(reportDirectory, "scan-" + operation!.OperationId + ".json");
                if (File.Exists(destination)) throw new SweepControlException(409, "report_exists", "This scan was already exported to " + destination);
                var exportingReport = report!;
                await SaveProjectReportAsync(exportingReport, destination, ct);
                StatusText.Text = "Report saved: " + destination;
                return new { request.OperationId, path = destination };
            case SweepAction.OpenCleanupReview:
                throw new SweepControlException(403, "read_only", "XA Sweep is in read-only mode. Inspect findings in the project review tree; cleanup actions are disabled.");
            case SweepAction.GetDrives:
                return StorageScanner.GetDrives();
            case SweepAction.StartStorageScan:
                RequireIdle();
                if (string.IsNullOrWhiteSpace(request.Path)) throw new SweepControlException(400, "path_required", "Choose a local drive or folder.");
                ShowPage("storage");
                _ = ScanStorage(request.Path);
                return StorageState();
            case SweepAction.GetStorageScan:
                ExactStorage(request.OperationId);
                return StorageState();
            case SweepAction.GetStorageChildren:
                ExactStorage(request.OperationId);
                if (request.Offset < 0 || request.Limit is < 1 or > 500) throw new SweepControlException(400, "invalid_page", "offset must be nonnegative; limit must be between 1 and 500.");
                if (storageReport == null) throw new SweepControlException(409, "scan_incomplete", "Wait for the storage scan to finish.");
                var currentPath = request.Path ?? storageReport.Root;
                if (!storageReport.Directories.Any(d => d.Path.Equals(currentPath, StringComparison.OrdinalIgnoreCase))) throw new SweepControlException(404, "folder_not_found", "Folder not found in this scan.");
                var dirs = storageReport.Directories.Where(d => string.Equals(d.ParentPath, currentPath, StringComparison.OrdinalIgnoreCase)).ToArray();
                return new { request.OperationId, path = currentPath, total = dirs.Length, items = dirs.Skip(request.Offset).Take(request.Limit).ToArray(), directory = storageReport.Directories.First(d => d.Path.Equals(currentPath, StringComparison.OrdinalIgnoreCase)) };
            case SweepAction.CancelStorageScan:
                ExactStorage(request.OperationId);
                if (storageOperation!.Status != "running") throw new SweepControlException(409, "scan_not_running", "This storage scan is already finished.");
                cancellation?.Cancel();
                return new { request.OperationId, cancellationRequested = true };
            case SweepAction.ShowPage:
                if (request.Name is not ("overview" or "storage" or "projects" or "desktop" or "apps" or "processes")) throw new SweepControlException(400, "invalid_page", "Choose overview, storage, projects, desktop, apps or processes.");
                ShowPage(request.Name);
                return new { page };
            case SweepAction.RefreshDesktop:
                RequireIdle();
                if (request.Name is not ("apps" or "processes" or "desktop")) throw new SweepControlException(400, "invalid_page", "Choose apps, processes or desktop.");
                ShowPage(request.Name);
                var refreshedInventory = await DesktopTools.RefreshAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (refreshedInventory.Status != "completed" || refreshedInventory.Snapshot == null)
                    throw new SweepControlException(409, refreshedInventory.Status == "replaced" ? "view_changed" : "inventory_" + refreshedInventory.Status,
                        refreshedInventory.Error ?? "The requested inventory did not complete. Refresh it explicitly.");
                return new { page = request.Name, refreshId = refreshedInventory.RefreshId, count = refreshedInventory.Count, status = "completed", snapshot = refreshedInventory.Snapshot };
            case SweepAction.ShowApp:
                Show(); WindowState = WindowState.Normal; Activate();
                return new { shown = true };
            case SweepAction.ShutdownApp:
                RequireIdle();
                _ = CloseAfterResponse();
                return new { shutdownRequested = true };
            default:
                throw new SweepControlException(404, "unsupported_action", "Unsupported action.");
        }
    }

    private async Task CloseAfterResponse()
    {
        await Task.Delay(500);
        if (!busy && !DesktopTools.IsRefreshing && nativeDialogDepth == 0 && OwnedWindows.Count == 0) Close();
    }

    private sealed record ProjectChoice(SweepProject Project, string Summary)
    {
        public string Detail => $"{Project.Name} · {Project.Source}{(Project.Archived ? " · archived" : "")}{(Project.Availability == "Available" ? "" : " · " + Project.Availability)}";
    }

    private sealed class ScanOperation(string id, string? projectId, string root)
    {
        public string OperationId { get; } = id;
        public string? ProjectId { get; } = projectId;
        public string Root { get; } = root;
        public string Status { get; set; } = "running";
        public DateTime StartedUtc { get; } = DateTime.UtcNow;
        public DateTime? FinishedUtc { get; set; }
        public ScanProgress? Progress { get; set; }
        public string? Error { get; set; }
    }
}

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using XASweep.Control;
using XASweep.Core;

namespace XASweep.App;

public partial class MainWindow
{
    private StorageScanReport? storageReport;
    private StorageOperation? storageOperation;

    private void RefreshDrives()
    {
        var drives = StorageScanner.GetDrives();
        DriveCombo.ItemsSource = drives.Where(d => d.IsReady && d.DriveType == "Fixed").Select(d => new DriveChoice(d)).ToArray();
        if (DriveCombo.Items.Count > 0) DriveCombo.SelectedIndex = 0;
        DriveCards.Children.Clear();
        foreach (var drive in drives)
        {
            var stack = new StackPanel { Width = 285 };
            stack.Children.Add(new TextBlock { Text = drive.Name, FontSize = 19, FontWeight = FontWeights.SemiBold });
            stack.Children.Add(new TextBlock { Text = drive.RootPath + " · " + drive.DriveType, FontSize = 12, Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 7, 0, 12) });
            stack.Children.Add(new ProgressBar { Value = drive.TotalBytes > 0 ? (drive.UsedBytes ?? 0) * 100d / drive.TotalBytes.Value : 0, Maximum = 100, Height = 8, Background = (Brush)new BrushConverter().ConvertFromString("#152139")!, Foreground = (Brush)new BrushConverter().ConvertFromString("#588FE1")!, BorderThickness = new Thickness(0) });
            stack.Children.Add(new TextBlock { Text = drive.IsReady ? $"{Size(drive.UsedBytes ?? 0)} used  /  {Size(drive.TotalBytes ?? 0)}" : drive.Error ?? "Drive unavailable", Margin = new Thickness(0, 12, 0, 4) });
            stack.Children.Add(new TextBlock { Text = drive.IsReady ? $"{Size(drive.FreeBytes ?? 0)} free · {(drive.DriveType == "Fixed" ? "click to analyze" : "choose a subfolder in Storage explorer")}" : "Not ready", Foreground = Brushes.LightSteelBlue, FontSize = 12 });
            var button = new Button { Content = stack, Padding = new Thickness(22), Margin = new Thickness(0, 0, 14, 14), IsEnabled = drive.IsReady && drive.DriveType == "Fixed" };
            button.Click += async (_, _) => { try { RequireIdle(); ShowPage("storage"); await ScanStorage(drive.RootPath); } catch (Exception e) { ShowError(e); } };
            DriveCards.Children.Add(button);
        }
    }

    private void RefreshDrives_Click(object sender, RoutedEventArgs e) => RefreshDrives();
    private async void AnalyzeDrive_Click(object sender, RoutedEventArgs e)
    {
        if (DriveCombo.SelectedItem is not DriveChoice choice) return;
        try { RequireIdle(); await ScanStorage(choice.Drive.RootPath); } catch (Exception ex) { ShowError(ex); }
    }
    private async void StorageFolder_Click(object sender, RoutedEventArgs e)
    {
        using var picker = new System.Windows.Forms.FolderBrowserDialog { Description = "Analyze storage in a folder", UseDescriptionForTitle = true };
        if (ShowNativeDialog(() => picker.ShowDialog()) != System.Windows.Forms.DialogResult.OK) return;
        try { await ScanStorage(picker.SelectedPath); } catch (Exception ex) { ShowError(ex); }
    }

    private async Task ScanStorage(string path)
    {
        RequireIdle(); SetBusy(true); storageReport = null; StorageExplorer.SetReport(null);
        DriveCapacityText.Text = "Scanning " + path + " · totals will appear when this scan finishes.";
        var active = storageOperation = new StorageOperation(Guid.NewGuid().ToString("N"), path);
        cancellation = new();
        var progress = new Progress<StorageScanProgress>(p => { if (active.Status != "running") return; active.Progress = p; StatusText.Text = $"Storage scan · {p.Files:N0} files · {Size(p.Bytes)} · {p.Path}"; });
        try
        {
            storageReport = await Task.Run(() => new StorageScanner().Scan(path, progress: progress, cancellation: cancellation.Token));
            active.Status = storageReport.Cancelled ? "cancelled" : "completed";
            StorageExplorer.SetReport(storageReport);
            DriveCapacityText.Text = storageReport.Drive is { IsReady: true } drive ? $"Drive: {Size(drive.UsedBytes ?? 0)} used · {Size(drive.FreeBytes ?? 0)} free of {Size(drive.TotalBytes ?? 0)}. Scanned here: {Size(storageReport.LogicalBytes)} logical{(storageReport.Complete ? "" : " (partial)")}." : $"Scanned: {Size(storageReport.LogicalBytes)} logical · {(storageReport.Complete ? "complete" : "partial")}.";
            StatusText.Text = $"Storage scan {(storageReport.Cancelled ? "cancelled — partial results" : storageReport.Complete ? "complete" : "partial")} · {storageReport.FileCount:N0} files · {storageReport.DirectoryCount:N0} folders · read-only";
        }
        catch (Exception ex) { active.Status = "failed"; active.Error = ex.Message; DriveCapacityText.Text = "No results for this storage scan. Select a drive or folder to try again."; StatusText.Text = "Storage scan failed: " + ex.Message; }
        finally { active.FinishedUtc = DateTime.UtcNow; SetBusy(false); }
    }

    private void ExactStorage(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new SweepControlException(400, "operation_required", "An exact storage operation ID is required.");
        if (storageOperation?.OperationId != id) throw new SweepControlException(404, "operation_not_found", "This storage operation is no longer current.");
    }
    private object? StorageState() => storageOperation == null ? null : new
    {
        storageOperation.OperationId, storageOperation.Root, storageOperation.Status, storageOperation.StartedUtc, storageOperation.FinishedUtc, storageOperation.Progress, storageOperation.Error,
        summary = storageReport == null ? null : new { storageReport.LogicalBytes, storageReport.FileCount, storageReport.DirectoryCount, storageReport.Complete, storageReport.Cancelled, storageReport.LimitReached, storageReport.SkippedFiles, storageReport.SkippedDirectories, storageReport.Warnings, storageReport.Drive }
    };
    private sealed record DriveChoice(StorageDrive Drive)
    {
        public string Label => $"{Drive.RootPath}  {Drive.Name}  · {Size(Drive.TotalBytes ?? 0)}";
    }
    private sealed class StorageOperation(string id, string root)
    {
        public string OperationId { get; } = id;
        public string Root { get; } = root;
        public string Status { get; set; } = "running";
        public DateTime StartedUtc { get; } = DateTime.UtcNow;
        public DateTime? FinishedUtc { get; set; }
        public StorageScanProgress? Progress { get; set; }
        public string? Error { get; set; }
    }
}

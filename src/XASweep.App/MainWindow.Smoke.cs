using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace XASweep.App;

public partial class MainWindow
{
    private async Task CaptureProfile(SmokeProfile profile)
    {
        Width = profile.Width / profile.Scale;
        Height = profile.Height / profile.Scale;
        ApplyResponsiveLayout();
        ShowPage(profile.Mode == "project-space" ? "projects" : profile.Mode);
        if (profile.Mode is "projects" or "project-space")
        {
            await Scan(profile.TargetPath);
            if (report == null || operation?.Status != "completed") throw new IOException("Smoke project scan failed.");
            await ProjectReview.PresentationReady;
            if (profile.Search != null)
            {
                ((TextBox)ProjectReview.FindName("SearchBox")).Text = profile.Search;
                await Task.Delay(350);
                await ProjectReview.PresentationReady;
            }
            if (profile.Flat) ((RadioButton)ProjectReview.FindName("FlatMode")).IsChecked = true;
            if (profile.Mode == "project-space") ProjectTabs.SelectedIndex = 1;
            if (profile.ProjectTab is { } tab) ProjectTabs.SelectedIndex = tab;
            if (profile.NavigatePath != null && !ProjectSpace.Navigate(profile.NavigatePath)) throw new IOException("Smoke project folder was not inventoried.");
            if (profile.OpenCatalog) { narrowCatalogOpen = true; ApplyResponsiveLayout(); }
        }
        else if (profile.Mode == "storage")
        {
            await ScanStorage(profile.TargetPath);
            if (storageReport == null) throw new IOException("Smoke storage scan failed.");
            if (profile.NavigatePath != null && !StorageExplorer.Navigate(profile.NavigatePath)) throw new IOException("Smoke storage folder was not inventoried.");
        }
        else if (profile.Mode is "apps" or "processes" or "desktop")
        {
            await NavigateFromUserAsync(profile.Mode);
            if (DesktopTools.CurrentSnapshot == null || DesktopTools.RefreshStatus != "completed") throw new IOException("Smoke inventory first-use navigation failed.");
        }
        await Dispatcher.InvokeAsync(() => { UpdateLayout(); if (profile.ScrollBottom) PageScroll.ScrollToBottom(); }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(100);
        UpdateLayout();
        // Rasterize at the requested density and matching logical viewport, without changing OS settings.
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(ShellGrid.ActualWidth * profile.Scale), (int)Math.Ceiling(ShellGrid.ActualHeight * profile.Scale), 96 * profile.Scale, 96 * profile.Scale, PixelFormats.Pbgra32);
        bitmap.Render(ShellGrid);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = new FileStream(profile.OutputPath, FileMode.CreateNew)) encoder.Save(stream);
        var visibleControls = new List<object>();
        void Inspect(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is FrameworkElement e && e.IsVisible && !string.IsNullOrEmpty(e.Name))
                {
                    var origin = e.TranslatePoint(new Point(), ShellGrid);
                    visibleControls.Add(new { e.Name, type = e.GetType().Name, x = origin.X, y = origin.Y, width = e.ActualWidth, height = e.ActualHeight });
                }
                Inspect(child);
            }
        }
        Inspect(ShellGrid);
        using (var stream = new FileStream(profile.OutputPath + ".json", FileMode.CreateNew))
            JsonSerializer.Serialize(stream, new { profile, nativeDpi = VisualTreeHelper.GetDpi(this), logicalWidth = ActualWidth, logicalHeight = ActualHeight, imageWidth = bitmap.PixelWidth, imageHeight = bitmap.PixelHeight, scrollExtent = PageScroll.ExtentHeight, scrollViewport = PageScroll.ViewportHeight, visibleControls }, new JsonSerializerOptions { WriteIndented = true });
        Close();
    }
}

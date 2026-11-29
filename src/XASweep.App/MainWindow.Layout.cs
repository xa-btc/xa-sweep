using System.Windows;
using System.Windows.Controls;

namespace XASweep.App;

public partial class MainWindow
{
    private bool narrowCatalogOpen;
    private bool? priorNarrow;

    private void InitializeResponsiveLayout()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Min(Width, area.Width - 32));
        Height = Math.Max(MinHeight, Math.Min(Height, area.Height - 32));
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        ApplyResponsiveLayout();
    }

    private void ApplyResponsiveLayout()
    {
        var narrow = (ActualWidth > 0 ? ActualWidth : Width) < 1420;
        var compact = (ActualHeight > 0 ? ActualHeight : Height) < 800;
        ProjectMetrics.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactProjectMetrics.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        FolderPath.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ProjectTitle.ToolTip = FolderPath.Text;
        PageBody.MinHeight = page == "overview" ? 0 : page == "projects" ? compact ? 660 : 790 : 600;
        if (priorNarrow != narrow) { narrowCatalogOpen = selectedProject == null && report == null; priorNarrow = narrow; }
        CatalogToggleButton.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        CatalogToggleButton.Content = narrowCatalogOpen ? "Back to project review" : "Choose project / add folder";
        ProjectCatalogPanel.Visibility = !narrow || narrowCatalogOpen ? Visibility.Visible : Visibility.Collapsed;
        ProjectDetailPanel.Visibility = !narrow || !narrowCatalogOpen ? Visibility.Visible : Visibility.Collapsed;
        CatalogColumn.Width = !narrow ? new GridLength(260) : narrowCatalogOpen ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        CatalogGutter.Width = new GridLength(narrow ? 0 : 18);
        ProjectContentColumn.Width = !narrow || !narrowCatalogOpen ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    private void ToggleCatalog_Click(object sender, RoutedEventArgs e) { narrowCatalogOpen = !narrowCatalogOpen; ApplyResponsiveLayout(); }
    private void ProjectSelectionPresented() { narrowCatalogOpen = false; ApplyResponsiveLayout(); }
}

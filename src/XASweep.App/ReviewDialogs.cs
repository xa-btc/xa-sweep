using System.Windows;
using System.Windows.Controls;
using XASweep.Core;

namespace XASweep.App;

public sealed class CleanupReview : Window
{
    public string TypedPhrase => "";
    public CleanupReview(CleanupPlan plan) => throw new NotSupportedException("XA Sweep is read-only; cleanup confirmation is unavailable.");
}

public sealed class ProjectPicker : Window
{
    public string? SelectedPath { get; private set; }

    public ProjectPicker(List<ProjectLocation> projects, Rect? availableWorkArea = null)
    {
        SetResourceReference(StyleProperty, "AppWindow");
        var area = availableWorkArea ?? SystemParameters.WorkArea;
        MaxWidth = Math.Max(1, area.Width - 24); MaxHeight = Math.Max(1, area.Height - 24);
        Width = Math.Min(1000, MaxWidth); Height = Math.Min(620, MaxHeight);
        MinWidth = Math.Min(480, Width); MinHeight = Math.Min(320, Height);
        Title = "Choose a project — XA Sweep"; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new DockPanel { Margin = new Thickness(22) };
        var title = new TextBlock { Text = projects.Count == 0 ? "No project entry points were found. Choose another workspace to try again." : $"{projects.Count} projects found. Select one project to scan.", FontSize = 20, Margin = new Thickness(0, 0, 0, 18), TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(title, Dock.Top); panel.Children.Add(title);
        var choose = new Button { Name = "AnalyzeProject", Content = "Analyze Selected Project", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 15, 0, 0), IsEnabled = false, IsDefault = true };
        DockPanel.SetDock(choose, Dock.Bottom); panel.Children.Add(choose);
        var list = new ListBox { ItemsSource = projects, DisplayMemberPath = "Path", Background = System.Windows.Media.Brushes.Transparent, Foreground = System.Windows.Media.Brushes.White };
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        list.SelectionChanged += (_, _) => choose.IsEnabled = list.SelectedItem is ProjectLocation;
        choose.Click += (_, _) => { if (list.SelectedItem is ProjectLocation project) { SelectedPath = project.Path; DialogResult = true; } };
        panel.Children.Add(list); Content = panel;
    }
}

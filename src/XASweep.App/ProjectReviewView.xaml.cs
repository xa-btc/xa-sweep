using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using XASweep.Core;

namespace XASweep.App;

public partial class ProjectReviewView : System.Windows.Controls.UserControl
{
    private readonly ObservableCollection<ReviewTreeNode> roots = new();
    private readonly ObservableCollection<ReviewFile> flatRows = new();
    private readonly DispatcherTimer searchDelay = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private CancellationTokenSource? reportCancellation;
    private CancellationTokenSource? filterCancellation;
    private int generation;
    private int pageSize = 250;
    private bool updatingFilters;
    public ProjectReviewModel? ViewModel { get; private set; }
    public ProjectReviewResult? CurrentView { get; private set; }
    public Task PresentationReady { get; private set; } = Task.CompletedTask;
    public int MaxDisplayedFileChildren
    {
        get => pageSize;
        set { if (value < 1 || value > 5000) throw new ArgumentOutOfRangeException(nameof(value)); pageSize = value; if (ViewModel != null) PresentationReady = ApplyFiltersAsync(); }
    }

    public ProjectReviewView()
    {
        InitializeComponent();
        FolderTree.ItemsSource = roots;
        FlatGrid.ItemsSource = flatRows;
        searchDelay.Tick += (_, _) => { searchDelay.Stop(); PresentationReady = ApplyFiltersAsync(); };
    }

    public void SetReport(ScanReport? report)
    {
        Dispatcher.VerifyAccess();
        searchDelay.Stop();
        reportCancellation?.Cancel();
        reportCancellation?.Dispose();
        reportCancellation = null;
        filterCancellation?.Cancel();
        generation++;
        ViewModel = null;
        CurrentView = null;
        roots.Clear();
        flatRows.Clear();
        updatingFilters = true;
        CategoryBox.ItemsSource = null;
        KindBox.ItemsSource = null;
        SearchBox.Text = "";
        updatingFilters = false;
        TreeMode.IsChecked = true;
        DetailsBox.Text = "Choose a folder or file to inspect its details.";
        EmptyMessage.Visibility = Visibility.Visible;
        MoreFlatButton.Visibility = Visibility.Collapsed;
        MatchSummary.Text = "Folder totals include every matching descendant. Largest folders appear first.";
        if (report == null)
        {
            InventorySummary.Text = "Choose a project and run a scan to explore its folders.";
            EmptyMessage.Text = "Scan a project to view its folders and files.";
            ViewStatus.Text = "Folder children load as you expand them. Nothing is modified.";
            PresentationReady = Task.CompletedTask;
            return;
        }
        reportCancellation = new CancellationTokenSource();
        InventorySummary.Text = $"Preparing the read-only view of {report.FileCount:N0} inventoried files...";
        EmptyMessage.Text = "Organizing folders and findings...";
        ViewStatus.Text = "Preparing complete folder totals in the background.";
        PresentationReady = LoadReportAsync(report, generation, reportCancellation.Token);
    }

    private async Task LoadReportAsync(ScanReport report, int expectedGeneration, CancellationToken cancellationToken)
    {
        try
        {
            var model = await Task.Run(() => ProjectReviewModel.Create(report, cancellationToken), cancellationToken);
            if (expectedGeneration != generation || cancellationToken.IsCancellationRequested) return;
            ViewModel = model;
            InventorySummary.Text = $"Inventory: {model.FileCount:N0} files / {ProjectReviewModel.FormatBytes(model.TotalBytes)}. Documents, data and recovery preserved: {model.PreservedFileCount:N0} files / {ProjectReviewModel.FormatBytes(model.PreservedBytes)}." + (model.Complete ? "" : " Scan incomplete: totals cover only the files inventoried.");
            updatingFilters = true;
            CategoryBox.ItemsSource = model.Categories;
            KindBox.ItemsSource = model.Kinds;
            CategoryBox.SelectedIndex = 0;
            KindBox.SelectedIndex = 0;
            updatingFilters = false;
            await ApplyFiltersAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (expectedGeneration == generation) ShowError(error); }
    }

    private async Task ApplyFiltersAsync()
    {
        if (ViewModel == null || updatingFilters) return;
        filterCancellation?.Cancel();
        filterCancellation?.Dispose();
        filterCancellation = new CancellationTokenSource();
        var cancellationToken = filterCancellation.Token;
        var model = ViewModel;
        var expectedGeneration = generation;
        var search = SearchBox.Text;
        var category = CategoryBox.SelectedValue as string;
        var kind = KindBox.SelectedValue as string;
        ViewStatus.Text = "Updating matching folder totals...";
        try
        {
            var result = await Task.Run(() => model.Filter(search, category, kind, cancellationToken), cancellationToken);
            if (expectedGeneration != generation || cancellationToken.IsCancellationRequested) return;
            CurrentView = result;
            roots.Clear();
            flatRows.Clear();
            if (result.Files.Count > 0) roots.Add(new ReviewTreeNode(result.Root, pageSize) { IsExpanded = true });
            AppendFlatPage();
            MatchSummary.Text = $"{result.Files.Count:N0} of {result.InventoryFileCount:N0} files / {ProjectReviewModel.FormatBytes(result.Root.Bytes)} / {result.Root.FindingCount:N0} findings";
            EmptyMessage.Text = "No files match the current search and filters.";
            EmptyMessage.Visibility = result.Files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            DetailsBox.Text = result.Root.Details();
            RefreshStatus();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (expectedGeneration == generation && !cancellationToken.IsCancellationRequested) ShowError(error); }
    }

    private void ShowError(Exception error)
    {
        roots.Clear(); flatRows.Clear(); CurrentView = null;
        EmptyMessage.Text = "The review view could not be prepared. The scan report is unchanged.";
        EmptyMessage.Visibility = Visibility.Visible;
        ViewStatus.Text = error.Message;
        MoreFlatButton.Visibility = Visibility.Collapsed;
    }
    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (ViewModel == null || updatingFilters) return;
        searchDelay.Stop(); searchDelay.Start();
    }
    private void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (!updatingFilters && ViewModel != null) PresentationReady = ApplyFiltersAsync(); }
    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (FolderTree == null || FlatGrid == null) return;
        FolderTree.Visibility = TreeMode.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        FlatGrid.Visibility = TreeMode.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        RefreshStatus();
    }
    private void RefreshStatus()
    {
        if (ViewStatus == null || MoreFlatButton == null || CurrentView == null) return;
        var tree = TreeMode.IsChecked == true;
        MoreFlatButton.Visibility = !tree && flatRows.Count < CurrentView.Files.Count ? Visibility.Visible : Visibility.Collapsed;
        ViewStatus.Text = tree
            ? $"Folders show up to {pageSize:N0} direct entries per page; use Show next entries for more. Totals include all {CurrentView.Files.Count:N0} matching files. Nothing is modified."
            : $"Showing {flatRows.Count:N0} of {CurrentView.Files.Count:N0} matching files, largest first. Totals include files not yet displayed. Nothing is modified.";
    }
    private void AppendFlatPage()
    {
        if (CurrentView == null) return;
        var end = Math.Min(flatRows.Count + pageSize, CurrentView.Files.Count);
        while (flatRows.Count < end) flatRows.Add(CurrentView.Files[flatRows.Count]);
    }
    private void MoreFlat_Click(object sender, RoutedEventArgs e) { AppendFlatPage(); RefreshStatus(); }
    private void MoreTree_Click(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { DataContext: ReviewTreeNode node }) node.LoadMore(); e.Handled = true; }
    private void Tree_Selected(object sender, RoutedPropertyChangedEventArgs<object> e) { if (e.NewValue is ReviewTreeNode node) DetailsBox.Text = node.Details(); }
    private void Flat_Selected(object sender, SelectionChangedEventArgs e) { if (FlatGrid.SelectedItem is ReviewFile file) DetailsBox.Text = file.Details(); }
}

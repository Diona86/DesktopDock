using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DesktopDock;

public partial class InstalledAppsWindow : Window
{
    private readonly DockIconService icons;
    private readonly HashSet<string> existingTargets;
    private readonly List<AppRow> allRows = [];
    private readonly IReadOnlyList<InstalledApp>? preloadedApps;
    private CancellationTokenSource? discoveryCts;
    private CancellationTokenSource? iconCts;
    private bool loading;

    public InstalledAppsWindow(DockIconService icons, IEnumerable<string> existingTargets,
        IReadOnlyList<InstalledApp>? preloadedApps = null)
    {
        this.icons = icons;
        this.existingTargets = new HashSet<string>(existingTargets, StringComparer.OrdinalIgnoreCase);
        this.preloadedApps = preloadedApps;
        InitializeComponent();
        if (preloadedApps is not null)
        {
            iconCts = new CancellationTokenSource();
            PopulateApps(preloadedApps, []);
            ApplyFilter();
        }
        Loaded += (_, _) =>
        {
            SearchInput.Focus();
            if (preloadedApps is null)
                _ = LoadAppsAsync();
        };
        Closed += (_, _) => CancelAll();
    }

    internal void ApplyTestFilter(string query, string category)
    {
        CategoryInput.SelectedIndex = category switch
        {
            "desktop" => 1,
            "packaged" => 2,
            _ => 0
        };
        SearchInput.Text = query;
        ApplyFilter();
    }

    internal IReadOnlyList<InstalledApp> SelectedApps { get; private set; } = [];
    internal bool BrowseFilesRequested { get; private set; }

    private async Task LoadAppsAsync()
    {
        var preservedSelections = allRows.Where(row => row.IsSelected)
            .Select(row => row.App.Target)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        CancelAll();
        discoveryCts = new CancellationTokenSource();
        iconCts = new CancellationTokenSource();
        CancellationToken token = discoveryCts.Token;

        loading = true;
        RefreshButton.IsEnabled = false;
        SummaryText.Text = "正在扫描系统已安装应用…";
        EmptyStateText.Text = "正在扫描系统已安装应用…";
        EmptyStateText.Visibility = Visibility.Visible;
        AppList.ItemsSource = null;

        try
        {
            IReadOnlyList<InstalledApp> apps = await Task.Run(() => InstalledAppsService.Discover(token), token);
            if (token.IsCancellationRequested)
                return;

            PopulateApps(apps, preservedSelections);
            loading = false;
            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
            // Window closed or refreshed.
        }
        finally
        {
            loading = false;
            RefreshButton.IsEnabled = true;
        }
    }

    private void PopulateApps(IReadOnlyList<InstalledApp> apps, HashSet<string> preservedSelections)
    {
        allRows.Clear();
        foreach (InstalledApp app in apps)
        {
            var row = new AppRow(app, existingTargets.Contains(app.Target))
            {
                IsSelected = preservedSelections.Contains(app.Target)
            };
            allRows.Add(row);
        }
    }

    private void ApplyFilter()
    {
        if (loading || AppList == null)
            return;

        string query = SearchInput.Text.Trim();
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchInput.Text) ? Visibility.Visible : Visibility.Collapsed;
        int category = CategoryInput.SelectedIndex;

        var filtered = allRows.Where(row =>
        {
            if (category == 1 && row.App.IsPackaged)
                return false;
            if (category == 2 && !row.App.IsPackaged)
                return false;
            if (query.Length == 0)
                return true;

            return row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   row.Detail.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   row.App.Target.Contains(query, StringComparison.OrdinalIgnoreCase);
        }).ToArray();

        AppList.ItemsSource = filtered;
        EmptyStateText.Text = allRows.Count == 0
            ? "未识别到可添加的已安装应用，可通过左下角选择程序文件。"
            : "没有找到匹配的已安装应用。";
        EmptyStateText.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSummary(filtered.Length);
    }

    private void UpdateSummary(int visibleCount)
    {
        int selectedCount = allRows.Count(row => row.IsSelected);
        string baseText = visibleCount == allRows.Count
            ? $"找到 {allRows.Count} 个已安装应用"
            : $"显示 {visibleCount} / {allRows.Count} 个应用";
        SummaryText.Text = selectedCount > 0 ? $"{baseText} · 已选择 {selectedCount} 项" : baseText;
        AddButton.IsEnabled = selectedCount > 0;
        AddButton.Content = selectedCount > 0 ? $"添加所选 ({selectedCount})" : "添加所选";
    }

    private void UpdateSelectionSummary()
    {
        int visibleCount = AppList.ItemsSource is ICollection<AppRow> rows ? rows.Count : AppList.Items.Count;
        UpdateSummary(visibleCount);
    }

    private void FilterChanged(object sender, EventArgs e)
    {
        if (SearchPlaceholder != null && SearchInput != null)
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchInput.Text) ? Visibility.Visible : Visibility.Collapsed;
        ApplyFilter();
    }

    private void RefreshApps(object sender, RoutedEventArgs e) => _ = LoadAppsAsync();

    private void RowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AppRow row })
            EnsureIconLoaded(row);
    }

    private void RowDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is AppRow row)
            EnsureIconLoaded(row);
    }

    private void EnsureIconLoaded(AppRow row)
    {
        if (row.IconRequested || iconCts is null)
            return;

        row.IconRequested = true;
        CancellationToken token = iconCts.Token;
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        int pixels = Math.Max(28, (int)Math.Ceiling(28 * Math.Max(dpi.DpiScaleX, dpi.DpiScaleY)));
        _ = LoadIconAsync(row, pixels, token);
    }

    private static readonly SolidColorBrush DarkIconBackdrop = CreateFrozenBrush(Color.FromRgb(43, 49, 47));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private async Task LoadIconAsync(AppRow row, int pixels, CancellationToken token)
    {
        try
        {
            ImageSource image = await icons.GetTargetAsync(DockItemKind.Application, row.App.Target, pixels, token);
            if (!token.IsCancellationRequested)
                row.SetIcon(image, IsLightMonochrome(image));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Dialog closed or refreshed.
        }
    }

    private static bool IsLightMonochrome(ImageSource image)
    {
        if (image is not BitmapSource bitmap || bitmap.Format != PixelFormats.Pbgra32)
            return false;

        int width = bitmap.PixelWidth;
        int height = bitmap.PixelHeight;
        if (width <= 0 || height <= 0 || width > 256 || height > 256)
            return false;

        int stride = width * 4;
        var pixels = new byte[stride * height];
        bitmap.CopyPixels(pixels, stride, 0);

        int visible = 0;
        long luminanceSum = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte alpha = pixels[i + 3];
            if (alpha < 32)
                continue;
            int blue = pixels[i] * 255 / alpha;
            int green = pixels[i + 1] * 255 / alpha;
            int red = pixels[i + 2] * 255 / alpha;
            visible++;
            luminanceSum += (red * 299 + green * 587 + blue * 114) / 1000;
        }

        return visible > 0 && luminanceSum / visible >= 230;
    }

    private void RowClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AppRow row })
            return;

        if (e.ClickCount == 2)
        {
            row.IsSelected = true;
            UpdateSelectionSummary();
            ConfirmSelection(sender, e);
            e.Handled = true;
            return;
        }

        row.IsSelected = !row.IsSelected;
        UpdateSelectionSummary();
    }

    private void CheckBoxClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        UpdateSelectionSummary();
    }

    private void AppListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && AppList.SelectedItem is AppRow row)
        {
            row.IsSelected = !row.IsSelected;
            UpdateSelectionSummary();
            e.Handled = true;
        }
    }

    private void BrowseFiles(object sender, RoutedEventArgs e)
    {
        BrowseFilesRequested = true;
        DialogResult = false;
    }

    private void ConfirmSelection(object sender, RoutedEventArgs e)
    {
        SelectedApps = allRows.Where(row => row.IsSelected).Select(row => row.App).ToArray();
        if (SelectedApps.Count == 0)
            return;
        DialogResult = true;
    }

    private void CancelAll()
    {
        discoveryCts?.Cancel();
        discoveryCts?.Dispose();
        discoveryCts = null;
        iconCts?.Cancel();
        iconCts?.Dispose();
        iconCts = null;
    }

    private sealed class AppRow(InstalledApp app, bool alreadyAdded) : INotifyPropertyChanged
    {
        private bool isSelected;
        private ImageSource? icon;
        private Brush iconBackdrop = Brushes.Transparent;
        private Thickness iconPadding = new(1);

        public InstalledApp App { get; } = app;
        public string Name => App.Name;
        public string Detail => App.Detail;
        public string Subtitle => $"{App.SourceLabel} · {App.Detail}";
        public Visibility AddedBadgeVisibility => alreadyAdded ? Visibility.Visible : Visibility.Collapsed;
        public bool IconRequested { get; set; }

        public bool IsSelected
        {
            get => isSelected;
            set
            {
                if (isSelected == value)
                    return;
                isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public ImageSource? Icon => icon;
        public Brush IconBackdrop => iconBackdrop;
        public Thickness IconPadding => iconPadding;

        public void SetIcon(ImageSource image, bool needsDarkBackdrop)
        {
            icon = image;
            iconBackdrop = needsDarkBackdrop ? DarkIconBackdrop : Brushes.Transparent;
            iconPadding = needsDarkBackdrop ? new Thickness(4) : new Thickness(1);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconBackdrop)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconPadding)));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}

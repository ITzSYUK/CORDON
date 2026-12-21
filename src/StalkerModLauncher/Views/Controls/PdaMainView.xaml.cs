using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using StalkerModLauncher.Resources;
using StalkerModLauncher.ViewModels;

namespace StalkerModLauncher.Views.Controls;

public partial class PdaMainView : UserControl
{
    private readonly DispatcherTimer _clockTimer;
    private IDisposable? _pageLifetime;
    private bool _isDrawerOpen;

    public PdaMainView()
    {
        InitializeComponent();
        _clockTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        SetActiveTopTab(ProfileTopTabButton);
        UpdateStatusButtonChrome(isProfilePage: true);
    }

    public event RoutedEventHandler? ProfileHealthRequested;
    public event RoutedEventHandler? ProfileSettingsRequested;
    public event RoutedEventHandler? ScreenshotsRequested;
    public event RoutedEventHandler? SavesRequested;
    public event RoutedEventHandler? ModCatalogRequested;
    public event RoutedEventHandler? AboutRequested;
    public event RoutedEventHandler? LogRequested;
    public event RoutedEventHandler? LauncherSettingsRequested;

    internal FrameworkElement? CurrentPage => PageHost.Content as FrameworkElement;
    public bool IsMigrationActive => PageHost.Content is StorageMigrationView { IsTransferring: true };
    internal bool IsDrawerOpen => _isDrawerOpen;

    public bool HandleEscape()
    {
        if (InlineErrorPanel.Visibility == Visibility.Visible)
        {
            InlineErrorPanel.Visibility = Visibility.Collapsed;
            return true;
        }

        if (_isDrawerOpen)
        {
            if (ProfileDrawerView.HandleEscape())
            {
                return true;
            }

            CloseDrawer();
            return true;
        }

        if (PageHost.Visibility == Visibility.Visible && !IsMigrationActive)
        {
            ShowProfilePage();
            return true;
        }

        return false;
    }

    internal bool IsDragRegion(DependencyObject? originalSource, Point positionInView)
    {
        if (originalSource is not null && IsInteractiveElement(originalSource))
        {
            return false;
        }

        if (originalSource is not null && IsDescendantOf(originalSource, PdaTopBar))
        {
            return true;
        }

        var screenBounds = new Rect(
            PdaScreen.TranslatePoint(new Point(0, 0), this),
            new Size(PdaScreen.ActualWidth, PdaScreen.ActualHeight));
        return screenBounds.Width <= 0 || !screenBounds.Contains(positionInView);
    }

    public void ShowError(string title, string message)
    {
        InlineErrorTitle.Text = title;
        InlineErrorMessage.Text = message;
        InlineErrorPanel.Visibility = Visibility.Visible;
    }

    public void ShowPage(
        FrameworkElement page,
        string title,
        string status = "",
        IDisposable? lifetime = null,
        bool showProfileTypeIcon = false)
    {
        if (IsMigrationActive) return;
        CloseDrawer();
        DisposeCurrentPage();
        _pageLifetime = lifetime;
        PageHost.Content = page;
        PageHost.Visibility = Visibility.Visible;
        ProfilePage.Visibility = Visibility.Collapsed;
        EmptyProfilePage.Visibility = Visibility.Collapsed;
        BindingOperations.ClearBinding(PageTitleText, TextBlock.TextProperty);
        BindingOperations.ClearBinding(PageStatusText, TextBlock.TextProperty);
        PageTitleText.Text = title;
        PageStatusText.Text = status;
        ProfileTypeIcon.Visibility = showProfileTypeIcon ? Visibility.Visible : Visibility.Collapsed;
        PageSectionIcon.Visibility = showProfileTypeIcon ? Visibility.Collapsed : Visibility.Visible;
        ProfileReadinessLed.Visibility = Visibility.Collapsed;
        UpdateStatusButtonChrome(isProfilePage: false, statusText: status);
        SetActiveNavigationButton(page switch
        {
            SavesView => SavesNavButton,
            PdaScreenshotsView => ScreenshotsNavButton,
            PdaHealthView => StatusNavButton,
            PdaProfileSettingsView => SettingsNavButton,
            _ => null
        });
        SetActiveTopTab(page switch
        {
            PdaModCatalogView => CatalogTopTabButton,
            PdaLogView => LogTopTabButton,
            PdaAboutView => AboutTopTabButton,
            LauncherSettingsView or StorageMigrationView => LauncherSettingsTopTabButton,
            SavesView or PdaScreenshotsView or PdaHealthView or PdaProfileSettingsView or ConflictExplorerContentView or PdaScanResultsView => ProfileTopTabButton,
            _ => null
        });
    }

    public void ShowProfilePage()
    {
        if (IsMigrationActive) return;
        CloseDrawer();
        DisposeCurrentPage();
        PageHost.Content = null;
        PageHost.Visibility = Visibility.Collapsed;
        ProfilePage.ClearValue(VisibilityProperty);
        EmptyProfilePage.ClearValue(VisibilityProperty);
        PageTitleText.SetBinding(TextBlock.TextProperty, new Binding("SelectedProfile.Name") { FallbackValue = Strings.Profile_NoneSelected });
        PageStatusText.SetBinding(TextBlock.TextProperty, new Binding("SingleLineValidationSummary"));
        ProfileTypeIcon.Visibility = Visibility.Visible;
        PageSectionIcon.Visibility = Visibility.Collapsed;
        ProfileReadinessLed.ClearValue(VisibilityProperty);
        UpdateStatusButtonChrome(isProfilePage: true);
        SetActiveNavigationButton(null);
        SetActiveTopTab(ProfileTopTabButton);
    }

    private void SetActiveNavigationButton(Button? activeButton)
    {
        SavesNavButton.Tag = ReferenceEquals(activeButton, SavesNavButton) ? "Active" : null;
        ScreenshotsNavButton.Tag = ReferenceEquals(activeButton, ScreenshotsNavButton) ? "Active" : null;
        StatusNavButton.Tag = ReferenceEquals(activeButton, StatusNavButton) ? "Active" : null;
        SettingsNavButton.Tag = ReferenceEquals(activeButton, SettingsNavButton) ? "Active" : null;
    }

    private void SetActiveTopTab(Button? activeTab)
    {
        ProfileTopTabButton.Tag = ReferenceEquals(activeTab, ProfileTopTabButton) ? "Active" : null;
        CatalogTopTabButton.Tag = ReferenceEquals(activeTab, CatalogTopTabButton) ? "Active" : null;
        LogTopTabButton.Tag = ReferenceEquals(activeTab, LogTopTabButton) ? "Active" : null;
        AboutTopTabButton.Tag = ReferenceEquals(activeTab, AboutTopTabButton) ? "Active" : null;
        LauncherSettingsTopTabButton.Tag = ReferenceEquals(activeTab, LauncherSettingsTopTabButton) ? "Active" : null;
    }

    private void UpdateStatusButtonChrome(bool isProfilePage, string statusText = "")
    {
        PageStatusButton.IsHitTestVisible = isProfilePage;
        if (isProfilePage)
        {
            PageStatusButton.SetBinding(FrameworkElement.ToolTipProperty, new Binding("ValidationStatusToolTip"));
        }
        else
        {
            BindingOperations.ClearBinding(PageStatusButton, FrameworkElement.ToolTipProperty);
            PageStatusButton.ToolTip = string.IsNullOrWhiteSpace(statusText) ? null : statusText;
        }
    }

    private void PdaMainView_OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateClock();
        _clockTimer.Start();
    }

    private void PdaMainView_OnUnloaded(object sender, RoutedEventArgs e)
    {
        _clockTimer.Stop();
        DisposeCurrentPage();
    }

    private void UpdateClock() => ClockText.Text = DateTime.Now.ToString("HH:mm", CultureInfo.CurrentCulture);

    private void ProfileTab_OnClick(object sender, RoutedEventArgs e) => ShowProfilePage();
    private void CatalogTab_OnClick(object sender, RoutedEventArgs e) => ModCatalogRequested?.Invoke(this, e);
    private void SettingsTab_OnClick(object sender, RoutedEventArgs e) => ProfileSettingsRequested?.Invoke(this, e);
    private void StatusButton_OnClick(object sender, RoutedEventArgs e) => ProfileHealthRequested?.Invoke(this, e);
    private void ScreenshotsButton_OnClick(object sender, RoutedEventArgs e) => ScreenshotsRequested?.Invoke(this, e);
    private void SavesButton_OnClick(object sender, RoutedEventArgs e) => SavesRequested?.Invoke(this, e);
    private void AboutButton_OnClick(object sender, RoutedEventArgs e) => AboutRequested?.Invoke(this, e);
    private void LogButton_OnClick(object sender, RoutedEventArgs e) => LogRequested?.Invoke(this, e);
    private void LauncherSettingsButton_OnClick(object sender, RoutedEventArgs e) => LauncherSettingsRequested?.Invoke(this, e);
    private void MinimizeButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } window)
        {
            window.WindowState = WindowState.Minimized;
        }
    }

    private void PageStatusButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (PageHost.Visibility == Visibility.Visible ||
            (DataContext is MainViewModel { HasProfiles: false }))
        {
            return;
        }

        ProfileHealthRequested?.Invoke(this, e);
    }

    private void PowerButton_OnClick(object sender, RoutedEventArgs e) => Window.GetWindow(this)?.Close();
    private void DismissErrorButton_OnClick(object sender, RoutedEventArgs e) => InlineErrorPanel.Visibility = Visibility.Collapsed;

    private void ProfilesButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (IsMigrationActive) return;
        if (_isDrawerOpen) CloseDrawer(); else OpenDrawer();
    }

    private void ProfileDrawer_OnProfileSelected(object? sender, EventArgs e)
    {
        ShowProfilePage();
    }

    private void DrawerDim_OnMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e) => CloseDrawer();

    private void OpenDrawer()
    {
        _isDrawerOpen = true;
        ProfilesButton.Tag = "Active";
        DrawerDim.Visibility = Visibility.Visible;
        ProfileDrawer.Visibility = Visibility.Visible;
        DrawerTransform.BeginAnimation(
            System.Windows.Media.TranslateTransform.XProperty,
            new DoubleAnimation(-325, 0, TimeSpan.FromMilliseconds(300))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        ProfileDrawer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)));
        DrawerDim.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)));
    }

    private void CloseDrawer()
    {
        if (!_isDrawerOpen) return;

        _isDrawerOpen = false;
        ProfilesButton.Tag = null;
        ProfileDrawerView.ClearFilter();
        var slide = new DoubleAnimation(0, -325, TimeSpan.FromMilliseconds(250))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        slide.Completed += (_, _) =>
        {
            if (_isDrawerOpen)
            {
                return;
            }

            ProfileDrawer.Visibility = Visibility.Collapsed;
            DrawerDim.Visibility = Visibility.Collapsed;
        };
        DrawerTransform.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, slide);
        ProfileDrawer.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200)));
        DrawerDim.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200)));
    }

    private static bool IsInteractiveElement(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is ButtonBase or TextBoxBase or Selector or ScrollBar or Thumb)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static bool IsDescendantOf(DependencyObject? current, DependencyObject ancestor)
    {
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void DisposeCurrentPage()
    {
        var lifetime = _pageLifetime;
        _pageLifetime = null;
        lifetime?.Dispose();
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using StalkerModLauncher.Services;
using StalkerModLauncher.ViewModels;

namespace StalkerModLauncher.Views;

public partial class ModCatalogWindow : Window
{
    public ModCatalogWindow(ModCatalogViewModel viewModel)
    {
        InitializeComponent();
        VirtualizingStackPanel.AddCleanUpVirtualizedItemHandler(CatalogListBox, CatalogListBox_OnCleanUpVirtualizedItem);
        DataContext = viewModel;
        Loaded += async (_, _) =>
        {
            await App.RunSafelyAsync(async () =>
            {
                UpdateCategoryButtons(ApProCatalogCategory.ShadowOfChernobyl);
                await viewModel.LoadInitialAsync(ApProCatalogCategory.ShadowOfChernobyl);
            });
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        (DataContext as IDisposable)?.Dispose();
        DataContext = null;
        base.OnClosed(e);
    }

    private ModCatalogViewModel? ViewModel => DataContext as ModCatalogViewModel;

    private void Window_OnSourceInitialized(object? sender, EventArgs e) => WindowSystemIntegrationService.Initialize(this);

    private async void ShadowOfChernobylButton_OnClick(object sender, RoutedEventArgs e) =>
        await App.RunSafelyAsync(() => LoadCategoryAsync(ApProCatalogCategory.ShadowOfChernobyl));

    private async void ClearSkyButton_OnClick(object sender, RoutedEventArgs e) =>
        await App.RunSafelyAsync(() => LoadCategoryAsync(ApProCatalogCategory.ClearSky));

    private async void CallOfPripyatButton_OnClick(object sender, RoutedEventArgs e) =>
        await App.RunSafelyAsync(() => LoadCategoryAsync(ApProCatalogCategory.CallOfPripyat));

    private async void RefreshButton_OnClick(object sender, RoutedEventArgs e)
    {
        await App.RunSafelyAsync(async () =>
        {
            if (ViewModel is not null)
            {
                var loadTask = ViewModel.LoadInitialAsync(ViewModel.SelectedCategory, forceRefresh: true);
                ScrollCatalogToTop();
                await loadTask;
            }
        });
    }

    private void ApProLink_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => ModCatalogViewModel.OpenWebsite();

    private void ListingButton_OnClick(object sender, RoutedEventArgs e) => ModCatalogViewModel.OpenListing((sender as FrameworkElement)?.DataContext as ModCatalogItemViewModel);

    private void CardButton_OnLoaded(object sender, RoutedEventArgs e) =>
        ((sender as FrameworkElement)?.DataContext as ModCatalogItemViewModel)?.SetVisible(true);

    private void CardButton_OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        (e.OldValue as ModCatalogItemViewModel)?.SetVisible(false);
        if ((sender as FrameworkElement)?.IsLoaded == true)
        {
            (e.NewValue as ModCatalogItemViewModel)?.SetVisible(true);
        }
    }

    private void CatalogListBox_OnCleanUpVirtualizedItem(object sender, CleanUpVirtualizedItemEventArgs e) =>
        (e.Value as ModCatalogItemViewModel)?.SetVisible(false);

    private void SearchTextBox_OnTextChanged(object sender, TextChangedEventArgs e) => ScrollCatalogToTop();

    private void SearchBoxChrome_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!SearchTextBox.IsKeyboardFocusWithin)
        {
            SearchTextBox.Focus();
        }
    }

    private async Task LoadCategoryAsync(ApProCatalogCategory category)
    {
        if (ViewModel is not null && ViewModel.SelectedCategory != category)
        {
            UpdateCategoryButtons(category);
            var loadTask = ViewModel.LoadInitialAsync(category);
            ScrollCatalogToTop();
            await loadTask;
        }
    }

    private void ScrollCatalogToTop() => FindVisualChild<ScrollViewer>(CatalogListBox)?.ScrollToTop();

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            if (FindVisualChild<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private async void CatalogScrollViewer_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        await App.RunSafelyAsync(async () =>
        {
            if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 420)
            {
                await (ViewModel?.LoadNextPageAsync() ?? Task.CompletedTask);
            }
        });
    }

    private void UpdateCategoryButtons(ApProCatalogCategory category)
    {
        SetCategoryButtonState(ShadowOfChernobylButton, category == ApProCatalogCategory.ShadowOfChernobyl);
        SetCategoryButtonState(ClearSkyButton, category == ApProCatalogCategory.ClearSky);
        SetCategoryButtonState(CallOfPripyatButton, category == ApProCatalogCategory.CallOfPripyat);
    }

    private void SetCategoryButtonState(Button button, bool isSelected)
    {
        button.Background = isSelected
            ? (Brush)FindResource("AccentBrush")
            : Brushes.Transparent;
        button.Foreground = isSelected
            ? new SolidColorBrush(Color.FromRgb(0x15, 0x11, 0x0A))
            : (Brush)FindResource("MutedTextBrush");
        button.BorderBrush = isSelected
            ? (Brush)FindResource("AccentHoverBrush")
            : Brushes.Transparent;
        button.FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal;
    }
}

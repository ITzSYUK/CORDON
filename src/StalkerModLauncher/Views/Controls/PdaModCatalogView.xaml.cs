using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using StalkerModLauncher.Services;
using StalkerModLauncher.ViewModels;

namespace StalkerModLauncher.Views.Controls;

public partial class PdaModCatalogView : UserControl
{
    private bool _loaded;

    public PdaModCatalogView()
    {
        InitializeComponent();
        VirtualizingStackPanel.AddCleanUpVirtualizedItemHandler(CatalogListBox, CatalogListBox_OnCleanUpVirtualizedItem);
    }

    private ModCatalogViewModel? ViewModel => DataContext as ModCatalogViewModel;

    private async void PdaModCatalogView_OnLoaded(object sender, RoutedEventArgs e)
    {
        await App.RunSafelyAsync(async () =>
        {
            if (_loaded || ViewModel is null) return;
            _loaded = true;
            UpdateCategoryButtons(ApProCatalogCategory.ShadowOfChernobyl);
            await ViewModel.LoadInitialAsync(ApProCatalogCategory.ShadowOfChernobyl);
        });
    }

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
            if (ViewModel is null) return;
            ScrollCatalogToTop();
            await ViewModel.LoadInitialAsync(ViewModel.SelectedCategory, true);
        });
    }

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

    private void ApProLink_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => ModCatalogViewModel.OpenWebsite();

    private void SearchTextBox_OnTextChanged(object sender, TextChangedEventArgs e) => ScrollCatalogToTop();

    private void SearchBoxChrome_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!SearchTextBox.IsKeyboardFocusWithin)
        {
            SearchTextBox.Focus();
            e.Handled = true;
        }
    }

    private async void CatalogScrollViewer_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        await App.RunSafelyAsync(async () =>
        {
            if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 360)
            {
                await (ViewModel?.LoadNextPageAsync() ?? Task.CompletedTask);
            }
        });
    }

    private async Task LoadCategoryAsync(ApProCatalogCategory category)
    {
        if (ViewModel is null || ViewModel.SelectedCategory == category) return;
        UpdateCategoryButtons(category);
        ScrollCatalogToTop();
        await ViewModel.LoadInitialAsync(category);
    }

    private void ScrollCatalogToTop() => FindVisualChild<ScrollViewer>(CatalogListBox)?.ScrollToTop();

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindVisualChild<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void UpdateCategoryButtons(ApProCatalogCategory category)
    {
        SetButtonState(ShadowOfChernobylButton, category == ApProCatalogCategory.ShadowOfChernobyl);
        SetButtonState(ClearSkyButton, category == ApProCatalogCategory.ClearSky);
        SetButtonState(CallOfPripyatButton, category == ApProCatalogCategory.CallOfPripyat);
    }

    private static void SetButtonState(Button button, bool active)
    {
        button.SetResourceReference(Control.BackgroundProperty, active ? "AccentBrush" : "PdaControlBackgroundBrush");
        button.SetResourceReference(Control.ForegroundProperty, active ? "PdaCatalogActiveTextBrush" : "PdaCatalogButtonTextBrush");
        button.SetResourceReference(Control.BorderBrushProperty, active ? "PdaCatalogActiveBorderBrush" : "PdaCatalogButtonBorderBrush");
    }
}

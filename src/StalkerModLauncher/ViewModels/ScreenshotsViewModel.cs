using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using StalkerModLauncher.Infrastructure;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;
using StalkerModLauncher.Services;

namespace StalkerModLauncher.ViewModels;

public sealed class ScreenshotsViewModel : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _loadCancellation = new();
    private readonly IScreenshotClipboardService _clipboardService;
    private CancellationTokenSource? _statusCancellation;
    private BitmapImage? _selectedScreenshot;
    private bool _isFullScreen;
    private bool _isLoading = true;
    private bool _isDisposed;
    private int _selectedIndex = -1;
    private int _openGeneration;
    private string _statusText = string.Empty;

    public ScreenshotsViewModel(
        ModProfile profile,
        IScreenshotClipboardService clipboardService)
    {
        _clipboardService = clipboardService;
        OpenScreenshotCommand = new RelayCommand(param =>
        {
            if (param is ScreenshotItem item)
            {
                var index = Screenshots.IndexOf(item);
                if (index >= 0)
                {
                    _ = TryOpenScreenshotAsync(index);
                }
            }
        });

        CloseFullScreenCommand = new RelayCommand(CloseFullScreen);
        GoPreviousCommand = new AsyncRelayCommand(() => StepScreenshotAsync(-1), () => CanGoPrevious);
        GoNextCommand = new AsyncRelayCommand(() => StepScreenshotAsync(1), () => CanGoNext);
        CopyScreenshotCommand = new RelayCommand(parameter =>
        {
            if (parameter is ScreenshotItem item)
            {
                CopyScreenshot(item);
            }
        });
        CopySelectedScreenshotCommand = new RelayCommand(CopySelectedScreenshot, () => CanCopySelectedScreenshot);
        Screenshots.CollectionChanged += Screenshots_OnCollectionChanged;

        _ = LoadScreenshotsAsync(profile);
    }

    public ObservableCollection<ScreenshotItem> Screenshots { get; } = new();

    public BitmapImage? SelectedScreenshot
    {
        get => _selectedScreenshot;
        set => SetProperty(ref _selectedScreenshot, value);
    }

    public bool IsFullScreen
    {
        get => _isFullScreen;
        set
        {
            if (SetProperty(ref _isFullScreen, value))
            {
                OnPropertyChanged(nameof(ShowThumbnailGrid));
                OnPropertyChanged(nameof(ShowFullScreenView));
                OnPropertyChanged(nameof(HasNoScreenshots));
                RefreshNavigationState();
            }
        }
    }

    public bool ShowThumbnailGrid => !_isFullScreen && Screenshots.Count > 0;
    public bool ShowFullScreenView => _isFullScreen;
    public bool HasNoScreenshots => !IsLoading && Screenshots.Count == 0 && !_isFullScreen;
    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(HasNoScreenshots));
            }
        }
    }
    public bool CanGoPrevious => _isFullScreen && _selectedIndex > 0;
    public bool CanGoNext => _isFullScreen && _selectedIndex < Screenshots.Count - 1;
    public bool CanCopySelectedScreenshot => _isFullScreen && _selectedIndex >= 0 && _selectedIndex < Screenshots.Count;
    public string CounterText => _isFullScreen && _selectedIndex >= 0 && _selectedIndex < Screenshots.Count
        ? $"{_selectedIndex + 1} / {Screenshots.Count}"
        : string.Empty;
    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public ICommand OpenScreenshotCommand { get; }
    public ICommand CloseFullScreenCommand { get; }
    public ICommand GoPreviousCommand { get; }
    public ICommand GoNextCommand { get; }
    public ICommand CopyScreenshotCommand { get; }
    public ICommand CopySelectedScreenshotCommand { get; }

    public void OpenScreenshot(int index) => TryOpenScreenshot(index);

    private async Task<bool> TryOpenScreenshotAsync(int index)
    {
        if (index < 0 || index >= Screenshots.Count || _isDisposed)
        {
            return false;
        }

        var generation = Interlocked.Increment(ref _openGeneration);
        var item = Screenshots[index];
        BitmapImage image;
        try
        {
            image = await Task.Run(item.LoadForDisplay, _loadCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException or System.Runtime.InteropServices.COMException)
        {
            if (!_isDisposed && generation == _openGeneration)
            {
                ShowTemporaryStatus(LocalizedText.Format(Strings.Screenshots_OpenFailedFormat, ex.Message));
            }

            return false;
        }

        if (_isDisposed || generation != _openGeneration || index >= Screenshots.Count || !ReferenceEquals(Screenshots[index], item))
        {
            return false;
        }

        _selectedIndex = index;
        SelectedScreenshot = image;
        if (!_isFullScreen)
        {
            IsFullScreen = true;
        }
        else
        {
            RefreshNavigationState();
        }

        return true;
    }

    private async Task StepScreenshotAsync(int direction)
    {
        for (var index = _selectedIndex + direction; index >= 0 && index < Screenshots.Count; index += direction)
        {
            if (await TryOpenScreenshotAsync(index))
            {
                break;
            }
        }
    }

    private bool TryOpenScreenshot(int index)
    {
        if (index < 0 || index >= Screenshots.Count)
        {
            return false;
        }

        BitmapImage image;
        try
        {
            image = Screenshots[index].LoadForDisplay();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException or System.Runtime.InteropServices.COMException)
        {
            ShowTemporaryStatus(LocalizedText.Format(Strings.Screenshots_OpenFailedFormat, ex.Message));
            return false;
        }

        _selectedIndex = index;
        SelectedScreenshot = image;
        if (!_isFullScreen)
        {
            IsFullScreen = true;
        }
        else
        {
            RefreshNavigationState();
        }
        return true;
    }

    public void CloseFullScreen()
    {
        IsFullScreen = false;
        SelectedScreenshot = null;
        _selectedIndex = -1;
    }

    public void GoPrevious()
    {
        for (var index = _selectedIndex - 1; index >= 0; index--)
        {
            if (TryOpenScreenshot(index)) break;
        }
    }

    public void GoNext()
    {
        for (var index = _selectedIndex + 1; index < Screenshots.Count; index++)
        {
            if (TryOpenScreenshot(index)) break;
        }
    }

    public void CopySelectedScreenshot()
    {
        if (_selectedIndex >= 0 && _selectedIndex < Screenshots.Count)
        {
            CopyScreenshot(Screenshots[_selectedIndex]);
        }
    }

    public void HandleKeyDown(System.Windows.Input.Key key)
    {
        if (!_isFullScreen)
        {
            return;
        }

        switch (key)
        {
            case Key.Left:
                GoPrevious();
                break;
            case Key.Right:
                GoNext();
                break;
            case Key.Escape:
                CloseFullScreen();
                break;
        }
    }

    private void RefreshNavigationState()
    {
        OnPropertyChanged(nameof(CanGoPrevious));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(CanCopySelectedScreenshot));
        OnPropertyChanged(nameof(CounterText));
        ((AsyncRelayCommand)GoPreviousCommand).RaiseCanExecuteChanged();
        ((AsyncRelayCommand)GoNextCommand).RaiseCanExecuteChanged();
        ((RelayCommand)CopySelectedScreenshotCommand).RaiseCanExecuteChanged();
    }

    private void Screenshots_OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isFullScreen)
        {
            RefreshNavigationState();
        }
    }

    public void CopyScreenshot(ScreenshotItem item)
    {
        try
        {
            _clipboardService.Copy(item.FilePath);
            ShowTemporaryStatus(LocalizedText.Format(Strings.Screenshots_CopiedFormat, Path.GetFileName(item.FilePath)));
        }
        catch (Exception ex)
        {
            ShowTemporaryStatus(LocalizedText.Format(Strings.Screenshots_CopyFailedFormat, ex.Message));
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _loadCancellation.Cancel();
        _loadCancellation.Dispose();
        _statusCancellation?.Cancel();
        _statusCancellation?.Dispose();
        _statusCancellation = null;
        Screenshots.CollectionChanged -= Screenshots_OnCollectionChanged;
        SelectedScreenshot = null;
        Screenshots.Clear();
    }

    private async void ShowTemporaryStatus(string message)
    {
        if (_isDisposed)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _statusCancellation, cancellation);
        previous?.Cancel();
        previous?.Dispose();
        var cancellationToken = cancellation.Token;

        StatusText = message;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            if (!_isDisposed && !cancellationToken.IsCancellationRequested)
            {
                StatusText = string.Empty;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            App.ReportUnhandledException(ex);
        }
    }

    private async Task LoadScreenshotsAsync(ModProfile profile)
    {
        var cancellationToken = _loadCancellation.Token;
        try
        {
            var files = await ScreenshotScannerService.ScanAsync(profile, cancellationToken);
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_isDisposed)
                {
                    return;
                }

                Screenshots.Add(new ScreenshotItem(file));
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!_isDisposed)
            {
                IsLoading = false;
                OnPropertyChanged(nameof(ShowThumbnailGrid));
            }
        }
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using StalkerModLauncher.Infrastructure;
using StalkerModLauncher.Resources;
using StalkerModLauncher.Services;

namespace StalkerModLauncher;

public sealed partial class App : Application, IDisposable
{
    private AppServices? _services;
    private SingleInstanceGuard? _singleInstance;
    private readonly UiSoundService _uiSoundService = new();
    private TrayIconService? _trayIconService;
    private ViewModels.MainViewModel? _mainViewModel;
    private Views.MainWindow? _launcherWindow;
    private bool _startMinimized;
    private bool _isExiting;
    private bool _disposed;
    private AppServices Services => _services ?? throw new InvalidOperationException(Strings.App_ServicesNotInitialized);
    private SingleInstanceGuard SingleInstance => _singleInstance ?? throw new InvalidOperationException(Strings.App_InstanceNotInitialized);

    public App()
    {
        UiLanguage.ApplyAtStartup(AppPaths.Current);
        DispatcherUnhandledException += App_OnDispatcherUnhandledException;
        AsyncRelayCommand.GlobalErrorHandler = ReportUnhandledException;
    }

    internal static async Task RunSafelyAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportUnhandledException(ex);
        }
    }

    internal static void ReportUnhandledException(Exception ex)
    {
        if (Current is not App app || app._disposed)
        {
            return;
        }

        try
        {
            app._services?.ApplicationLogService.Write(
                LocalizedText.Format(Strings.App_UnhandledExceptionFormat, ex),
                messageLevel: Models.LauncherLogLevel.ErrorsOnly);
            app._mainViewModel?.AppendLog(
                LocalizedText.Format(Strings.App_UnhandledExceptionFormat, ex.Message),
                Models.LauncherLogLevel.ErrorsOnly);
        }
        catch
        {
            // Never allow exception reporting to trigger a recursive crash.
        }
    }

    private void App_OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ReportUnhandledException(e.Exception);
        if (e.Exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException) &&
            !_isExiting)
        {
            e.Handled = true;
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.FirstOrDefault() == ProcessLauncher.ElevatedLaunchArgument)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunElevatedGameAsync(e.Args);
            return;
        }
        if (e.Args.FirstOrDefault() == UsvfsRuntime.ElevatedLaunchArgument)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunElevatedUsvfsAsync(e.Args);
            return;
        }
        if (LauncherSelfUpdateService.TryParseRequest(e.Args, out var updateRequest))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = ApplyLauncherUpdateAsync(updateRequest!);
            return;
        }

        LauncherSelfUpdateService.ScheduleUpdaterCleanup(e.Args);
        _services = new AppServices();
        _singleInstance = new SingleInstanceGuard("StalkerModLauncher");
        EventManager.RegisterClassHandler(typeof(ButtonBase), ButtonBase.ClickEvent, new RoutedEventHandler(ButtonBase_OnClick));
        EventManager.RegisterClassHandler(typeof(ListBox), Selector.SelectionChangedEvent, new SelectionChangedEventHandler(ListBox_OnSelectionChanged));

        if (!SingleInstance.IsPrimaryInstance)
        {
            MessageBox.Show(
                Strings.App_AlreadyRunning,
                "CORDON",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _startMinimized = e.Args.Any(argument =>
            argument.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        try
        {
            Services.Paths.EnsureStorageWritable();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(
                LocalizedText.Format(Strings.App_PortableStorageErrorFormat, Environment.NewLine, Services.Paths.ConfigDirectory, ex.Message),
                Strings.App_StorageErrorTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
            return;
        }
        _uiSoundService.Initialize();

        if (_startMinimized)
        {
            _ = ShowLauncherSafelyAsync();
            return;
        }

        BitmapImage? bitmap = null;
        try
        {
            var asm = typeof(App).Assembly;
            var name = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("ModLauncherLoadingLogo.png", StringComparison.OrdinalIgnoreCase));
            if (name is not null)
            {
                using var stream = asm.GetManifestResourceStream(name);
                if (stream is not null)
                {
                    bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.StreamSource = stream;
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.EndInit();
                    bitmap.Freeze();
                }
            }
        }
        catch (Exception ex)
        {
            Services.ApplicationLogService.Write(
                LocalizedText.Format(Strings.App_SplashLogFailedFormat, ex),
                messageLevel: Models.LauncherLogLevel.ErrorsOnly);
        }

        if (bitmap is null)
        {
            _ = ShowLauncherSafelyAsync();
            return;
        }

        var width = Math.Min(bitmap.PixelWidth, 600);
        var height = Math.Min(bitmap.PixelHeight, 400);

        var splash = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = null,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Width = width,
            Height = height,
            Opacity = 0,
            Topmost = true,
            Content = new Image
            {
                Source = bitmap,
                Stretch = Stretch.Uniform
            },
            ShowInTaskbar = false
        };

        splash.Show();

        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(400));
        fadeIn.Completed += (_, _) =>
        {
            var timer = new DoubleAnimation(1, 1, TimeSpan.FromMilliseconds(1500));
            timer.Completed += async (_, _) =>
            {
                try
                {
                    await ShowLauncherSafelyAsync(() => splash.Close());
                }
                catch (Exception ex)
                {
                    ReportUnhandledException(ex);
                }
                finally
                {
                    if (splash.IsVisible)
                    {
                        splash.Close();
                    }
                }
            };
            splash.BeginAnimation(UIElement.OpacityProperty, timer);
        };
        splash.BeginAnimation(UIElement.OpacityProperty, fadeIn);
    }

    private async Task RunElevatedGameAsync(string[] arguments)
    {
        try
        {
            Shutdown(await ProcessLauncher.RunElevatedGameAsync(arguments));
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, Strings.Launch_Failed, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    private async Task RunElevatedUsvfsAsync(string[] arguments)
    {
        try
        {
            Shutdown(await UsvfsRuntime.RunElevatedAsync(arguments));
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, Strings.Launch_Failed, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Dispose();
        base.OnExit(e);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DispatcherUnhandledException -= App_OnDispatcherUnhandledException;
        AsyncRelayCommand.GlobalErrorHandler = null;
        if (_mainViewModel is not null)
        {
            _mainViewModel.LauncherUpdateInstallationRequested -= MainViewModel_OnLauncherUpdateInstallationRequested;
            _mainViewModel.Dispose();
        }

        _trayIconService?.Dispose();
        _uiSoundService.Dispose();
        _singleInstance?.Dispose();
        _services?.Dispose();
        GC.SuppressFinalize(this);
    }

    private void ButtonBase_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ButtonBase button || button is RepeatButton)
        {
            return;
        }

        if (UiSound.GetKind(button) == UiSoundKind.ProfileActionsToggle && button is ToggleButton toggle)
        {
            _uiSoundService.Play(toggle.IsChecked == true
                ? UiSoundEffect.ProfileActionsOpened
                : UiSoundEffect.ProfileActionsClosed);
            return;
        }

        _uiSoundService.Play(UiSoundEffect.ButtonPress);
    }

    private void ListBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox { Name: "ProfilesList", IsLoaded: true } profileList ||
            e.AddedItems.Count == 0 ||
            (!profileList.IsMouseOver && !profileList.IsKeyboardFocusWithin))
        {
            return;
        }

        _uiSoundService.Play(UiSoundEffect.ButtonPress);
    }

    private void MainViewModel_OnLauncherUpdateInstallationRequested(object? sender, EventArgs e) =>
        _ = ExitLauncherAsync();

    private Views.MainWindow CreateMainWindow()
    {
        _mainViewModel = Services.CreateMainViewModel();
        _mainViewModel.LauncherUpdateInstallationRequested += MainViewModel_OnLauncherUpdateInstallationRequested;
        _launcherWindow = new Views.MainWindow(
            _mainViewModel,
            Services.WindowNavigationService);
        return _launcherWindow;
    }

    private async Task ShowLauncherAsync(Action? launcherShown = null)
    {
        var shutdownMode = ShutdownMode;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var needsMigration = Services.Paths.MigrationDecision is null;
        var startMinimized = _startMinimized && !needsMigration;
        var main = CreateMainWindow();
        MainWindow = main;
        await main.ShowInitialInterfaceAsync(startMinimized);
        ShutdownMode = shutdownMode;
        _trayIconService = new TrayIconService(
            _mainViewModel!,
            main.ShowFromTray,
            () => _ = ExitLauncherAsync(),
            Services.ApplicationLogService);

        var remainsHidden = startMinimized && _mainViewModel!.ShowTrayIcon;
        if (startMinimized && !remainsHidden)
        {
            main.ShowFromTray();
        }

        launcherShown?.Invoke();
        if (needsMigration && !await main.ShowStartupStorageMigrationAsync())
            Services.Paths.SetMigrationDecision(false);
        if (!_mainViewModel!.IsPdaInterfaceEnabled && !remainsHidden)
        {
            await ShowAboutIfNeededAsync(main);
        }

        if (_mainViewModel!.AutoCheckForUpdates)
        {
            _ = CheckForUpdatesAtStartupAsync();
        }
    }

    private async Task ShowLauncherSafelyAsync(Action? launcherShown = null)
    {
        try
        {
            await ShowLauncherAsync(launcherShown);
        }
        catch (Exception ex)
        {
            Services.ApplicationLogService.Write(
                LocalizedText.Format(Strings.App_UiStartupLogFailedFormat, ex),
                messageLevel: Models.LauncherLogLevel.ErrorsOnly);
            MessageBox.Show(
                LocalizedText.Format(Strings.App_OpenWindowErrorFormat, Environment.NewLine, ex.Message),
                Strings.App_LauncherErrorTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    private async Task ShowAboutIfNeededAsync(Window? owner = null)
    {
        await Services.WindowNavigationService.ShowAboutAsync(owner, onlyIfNeeded: true);
    }

    private async Task CheckForUpdatesAtStartupAsync()
    {
        try
        {
            var result = await Services.LauncherUpdateService.CheckAsync();
            if (result.IsUpdateAvailable)
            {
                if (_mainViewModel?.ShowUpdateNotifications == true)
                {
                    _trayIconService?.ShowUpdateAvailable(result);
                }
                _mainViewModel?.AppendLog(
                    LocalizedText.Format(Strings.Log_UpdateAvailableFormat, result.LatestVersion),
                    Models.LauncherLogLevel.Standard);
            }
        }
        catch (Exception ex)
        {
            _mainViewModel?.AppendLog(
                LocalizedText.Format(Strings.Log_AutomaticUpdateFailedFormat, ex.Message),
                Models.LauncherLogLevel.ErrorsOnly);
        }
    }

    private async Task ExitLauncherAsync()
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        try
        {
            if (_mainViewModel is not null)
            {
                await _mainViewModel.CleanupAsync();
            }
        }
        catch (Exception ex)
        {
            ReportUnhandledException(ex);
        }
        finally
        {
            _trayIconService?.Dispose();
            _trayIconService = null;
            _launcherWindow?.CloseAfterCleanup();
            Shutdown();
        }
    }

    private async Task ApplyLauncherUpdateAsync(LauncherUpdateRequest request)
    {
        try
        {
            await LauncherSelfUpdateService.ApplyAsync(request);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                LocalizedText.Format(Strings.App_UpdateErrorFormat, Environment.NewLine, ex.Message),
                Strings.App_UpdateErrorTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            Shutdown();
        }
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public sealed class UsvfsRuntime : IUsvfsRuntime
{
    internal const string ElevatedLaunchArgument = "--run-elevated-usvfs";

    private readonly IUsvfsNativeApi _nativeApi;
    private readonly bool _allowElevationFallback;
    private readonly Func<UsvfsMappingPlan, UsvfsProcessLaunchRequest, UsvfsRuntimeOptions, CancellationToken, ElevatedUsvfsProcessHandle>? _elevatedRunner;

    public UsvfsRuntime(IUsvfsNativeApi nativeApi)
        : this(nativeApi, allowElevationFallback: true, elevatedRunner: null)
    {
    }

    internal UsvfsRuntime(
        IUsvfsNativeApi nativeApi,
        bool allowElevationFallback = true,
        Func<UsvfsMappingPlan, UsvfsProcessLaunchRequest, UsvfsRuntimeOptions, CancellationToken, ElevatedUsvfsProcessHandle>? elevatedRunner = null)
    {
        _nativeApi = nativeApi ?? throw new ArgumentNullException(nameof(nativeApi));
        _allowElevationFallback = allowElevationFallback;
        _elevatedRunner = elevatedRunner;
    }

    public IUsvfsRuntimeSession CreateSession(
        UsvfsMappingPlan mappingPlan,
        UsvfsRuntimeOptions options,
        IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(mappingPlan);
        ArgumentNullException.ThrowIfNull(options);

        var parameters = IntPtr.Zero;
        UsvfsLogCollector? logCollector = null;
        var reservation = UsvfsSessionReservation.Acquire();
        try
        {
            parameters = _nativeApi.CreateParameters();
            ConfigureParameters(parameters, options);
            var collectDiagnostics = !string.IsNullOrWhiteSpace(options.DiagnosticLogPath);
            _nativeApi.InitLogging(collectDiagnostics ? false : options.LogToConsole);
            if (collectDiagnostics)
            {
                logCollector = new UsvfsLogCollector(_nativeApi, options.DiagnosticLogPath!);
            }

            if (!_nativeApi.CreateVfs(parameters))
            {
                throw new InvalidOperationException(Strings.Error_UsvfsCreateFailed);
            }

            _nativeApi.ClearVirtualMappings();
            ApplyMappings(mappingPlan, progress);
            return new UsvfsRuntimeSession(
                _nativeApi,
                parameters,
                reservation,
                logCollector,
                mappingPlan,
                options,
                _allowElevationFallback,
                _elevatedRunner);
        }
        catch
        {
            try
            {
                logCollector?.StopPolling();
                _nativeApi.DisconnectVfs();
                logCollector?.Dispose();
            }
            finally
            {
                _nativeApi.FreeParameters(parameters);
                reservation.Dispose();
            }

            throw;
        }
    }

    public async Task<UsvfsProcessLaunchResult> RunAsync(
        UsvfsMappingPlan mappingPlan,
        UsvfsProcessLaunchRequest launchRequest,
        UsvfsRuntimeOptions options,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mappingPlan);
        ArgumentNullException.ThrowIfNull(launchRequest);
        ArgumentNullException.ThrowIfNull(options);

        ValidateLaunchRequest(launchRequest);
        await using var session = CreateSession(mappingPlan, options, progress);
        using var startedProcess = session.StartProcess(launchRequest, progress, cancellationToken);
        var processId = startedProcess.Id;
        var exitCode = await session.GetExitCodeAsync(cancellationToken);
        return new UsvfsProcessLaunchResult(exitCode, processId);
    }

    internal static async Task<int> RunElevatedAsync(string[] arguments)
    {
        if (arguments is not [ElevatedLaunchArgument, var configPath] ||
            string.IsNullOrWhiteSpace(configPath) ||
            !FileSystemSafety.IsDirectoryInside(configPath, AppPaths.Current.TempDirectory) ||
            !File.Exists(configPath))
        {
            throw new InvalidOperationException(Strings.Error_WindowsDidNotStartGame);
        }

        var config = JsonSerializer.Deserialize<ElevatedUsvfsSessionConfig>(File.ReadAllText(configPath))
            ?? throw new InvalidDataException(Strings.Error_WindowsDidNotStartGame);
        var plan = new UsvfsMappingPlan(
            config.VirtualRoot,
            config.WriteOverlayRoot,
            config.Mappings.Select(m => new UsvfsMappingOperation(
                m.Kind, m.SourcePath, m.DestinationPath, m.SourceName, m.Order,
                m.MonitorChanges, m.CreateTarget, m.Recursive)).ToArray());
        var request = new UsvfsProcessLaunchRequest(
            config.ExecutablePath,
            config.Arguments,
            config.WorkingDirectory);
        var options = new UsvfsRuntimeOptions(
            config.InstanceName,
            config.DebugMode,
            config.LogToConsole,
            config.DiagnosticLogPath);
        var pidListPath = configPath + ".pids";

        await using var session = new UsvfsRuntime(new OfficialUsvfsNativeApi(), allowElevationFallback: false)
            .CreateSession(plan, options);
        using var process = session.StartProcess(request);
        var exitTask = session.GetExitCodeAsync();
        while (!exitTask.IsCompleted)
        {
            WriteElevatedProcessIds(pidListPath, session.GetActiveProcessIds());
            await Task.WhenAny(exitTask, Task.Delay(500));
        }

        WriteElevatedProcessIds(pidListPath, session.GetActiveProcessIds());
        return await exitTask;
    }

    private static void WriteElevatedProcessIds(string pidListPath, IReadOnlyList<int> processIds)
    {
        var tempPath = pidListPath + ".tmp";
        try
        {
            File.WriteAllLines(tempPath, processIds.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            FileSystemSafety.PrepareOverwriteTarget(pidListPath);
            File.Move(tempPath, pidListPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            FileSystemSafety.DeleteFileSafely(tempPath);
        }
    }

    private void ConfigureParameters(IntPtr parameters, UsvfsRuntimeOptions options)
    {
        _nativeApi.SetInstanceName(parameters, options.InstanceName);
        _nativeApi.SetDebugMode(parameters, options.DebugMode);
        _nativeApi.SetLogLevel(parameters, options.DebugMode ? UsvfsLogLevel.Debug : UsvfsLogLevel.Info);
        _nativeApi.SetCrashDumpType(parameters, UsvfsCrashDumpType.None);
        _nativeApi.SetCrashDumpPath(parameters, string.Empty);
    }

    internal static string BuildCommandLine(string executablePath, string? arguments)
    {
        var commandLine = Quote(executablePath);
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            commandLine += " " + arguments.Trim();
        }

        return commandLine;
    }

    private void ApplyMappings(UsvfsMappingPlan mappingPlan, IProgress<string>? progress)
    {
        foreach (var operation in mappingPlan.Operations.OrderBy(operation => operation.Order))
        {
            ApplyMapping(operation, progress);
        }
    }

    private void ApplyMapping(UsvfsMappingOperation operation, IProgress<string>? progress)
    {
        var flags = operation.Recursive ? UsvfsLinkOptions.Recursive : UsvfsLinkOptions.None;
        if (operation.MonitorChanges)
        {
            flags |= UsvfsLinkOptions.MonitorChanges;
        }

        if (operation.CreateTarget)
        {
            flags |= UsvfsLinkOptions.CreateTarget;
        }

        var ok = operation.Kind switch
        {
            UsvfsMappingKind.DirectoryStatic => _nativeApi.LinkDirectoryStatic(
                operation.SourcePath,
                operation.DestinationPath,
                flags),
            UsvfsMappingKind.File => _nativeApi.LinkFile(
                operation.SourcePath,
                operation.DestinationPath,
                flags),
            _ => throw new InvalidOperationException(LocalizedText.Format(Strings.Error_UsvfsMappingKindFormat, operation.Kind))
        };

        if (!ok)
        {
            throw new InvalidOperationException(LocalizedText.Format(
                Strings.Error_UsvfsMapFailedFormat,
                operation.SourcePath,
                operation.DestinationPath));
        }

        progress?.Report(LocalizedText.Format(Strings.Progress_UsvfsMappedFormat, operation.SourceName));
    }

    internal static void ValidateLaunchRequest(UsvfsProcessLaunchRequest launchRequest)
    {
        if (string.IsNullOrWhiteSpace(launchRequest.ExecutablePath))
        {
            throw new ArgumentException(Strings.Error_LaunchExecutablePathEmpty, nameof(launchRequest));
        }

        if (string.IsNullOrWhiteSpace(launchRequest.WorkingDirectory))
        {
            throw new ArgumentException(Strings.Error_LaunchWorkingDirectoryEmpty, nameof(launchRequest));
        }
    }

    private static string Quote(string value)
    {
        return "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}

public sealed class UsvfsRuntimeSession : IUsvfsRuntimeSession
{
    private readonly IUsvfsNativeApi _nativeApi;
    private readonly IntPtr _parameters;
    private readonly UsvfsSessionReservation _reservation;
    private readonly UsvfsLogCollector? _logCollector;
    private readonly UsvfsMappingPlan _mappingPlan;
    private readonly UsvfsRuntimeOptions _options;
    private readonly bool _allowElevationFallback;
    private readonly Func<UsvfsMappingPlan, UsvfsProcessLaunchRequest, UsvfsRuntimeOptions, CancellationToken, ElevatedUsvfsProcessHandle>? _elevatedRunner;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly object _sync = new();
    private CancellationTokenSource? _linkedStartCts;
    private Task<int>? _exitCodeTask;
    private bool _disconnectedLocally;
    private string? _elevatedConfigPath;
    private string? _elevatedProcessListPath;
    private bool _disposed;

    internal UsvfsRuntimeSession(
        IUsvfsNativeApi nativeApi,
        IntPtr parameters,
        UsvfsSessionReservation reservation,
        UsvfsLogCollector? logCollector,
        UsvfsMappingPlan? mappingPlan = null,
        UsvfsRuntimeOptions? options = null,
        bool allowElevationFallback = true,
        Func<UsvfsMappingPlan, UsvfsProcessLaunchRequest, UsvfsRuntimeOptions, CancellationToken, ElevatedUsvfsProcessHandle>? elevatedRunner = null)
    {
        _nativeApi = nativeApi;
        _parameters = parameters;
        _reservation = reservation;
        _logCollector = logCollector;
        _mappingPlan = mappingPlan ?? new UsvfsMappingPlan(string.Empty, string.Empty, []);
        _options = options ?? new UsvfsRuntimeOptions("stalker_launcher");
        _allowElevationFallback = allowElevationFallback;
        _elevatedRunner = elevatedRunner;
    }

    public Process StartProcess(
        UsvfsProcessLaunchRequest launchRequest,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        UsvfsRuntime.ValidateLaunchRequest(launchRequest);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_exitCodeTask is not null)
            {
                throw new InvalidOperationException(Strings.Error_UsvfsSessionAlreadyStarted);
            }

            var commandLine = UsvfsRuntime.BuildCommandLine(launchRequest.ExecutablePath, launchRequest.Arguments);
            progress?.Report(LocalizedText.Format(Strings.Progress_UsvfsStartingFormat, launchRequest.ExecutablePath));
            var waitCts = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token)
                : null;
            var waitToken = waitCts?.Token ?? _shutdownCts.Token;

            try
            {
                var handle = _nativeApi.CreateProcessHookedAsync(
                        launchRequest.ExecutablePath,
                        commandLine,
                        launchRequest.WorkingDirectory,
                        waitToken)
                    .GetAwaiter()
                    .GetResult();

                _linkedStartCts = waitCts;
                _exitCodeTask = handle.ExitCodeTask;
                return handle.Process;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == OfficialUsvfsNativeApi.ErrorElevationRequired && _allowElevationFallback)
            {
                DisconnectLocalVfs();
                try
                {
                    var elevated = (_elevatedRunner ?? LaunchElevatedProcess)(
                        _mappingPlan,
                        launchRequest,
                        _options,
                        waitToken);
                    _linkedStartCts = waitCts;
                    _elevatedConfigPath = elevated.ConfigPath;
                    _elevatedProcessListPath = elevated.ProcessListPath;
                    _exitCodeTask = elevated.ExitCodeTask;
                    return elevated.Process;
                }
                catch
                {
                    waitCts?.Dispose();
                    throw;
                }
            }
            catch
            {
                waitCts?.Dispose();
                throw;
            }
        }
    }

    public async Task<int> GetExitCodeAsync(CancellationToken cancellationToken = default)
    {
        Task<int>? task;
        lock (_sync)
        {
            task = _exitCodeTask;
        }

        if (task is null)
        {
            throw new InvalidOperationException(Strings.Error_UsvfsSessionNotStarted);
        }

        return await task.WaitAsync(cancellationToken);
    }

    public IReadOnlyList<int> GetActiveProcessIds()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return [];
            }

            if (!string.IsNullOrWhiteSpace(_elevatedProcessListPath))
            {
                return X86UsvfsHostRuntime.ReadProcessIds(_elevatedProcessListPath);
            }

            return _disconnectedLocally ? [] : _nativeApi.GetVfsProcessIds();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task<int>? exitCodeTask;
        bool alreadyDisconnected;
        string? configPath;
        string? pidListPath;
        CancellationTokenSource? linkedStartCts;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            exitCodeTask = _exitCodeTask;
            alreadyDisconnected = _disconnectedLocally;
            _disconnectedLocally = true;
            configPath = _elevatedConfigPath;
            pidListPath = _elevatedProcessListPath;
            linkedStartCts = _linkedStartCts;
            _linkedStartCts = null;
        }

        try
        {
            try
            {
                _shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            // Stop background polling and wait for any in-flight native wait/process-list
            // task BEFORE DisconnectVfs() to prevent UAF on the native USVFS context.
            _logCollector?.StopPolling();

            if (exitCodeTask is not null)
            {
                try
                {
                    await exitCodeTask.ConfigureAwait(false);
                }
                catch
                {
                    // Cancellation/wait failures during shutdown are expected on early dispose.
                }
            }

            if (!alreadyDisconnected)
            {
                try
                {
                    // Disconnect BEFORE the final log drain so shutdown logs flush into this
                    // session's log file instead of leaking into the next USVFS session.
                    _nativeApi.DisconnectVfs();
                }
                finally
                {
                    try
                    {
                        _logCollector?.Dispose();
                    }
                    finally
                    {
                        _nativeApi.FreeParameters(_parameters);
                    }
                }
            }
        }
        finally
        {
            linkedStartCts?.Dispose();
            _shutdownCts.Dispose();
            if (!string.IsNullOrWhiteSpace(configPath)) FileSystemSafety.DeleteFileSafely(configPath);
            if (!string.IsNullOrWhiteSpace(pidListPath)) FileSystemSafety.DeleteFileSafely(pidListPath);
            _reservation.Dispose();
        }
    }

    private void DisconnectLocalVfs()
    {
        if (_disconnectedLocally)
        {
            return;
        }

        _disconnectedLocally = true;
        _logCollector?.StopPolling();
        try
        {
            _nativeApi.DisconnectVfs();
        }
        finally
        {
            try
            {
                _logCollector?.Dispose();
            }
            finally
            {
                _nativeApi.FreeParameters(_parameters);
            }
        }
    }

    private static ElevatedUsvfsProcessHandle LaunchElevatedProcess(
        UsvfsMappingPlan mappingPlan,
        UsvfsProcessLaunchRequest launchRequest,
        UsvfsRuntimeOptions options,
        CancellationToken cancellationToken)
    {
        var configPath = Path.Combine(
            AppPaths.Current.TempDirectory,
            $"stalker-usvfs-x64-{Guid.NewGuid():N}.json");
        var pidListPath = configPath + ".pids";
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        var config = new ElevatedUsvfsSessionConfig(
            options.InstanceName,
            options.DebugMode,
            options.LogToConsole,
            options.DiagnosticLogPath,
            mappingPlan.VirtualRoot,
            mappingPlan.WriteOverlayRoot,
            mappingPlan.Operations.Select(op => new ElevatedUsvfsMappingConfig(
                op.Kind, op.SourcePath, op.DestinationPath, op.SourceName, op.Order,
                op.MonitorChanges, op.CreateTarget, op.Recursive)).ToArray(),
            launchRequest.ExecutablePath,
            launchRequest.Arguments ?? string.Empty,
            launchRequest.WorkingDirectory);
        File.WriteAllText(configPath, JsonSerializer.Serialize(config));

        try
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? throw new InvalidOperationException(Strings.Startup_ExecutablePathMissing),
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = true,
                Verb = "runas",
                ArgumentList = { UsvfsRuntime.ElevatedLaunchArgument, configPath }
            }) ?? throw new InvalidOperationException(Strings.Error_WindowsDidNotStartGame);

            var exitTask = WaitForElevatedProcessAsync(process, cancellationToken);
            return new ElevatedUsvfsProcessHandle(process, exitTask, pidListPath, configPath);
        }
        catch
        {
            FileSystemSafety.DeleteFileSafely(configPath);
            throw;
        }
    }

    private static async Task<int> WaitForElevatedProcessAsync(Process process, CancellationToken cancellationToken)
    {
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }
}

internal sealed record ElevatedUsvfsProcessHandle(
    Process Process,
    Task<int> ExitCodeTask,
    string? ProcessListPath,
    string? ConfigPath);

internal sealed record ElevatedUsvfsSessionConfig(
    string InstanceName,
    bool DebugMode,
    bool LogToConsole,
    string? DiagnosticLogPath,
    string VirtualRoot,
    string WriteOverlayRoot,
    ElevatedUsvfsMappingConfig[] Mappings,
    string ExecutablePath,
    string Arguments,
    string WorkingDirectory);

internal sealed record ElevatedUsvfsMappingConfig(
    UsvfsMappingKind Kind,
    string SourcePath,
    string DestinationPath,
    string SourceName,
    int Order,
    bool MonitorChanges,
    bool CreateTarget,
    bool Recursive);

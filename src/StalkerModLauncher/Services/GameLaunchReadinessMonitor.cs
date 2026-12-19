using System.Diagnostics;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public enum GameLaunchReadinessStatus
{
    Ready,
    Stalled,
    ExitedBeforeReady
}

public sealed record GameLaunchReadinessResult(
    GameLaunchReadinessStatus Status,
    string Details,
    IReadOnlyList<int> ProcessIds);

public sealed record GameProcessReadinessState(
    bool HasMainWindow,
    long WorkingSetBytes,
    bool IsInfrastructureProcess = false);

public sealed class GameLaunchReadinessMonitor
{
    private const long ReadyWorkingSetBytes = 32L * 1024 * 1024;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly EnumerationOptions SafeLogEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };
    private readonly TimeSpan _timeout;

    public GameLaunchReadinessMonitor(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? DefaultTimeout;
    }

    public Task<GameLaunchReadinessResult> MonitorAsync(
        ProfileLaunchHandle launch,
        ModProfile profile,
        CancellationToken cancellationToken = default) =>
        MonitorAsync(launch, profile, DateTime.UtcNow, cancellationToken);

    public async Task<GameLaunchReadinessResult> MonitorAsync(
        ProfileLaunchHandle launch,
        ModProfile profile,
        DateTime startedAtUtc,
        CancellationToken cancellationToken = default)
    {
        var logDirectories = ProfileDataPathResolver.GetLogDirectories(profile).ToArray();
        var deadline = DateTime.UtcNow + _timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var processIds = launch.GetActiveProcessIds();
            if (HasCompleted(launch))
            {
                return new GameLaunchReadinessResult(
                    GameLaunchReadinessStatus.ExitedBeforeReady,
                    Strings.LaunchReady_ExitedEarly,
                    processIds);
            }

            var processStates = ReadProcessStates(processIds);
            var freshLog = FindFreshGameLog(logDirectories, startedAtUtc);
            var signal = EvaluateReadySignal(processStates, freshLog);
            if (signal is not null)
            {
                return new GameLaunchReadinessResult(
                    GameLaunchReadinessStatus.Ready,
                    signal,
                    processIds);
            }

            await Task.Delay(PollInterval, cancellationToken);
        }

        return new GameLaunchReadinessResult(
            GameLaunchReadinessStatus.Stalled,
            Strings.LaunchReady_Timeout,
            launch.GetActiveProcessIds());
    }

    public static string? EvaluateReadySignal(
        IEnumerable<GameProcessReadinessState> processStates,
        string? freshLogPath)
    {
        var gameProcesses = processStates.Where(state => !state.IsInfrastructureProcess).ToArray();
        if (gameProcesses.Any(state => state.HasMainWindow))
        {
            return Strings.LaunchReady_Window;
        }

        if (gameProcesses.Any(state => state.WorkingSetBytes >= ReadyWorkingSetBytes))
        {
            return Strings.LaunchReady_Process;
        }

        return freshLogPath is null ? null : LocalizedText.Format(Strings.LaunchReady_LogFormat, freshLogPath);
    }

    private static bool HasCompleted(ProfileLaunchHandle launch)
    {
        if (launch.Completion is not null)
        {
            return launch.Completion.IsCompleted;
        }

        try
        {
            return launch.Process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return true;
        }
    }

    private static List<GameProcessReadinessState> ReadProcessStates(IEnumerable<int> processIds)
    {
        var result = new List<GameProcessReadinessState>();
        foreach (var processId in processIds)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                process.Refresh();
                result.Add(new GameProcessReadinessState(
                    process.MainWindowHandle != IntPtr.Zero,
                    process.WorkingSet64,
                    process.ProcessName.Equals(
                        "StalkerModLauncher.UsvfsX86Host",
                        StringComparison.OrdinalIgnoreCase)));
            }
            catch (ArgumentException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
        }

        return result;
    }

    private static string? FindFreshGameLog(IReadOnlyList<string> logDirectories, DateTime startedAtUtc)
    {
        try
        {
            string? latestFullPath = null;
            var latestWriteTime = DateTime.MinValue;
            foreach (var root in logDirectories)
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                try
                {
                    var directoryInfo = new DirectoryInfo(root);
                    foreach (var file in directoryInfo.EnumerateFiles("*", SafeLogEnumerationOptions))
                    {
                        var ext = file.Extension;
                        if ((!ext.Equals(".log", StringComparison.OrdinalIgnoreCase) &&
                             !ext.Equals(".txt", StringComparison.OrdinalIgnoreCase)) ||
                            file.Name.StartsWith("usvfs", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var writeTime = file.LastWriteTimeUtc;
                        if (writeTime >= startedAtUtc && (latestFullPath is null || writeTime > latestWriteTime))
                        {
                            latestWriteTime = writeTime;
                            latestFullPath = file.FullName;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            return latestFullPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

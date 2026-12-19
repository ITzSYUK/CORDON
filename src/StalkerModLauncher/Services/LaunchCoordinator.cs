using StalkerModLauncher.Models;

namespace StalkerModLauncher.Services;

public sealed class LaunchCoordinator : IDisposable
{
    private readonly IProfileLauncher _profileLauncher;
    private readonly IGameSessionTracker _sessionTracker;
    private readonly GameLaunchReadinessMonitor _readinessMonitor;
    private bool _disposed;

    public LaunchCoordinator(
        IProfileLauncher profileLauncher,
        IGameSessionTracker sessionTracker,
        GameLaunchReadinessMonitor? readinessMonitor = null)
    {
        _profileLauncher = profileLauncher;
        _sessionTracker = sessionTracker;
        _readinessMonitor = readinessMonitor ?? new GameLaunchReadinessMonitor();
    }

    public void ConfigureDiscord(string clientId, Action<string>? diagnostic = null)
    {
        _sessionTracker.ConfigureDiscord(clientId, diagnostic);
    }

    public async Task<LaunchedGameSession> StartAsync(
        string gamePath,
        ModProfile profile,
        IProgress<string> progress,
        string? savedGamePath = null,
        CancellationToken cancellationToken = default)
    {
        var startedAtUtc = DateTime.UtcNow;
        var launch = await _profileLauncher.LaunchAsync(gamePath, profile, progress, savedGamePath, cancellationToken);
        var processId = launch.ProcessId;
        var readiness = _readinessMonitor.MonitorAsync(launch, profile, startedAtUtc, cancellationToken);
        var completion = _sessionTracker is GameSessionTracker tracker
            ? tracker.TrackAsync(
                launch.Process,
                profile.Name,
                profile.IsDiscordStatusEnabled,
                launch.Completion,
                readiness)
            : _sessionTracker.TrackAsync(
                launch.Process,
                profile.Name,
                profile.IsDiscordStatusEnabled,
                launch.Completion);
        return new LaunchedGameSession(processId, readiness, completion, launch.TryTerminate);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _sessionTracker.Dispose();
    }
}

public sealed record LaunchedGameSession(
    int ProcessId,
    Task<GameLaunchReadinessResult> Readiness,
    Task<GameSessionResult> Completion,
    Func<bool> TryTerminate);

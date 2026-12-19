using System.Diagnostics;

namespace StalkerModLauncher.Services;

public interface IGameSessionTracker : IDisposable
{
    void ConfigureDiscord(string clientId, Action<string>? diagnostic = null);
    Task<GameSessionResult> TrackAsync(
        Process process,
        string profileName,
        bool publishDiscordStatus,
        Task<int>? sessionCompletion = null);
}

public sealed class GameSessionTracker : IGameSessionTracker
{
    private readonly object _sync = new();
    private readonly Dictionary<long, DiscordSession> _activeDiscordSessions = [];
    private readonly Func<string, Action<string>?, DiscordPresenceService> _discordFactory;
    private DiscordPresenceService _discordPresence;
    private long _discordSessionOrder;
    private bool _isUpdatingPresence;
    private bool _presenceUpdatePending;
    private bool _disposed;

    public GameSessionTracker()
        : this((clientId, diagnostic) => new DiscordPresenceService(clientId, diagnostic))
    {
    }

    internal GameSessionTracker(Func<string, Action<string>?, DiscordPresenceService> discordFactory)
    {
        _discordFactory = discordFactory;
        _discordPresence = _discordFactory(string.Empty, null);
    }

    public void ConfigureDiscord(string clientId, Action<string>? diagnostic = null)
    {
        DiscordPresenceService oldPresence;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            oldPresence = _discordPresence;
            _discordPresence = _discordFactory(clientId, diagnostic);
        }

        oldPresence.Dispose();
        SyncDiscordPresence();
    }

    public Task<GameSessionResult> TrackAsync(
        Process process,
        string profileName,
        bool publishDiscordStatus,
        Task<int>? sessionCompletion = null) =>
        TrackAsync(process, profileName, publishDiscordStatus, sessionCompletion, processUsageCompletion: null);

    internal async Task<GameSessionResult> TrackAsync(
        Process process,
        string profileName,
        bool publishDiscordStatus,
        Task<int>? sessionCompletion,
        Task? processUsageCompletion)
    {
        var startedAtUtc = DateTime.UtcNow;
        long? sessionKey = null;
        lock (_sync)
        {
            if (!_disposed)
            {
                var order = ++_discordSessionOrder;
                if (publishDiscordStatus)
                {
                    sessionKey = order;
                    _activeDiscordSessions[order] = new DiscordSession(profileName, order);
                }
            }
        }

        if (sessionKey.HasValue)
        {
            SyncDiscordPresence();
        }

        try
        {
            int exitCode;
            if (sessionCompletion is not null)
            {
                exitCode = await sessionCompletion;
            }
            else
            {
                await process.WaitForExitAsync();
                exitCode = process.ExitCode;
            }

            return CreateResult(startedAtUtc, DateTime.UtcNow, exitCode);
        }
        finally
        {
            if (sessionKey.HasValue)
            {
                lock (_sync)
                {
                    _activeDiscordSessions.Remove(sessionKey.Value);
                }

                SyncDiscordPresence();
            }

            if (processUsageCompletion is null || processUsageCompletion.IsCompleted)
            {
                process.Dispose();
            }
            else
            {
                _ = processUsageCompletion.ContinueWith(
                    static (_, state) => ((Process)state!).Dispose(),
                    process,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    public static GameSessionResult CreateResult(DateTime startedAtUtc, DateTime endedAtUtc, int? exitCode = null)
    {
        var duration = endedAtUtc - startedAtUtc;
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        return new GameSessionResult(duration, duration >= TimeSpan.FromSeconds(5), exitCode, startedAtUtc, endedAtUtc);
    }

    public void Dispose()
    {
        DiscordPresenceService presence;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _activeDiscordSessions.Clear();
            presence = _discordPresence;
        }

        presence.Dispose();
    }

    private void SyncDiscordPresence()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (_isUpdatingPresence)
            {
                _presenceUpdatePending = true;
                return;
            }

            _isUpdatingPresence = true;
        }

        var completedNormally = false;
        try
        {
            while (true)
            {
                DiscordPresenceService presence;
                string? activeProfileName;
                lock (_sync)
                {
                    _presenceUpdatePending = false;
                    if (_disposed)
                    {
                        _isUpdatingPresence = false;
                        completedNormally = true;
                        return;
                    }

                    presence = _discordPresence;
                    activeProfileName = _activeDiscordSessions.Values
                        .OrderByDescending(session => session.Order)
                        .FirstOrDefault()?.ProfileName;
                }

                if (activeProfileName is null)
                {
                    presence.Clear();
                }
                else
                {
                    presence.Initialize();
                    presence.SetPlaying(activeProfileName);
                }

                lock (_sync)
                {
                    if (_disposed || !_presenceUpdatePending)
                    {
                        _isUpdatingPresence = false;
                        completedNormally = true;
                        return;
                    }
                }
            }
        }
        finally
        {
            if (!completedNormally)
            {
                lock (_sync)
                {
                    _isUpdatingPresence = false;
                }
            }
        }
    }

    private sealed record DiscordSession(string ProfileName, long Order);
}

public sealed record GameSessionResult(
    TimeSpan Duration,
    bool ShouldRecord,
    int? ExitCode = null,
    DateTime? StartedAtUtc = null,
    DateTime? EndedAtUtc = null);

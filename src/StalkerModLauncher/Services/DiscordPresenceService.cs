using DiscordRPC;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

internal interface IDiscordRpcClient : IDisposable
{
    bool IsInitialized { get; }
    bool Initialize();
    void SetPresence(RichPresence presence);
    void ClearPresence();
}

internal sealed class DiscordRpcClientAdapter(string clientId) : IDiscordRpcClient
{
    private readonly DiscordRpcClient _inner = new(clientId);

    public bool IsInitialized => _inner.IsInitialized;
    public bool Initialize() => _inner.Initialize();
    public void SetPresence(RichPresence presence) => _inner.SetPresence(presence);
    public void ClearPresence() => _inner.ClearPresence();
    public void Dispose() => _inner.Dispose();
}

public sealed class DiscordPresenceService : IDisposable
{
    private readonly object _sync = new();
    private readonly string _clientId;
    private readonly Action<string>? _diagnostic;
    private readonly Func<string, IDiscordRpcClient> _clientFactory;
    private IDiscordRpcClient? _client;
    private bool _failureReported;
    private bool _disposed;

    public DiscordPresenceService(string clientId, Action<string>? diagnostic = null)
        : this(clientId, diagnostic, id => new DiscordRpcClientAdapter(id))
    {
    }

    internal DiscordPresenceService(
        string clientId,
        Action<string>? diagnostic,
        Func<string, IDiscordRpcClient> clientFactory)
    {
        _clientId = clientId;
        _diagnostic = diagnostic;
        _clientFactory = clientFactory;
    }

    public bool IsEnabled => !string.IsNullOrWhiteSpace(_clientId);
    public string ClientId => _clientId;

    public void Initialize()
    {
        if (!IsEnabled)
        {
            return;
        }

        string? failureMessage = null;
        lock (_sync)
        {
            if (_disposed || _client is not null)
            {
                return;
            }

            try
            {
                _client = _clientFactory(_clientId);
                _client.Initialize();
            }
            catch (Exception ex)
            {
                failureMessage = HandleFailureLocked(ex);
            }
        }

        if (failureMessage is not null)
        {
            _diagnostic?.Invoke(failureMessage);
        }
    }

    public void SetPlaying(string profileName)
    {
        string? failureMessage = null;
        lock (_sync)
        {
            if (_disposed || _client is null || !_client.IsInitialized)
            {
                return;
            }

            try
            {
                _client.SetPresence(new RichPresence
                {
                    Details = profileName,
                    State = null,
                    Assets = new Assets
                    {
                        LargeImageText = "CORDON — S.T.A.L.K.E.R. Mod Launcher"
                    }
                });
            }
            catch (Exception ex)
            {
                failureMessage = HandleFailureLocked(ex);
            }
        }

        if (failureMessage is not null)
        {
            _diagnostic?.Invoke(failureMessage);
        }
    }

    public void Clear()
    {
        string? failureMessage = null;
        lock (_sync)
        {
            if (_disposed || _client is null || !_client.IsInitialized)
            {
                return;
            }

            try
            {
                _client.ClearPresence();
            }
            catch (Exception ex)
            {
                failureMessage = HandleFailureLocked(ex);
            }
        }

        if (failureMessage is not null)
        {
            _diagnostic?.Invoke(failureMessage);
        }
    }

    public void Dispose()
    {
        IDiscordRpcClient? client;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            client = _client;
            _client = null;
        }

        try
        {
            if (client is { IsInitialized: true })
            {
                client.ClearPresence();
            }

            client?.Dispose();
        }
        catch
        {
            // ignore
        }
    }

    private string? HandleFailureLocked(Exception ex)
    {
        try
        {
            _client?.Dispose();
        }
        catch
        {
            // The original Discord error is more useful than a disposal error.
        }

        _client = null;
        if (_failureReported || _disposed)
        {
            return null;
        }

        _failureReported = true;
        return LocalizedText.Format(Strings.Discord_UnavailableFormat, ex.Message);
    }
}

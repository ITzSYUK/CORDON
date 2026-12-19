namespace StalkerModLauncher.Infrastructure;

public sealed class DebouncedAsyncAction : IDisposable
{
    private readonly Func<Task> _action;
    private readonly TimeSpan _delay;
    private readonly Action<Exception>? _onError;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _executionLock = new(1, 1);
    private CancellationTokenSource? _cancellation;
    private int _activeTasks;
    private bool _disposed;

    public DebouncedAsyncAction(
        Func<Task> action,
        TimeSpan delay,
        Action<Exception>? onError = null)
    {
        _action = action;
        _delay = delay;
        _onError = onError;
    }

    internal event EventHandler<Exception>? Faulted;

    public void Schedule()
    {
        CancellationToken token;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _cancellation?.Cancel();
            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
            token = _cancellation.Token;
            _activeTasks++;
        }

        _ = RunAsync(token);
    }

    public void Cancel()
    {
        lock (_sync)
        {
            _cancellation?.Cancel();
            _cancellation?.Dispose();
            _cancellation = null;
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_delay, cancellationToken);
            await _executionLock.WaitAsync(cancellationToken);
            try
            {
                if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed))
                {
                    return;
                }

                await _action();
            }
            finally
            {
                _executionLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // A newer scheduled action superseded this one.
        }
        catch (Exception ex)
        {
            Faulted?.Invoke(this, ex);
            (_onError ?? AsyncRelayCommand.GlobalErrorHandler)?.Invoke(ex);
        }
        finally
        {
            lock (_sync)
            {
                _activeTasks--;
                if (_disposed && _activeTasks == 0)
                {
                    _executionLock.Dispose();
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cancellation?.Cancel();
            _cancellation?.Dispose();
            _cancellation = null;
            if (_activeTasks == 0)
            {
                _executionLock.Dispose();
            }
        }
    }
}

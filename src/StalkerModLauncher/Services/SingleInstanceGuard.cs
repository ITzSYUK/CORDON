using System.Threading;

namespace StalkerModLauncher.Services;

public sealed class SingleInstanceGuard : IDisposable
{
    private static readonly Dictionary<string, Thread> ActiveGuards = new(StringComparer.Ordinal);
    private readonly string _mutexName;
    private readonly Mutex _mutex;
    private readonly Thread? _ownerThread;
    private readonly int _ownerThreadId;
    private bool _ownsMutex;
    private bool _disposed;

    public SingleInstanceGuard(string name)
    {
        _mutexName = $"Local\\{name}";
        _mutex = new Mutex(initiallyOwned: true, _mutexName, out var createdNew);
        if (createdNew)
        {
            _ownsMutex = true;
        }
        else
        {
            bool heldInProcess;
            lock (ActiveGuards)
            {
                heldInProcess = ActiveGuards.TryGetValue(_mutexName, out var existingOwner) && existingOwner.IsAlive;
            }

            if (!heldInProcess)
            {
                try
                {
                    _ownsMutex = _mutex.WaitOne(0, exitContext: false);
                }
                catch (AbandonedMutexException)
                {
                    _ownsMutex = true;
                }
            }
        }

        if (_ownsMutex)
        {
            _ownerThread = Thread.CurrentThread;
            _ownerThreadId = Environment.CurrentManagedThreadId;
            lock (ActiveGuards)
            {
                ActiveGuards[_mutexName] = _ownerThread;
            }
        }
    }

    public bool IsPrimaryInstance => _ownsMutex;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsMutex)
        {
            lock (ActiveGuards)
            {
                if (ActiveGuards.TryGetValue(_mutexName, out var currentOwner) &&
                    ReferenceEquals(currentOwner, _ownerThread))
                {
                    ActiveGuards.Remove(_mutexName);
                }
            }

            if (Environment.CurrentManagedThreadId == _ownerThreadId)
            {
                try
                {
                    _mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // Guard against mismatched ownership state during teardown.
                }
            }

            _ownsMutex = false;
        }

        _mutex.Dispose();
    }
}

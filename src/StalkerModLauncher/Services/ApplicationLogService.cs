using System.Text;
using System.Threading.Channels;
using StalkerModLauncher.Models;

namespace StalkerModLauncher.Services;

public sealed class ApplicationLogService : IDisposable
{
    private const long MaxLogFileBytes = 1024 * 1024;
    private const string LogFileName = "launcher.log";
    private const string PreviousLogFileName = "launcher.old.log";
    private readonly AppPaths _paths;
    private readonly object _sync = new();
    private readonly object _queueSync = new();
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(4096)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
    private readonly Task _writerTask;
    private volatile LauncherLogLevel _level = LauncherLogLevel.Standard;
    private int _pendingWrites;
    private TaskCompletionSource? _drainedTcs;
    private bool _disposed;

    public ApplicationLogService(AppPaths paths)
    {
        _paths = paths;
        _writerTask = Task.Run(ProcessQueueAsync);
    }

    public LauncherLogLevel Level
    {
        get => _level;
        set => _level = value;
    }

    public string Write(
        string message,
        DateTime? timestamp = null,
        LauncherLogLevel messageLevel = LauncherLogLevel.Standard)
    {
        var time = timestamp ?? DateTime.Now;
        var displayEntry = $"[{time:HH:mm:ss}] {message}";
        if (messageLevel > _level)
        {
            return displayEntry;
        }

        var fileEntry = $"[{time:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}";
        lock (_queueSync)
        {
            if (_disposed)
            {
                return displayEntry;
            }

            if (_queue.Writer.TryWrite(fileEntry))
            {
                _pendingWrites++;
            }
        }

        return displayEntry;
    }

    internal Task FlushAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource? tcs;
        lock (_queueSync)
        {
            if (_pendingWrites == 0 || _disposed)
            {
                return Task.CompletedTask;
            }

            _drainedTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs = _drainedTcs;
        }

        return cancellationToken.CanBeCanceled ? tcs.Task.WaitAsync(cancellationToken) : tcs.Task;
    }

    public void Dispose()
    {
        lock (_queueSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _queue.Writer.TryComplete();
        }

        try
        {
            _writerTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // File logging is best-effort during shutdown.
        }
    }

    private async Task ProcessQueueAsync()
    {
        var batch = new List<string>(32);
        try
        {
            while (await _queue.Reader.WaitToReadAsync())
            {
                batch.Clear();
                while (_queue.Reader.TryRead(out var entry))
                {
                    batch.Add(entry);
                }

                if (batch.Count == 0)
                {
                    continue;
                }

                WriteBatchToFile(batch);

                lock (_queueSync)
                {
                    _pendingWrites = Math.Max(0, _pendingWrites - batch.Count);
                    if (_pendingWrites == 0)
                    {
                        _drainedTcs?.TrySetResult();
                        _drainedTcs = null;
                    }
                }
            }
        }
        finally
        {
            lock (_queueSync)
            {
                _pendingWrites = 0;
                _drainedTcs?.TrySetResult();
                _drainedTcs = null;
            }
        }
    }

    private void WriteBatchToFile(IReadOnlyList<string> entries)
    {
        try
        {
            lock (_sync)
            {
                Directory.CreateDirectory(_paths.ConfigDirectory);
                var logPath = Path.Combine(_paths.ConfigDirectory, LogFileName);
                var existingLength = File.Exists(logPath) ? new FileInfo(logPath).Length : 0;
                var buffer = new StringBuilder();
                var bufferedBytes = 0L;

                void FlushBuffer()
                {
                    if (buffer.Length == 0)
                    {
                        return;
                    }

                    var chunk = buffer.ToString();
                    buffer.Clear();
                    File.AppendAllText(logPath, chunk);
                    existingLength += bufferedBytes;
                    bufferedBytes = 0;
                }

                foreach (var entry in entries)
                {
                    if (existingLength + bufferedBytes >= MaxLogFileBytes)
                    {
                        FlushBuffer();
                        RotateIfNeeded(logPath, PreviousLogFileName);
                        existingLength = File.Exists(logPath) ? new FileInfo(logPath).Length : 0;
                    }

                    buffer.Append(entry);
                    bufferedBytes += Encoding.UTF8.GetByteCount(entry);
                }

                FlushBuffer();
            }
        }
        catch
        {
            // File logging is best-effort.
        }
    }

    private void RotateIfNeeded(string logPath, string previousLogFileName)
    {
        try
        {
            var info = new FileInfo(logPath);
            if (!info.Exists || info.Length < MaxLogFileBytes)
            {
                return;
            }

            var previousLogPath = Path.Combine(_paths.ConfigDirectory, previousLogFileName);
            File.Move(logPath, previousLogPath, overwrite: true);
        }
        catch
        {
            // Keep appending to the current log file if rotation fails (e.g. previous log is locked).
        }
    }
}

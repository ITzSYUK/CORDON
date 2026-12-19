using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public sealed class X86UsvfsHostRuntime(string? runtimeDirectory = null) : IUsvfsRuntime
{
    private readonly string _runtimeDirectory = Path.GetFullPath(runtimeDirectory ?? AppContext.BaseDirectory);

    public IUsvfsRuntimeSession CreateSession(
        UsvfsMappingPlan mappingPlan,
        UsvfsRuntimeOptions options,
        IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(mappingPlan);
        ArgumentNullException.ThrowIfNull(options);
        return new Session(_runtimeDirectory, mappingPlan, options, UsvfsSessionReservation.Acquire());
    }

    public async Task<UsvfsProcessLaunchResult> RunAsync(
        UsvfsMappingPlan mappingPlan,
        UsvfsProcessLaunchRequest launchRequest,
        UsvfsRuntimeOptions options,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await using var session = CreateSession(mappingPlan, options, progress);
        using var process = session.StartProcess(launchRequest, progress, cancellationToken);
        var processId = process.Id;
        var exitCode = await session.GetExitCodeAsync(cancellationToken);
        return new UsvfsProcessLaunchResult(exitCode, processId);
    }

    internal static IReadOnlyList<int> ReadProcessIds(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return [];
        }

        try
        {
            return File.ReadAllLines(path)
                .Select(line => int.TryParse(line, out var processId) ? processId : 0)
                .Where(processId => processId > 0)
                .Distinct()
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal sealed class Session : IUsvfsRuntimeSession
    {
        private const uint ConfigMagic = 0x34534656; // VFS4
        private const uint VirtualExecutableConfigMagic = 0x35534656; // VFS5
        private const int MaxMappings = 4_000_000;
        private readonly string _runtimeDirectory;
        private readonly UsvfsMappingPlan _mappingPlan;
        private readonly UsvfsRuntimeOptions _options;
        private readonly UsvfsSessionReservation _reservation;
        private readonly object _sync = new();
        private SafeWaitHandle? _hostJob;
        private Process? _hostProcess;
        private string? _configurationPath;
        private string? _processListPath;
        private string? _errorPath;
        private bool _disposed;

        public Session(
            string runtimeDirectory,
            UsvfsMappingPlan mappingPlan,
            UsvfsRuntimeOptions options,
            UsvfsSessionReservation reservation)
        {
            _runtimeDirectory = runtimeDirectory;
            _mappingPlan = mappingPlan;
            _options = options;
            _reservation = reservation;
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
                if (_hostProcess is not null)
                {
                    throw new InvalidOperationException(Strings.Error_UsvfsX86SessionAlreadyStarted);
                }

                var hostPath = Path.Combine(_runtimeDirectory, UsvfsRuntimeFiles.X86HostFileName);
                if (!File.Exists(hostPath))
                {
                    throw new FileNotFoundException(Strings.Error_UsvfsX86HostMissing, hostPath);
                }

                if (launchRequest.StartFromVirtualPath)
                {
                    UsvfsRuntimeFiles.RequireVirtualExecutableHost(hostPath);
                }

                _configurationPath = Path.Combine(
                    AppPaths.Current.TempDirectory,
                    $"stalker-usvfs-x86-{Guid.NewGuid():N}.bin");
                _processListPath = _configurationPath + ".pids";
                _errorPath = _configurationPath + ".error";
                Directory.CreateDirectory(Path.GetDirectoryName(_configurationPath)!);
                WriteConfiguration(_configurationPath, _mappingPlan, launchRequest, _options);
                progress?.Report(LocalizedText.Format(Strings.Progress_UsvfsX86StartingFormat, launchRequest.ExecutablePath));
                var hostProcess = Process.Start(new ProcessStartInfo
                {
                    FileName = hostPath,
                    Arguments = Quote(_configurationPath),
                    WorkingDirectory = _runtimeDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }) ?? throw new InvalidOperationException(Strings.Error_UsvfsX86HostStartFailed);
                _hostJob = TryCreateKillOnCloseJob(hostProcess);
                _hostProcess = hostProcess;
                return hostProcess;
            }
        }

        public async Task<int> GetExitCodeAsync(CancellationToken cancellationToken = default)
        {
            Process? process;
            string? errorPath;
            lock (_sync)
            {
                process = _hostProcess;
                errorPath = _errorPath;
            }

            if (process is null)
            {
                throw new InvalidOperationException(Strings.Error_UsvfsX86SessionNotStarted);
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var exitCode = process.ExitCode;
            if (exitCode != 0 && TryReadHostError(errorPath) is { Length: > 0 } errorMessage)
            {
                throw new InvalidOperationException(
                    LocalizedText.Format(Strings.Error_UsvfsX86HostFailedFormat, errorMessage));
            }

            return exitCode;
        }

        public IReadOnlyList<int> GetActiveProcessIds()
        {
            string? processListPath;
            Process? hostProcess;
            lock (_sync)
            {
                if (_disposed)
                {
                    return [];
                }

                processListPath = _processListPath;
                hostProcess = _hostProcess;
            }

            var processIds = new HashSet<int>(ReadProcessIds(processListPath));
            try
            {
                if (hostProcess is { HasExited: false })
                {
                    processIds.Add(hostProcess.Id);
                }
            }
            catch (InvalidOperationException)
            {
            }

            return processIds.ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            Process? hostProcess;
            SafeWaitHandle? hostJob;
            string? configPath;
            string? pidListPath;
            string? errorPath;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                hostProcess = _hostProcess;
                _hostProcess = null;
                hostJob = _hostJob;
                _hostJob = null;
                configPath = _configurationPath;
                pidListPath = _processListPath;
                errorPath = _errorPath;
            }

            try
            {
                if (hostProcess is not null)
                {
                    try
                    {
                        if (!hostProcess.HasExited)
                        {
                            try
                            {
                                hostProcess.Kill(entireProcessTree: true);
                            }
                            catch (InvalidOperationException)
                            {
                            }
                            catch (Win32Exception)
                            {
                            }

                            try
                            {
                                await hostProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                            }
                            catch
                            {
                            }
                        }
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            }
            finally
            {
                hostJob?.Dispose();
                foreach (var path in new[] { configPath, pidListPath, errorPath })
                {
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        FileSystemSafety.DeleteFileSafely(path);
                    }
                }

                _reservation.Dispose();
            }
        }

        internal static string? TryReadHostError(string? errorPath)
        {
            if (string.IsNullOrWhiteSpace(errorPath) || !File.Exists(errorPath))
            {
                return null;
            }

            try
            {
                var content = File.ReadAllText(errorPath, Encoding.UTF8).Trim();
                return content.Length > 0 ? content : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        internal static void WriteConfiguration(
            string path,
            UsvfsMappingPlan mappingPlan,
            UsvfsProcessLaunchRequest request,
            UsvfsRuntimeOptions options)
        {
            var operations = mappingPlan.Operations
                .OrderBy(operation => operation.Order)
                .ToArray();
            if (operations.Length > MaxMappings)
            {
                throw new InvalidOperationException(
                    LocalizedText.Format(Strings.Error_UsvfsX86TooManyMappingsFormat, MaxMappings));
            }

            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: false);
            writer.Write(request.StartFromVirtualPath ? VirtualExecutableConfigMagic : ConfigMagic);
            WriteUtf8(writer, options.InstanceName);
            WriteUtf8(writer, request.ExecutablePath);
            WriteUtf8(writer, request.Arguments ?? string.Empty);
            WriteUtf8(writer, request.WorkingDirectory);
            WriteUtf8(writer, options.DiagnosticLogPath ?? string.Empty);
            writer.Write((byte)(options.DebugMode ? 1 : 0));
            writer.Write((byte)(options.LogToConsole ? 1 : 0));
            writer.Write((uint)operations.Length);
            foreach (var operation in operations)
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

                writer.Write((uint)operation.Kind);
                writer.Write((uint)flags);
                WriteUtf8(writer, operation.SourcePath);
                WriteUtf8(writer, operation.DestinationPath);
            }
        }

        private static SafeWaitHandle? TryCreateKillOnCloseJob(Process hostProcess)
        {
            const uint jobObjectLimitKillOnJobClose = 0x00002000;
            const int jobObjectExtendedLimitInformation = 9;
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job.IsInvalid)
            {
                job.Dispose();
                return null;
            }

            try
            {
                var info = new JobObjectExtendedLimitInformation();
                info.BasicLimitInformation.LimitFlags = jobObjectLimitKillOnJobClose;
                if (!SetInformationJobObject(
                        job,
                        jobObjectExtendedLimitInformation,
                        ref info,
                        Marshal.SizeOf<JobObjectExtendedLimitInformation>()) ||
                    !AssignProcessToJobObject(job, hostProcess.SafeHandle))
                {
                    job.Dispose();
                    return null;
                }

                return job;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                job.Dispose();
                return null;
            }
        }

        private static void WriteUtf8(BinaryWriter writer, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            writer.Write((uint)bytes.Length);
            writer.Write(bytes);
        }

        private static string Quote(string value) =>
            "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeWaitHandle CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            SafeWaitHandle job,
            int informationClass,
            ref JobObjectExtendedLimitInformation information,
            int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(SafeWaitHandle job, SafeProcessHandle process);
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace StalkerModLauncher.Services;

internal sealed class WindowsGameJob : IDisposable
{
    private const int ErrorAlreadyExists = 183;
    private const int ErrorMoreData = 234;
    private const uint CreateSuspended = 0x00000004;
    private const uint JobAssignProcessAndQuery = 0x0005;
    private const uint JobSetAttributes = 0x0002;
    private const int BasicAccountingInformation = 1;
    private const int BasicProcessIdList = 3;
    private const int AssociateCompletionPortInformation = 7;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint StillActive = 259;
    private const uint JobMsgActiveProcessZero = 4;
    private const uint JobMsgNewProcess = 6;
    private const uint JobMsgExitProcess = 7;
    private const uint JobMsgAbnormalExitProcess = 8;
    private static readonly UIntPtr JobCompletionKey = new(1);
    private static readonly UIntPtr ShutdownCompletionKey = new(2);

    private readonly SafeWaitHandle _handle;
    private readonly object _monitorLock = new();
    private SafeWaitHandle? _completionPort;
    private Task<JobMonitorResult>? _monitorTask;
    private TaskCompletionSource? _activeProcessesZero;
    private bool _monitorShutdownPosted;
    private volatile bool _terminated;

    public WindowsGameJob(SafeWaitHandle handle)
    {
        _handle = handle;
    }

    public static WindowsGameJob Create(string? name = null, bool attachMonitor = false)
    {
        WindowsGameJob job;
        if (name is null)
        {
            job = FromHandle(CreateJobObjectW(IntPtr.Zero, null));
        }
        else
        {
            // The UAC prompt may use a different administrator account.
            using var identity = WindowsIdentity.GetCurrent();
            var descriptor = new RawSecurityDescriptor($"D:P(A;;GA;;;{identity.User})(A;;GA;;;BA)(A;;GA;;;SY)");
            var buffer = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(buffer, 0);
            var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                var attributes = new SecurityAttributes
                {
                    Length = Marshal.SizeOf<SecurityAttributes>(),
                    SecurityDescriptor = pinned.AddrOfPinnedObject()
                };
                var handle = CreateJobObjectW(ref attributes, name);
                if (Marshal.GetLastWin32Error() == ErrorAlreadyExists)
                {
                    handle.Dispose();
                    throw new Win32Exception(ErrorAlreadyExists);
                }

                job = FromHandle(handle);
            }
            finally
            {
                pinned.Free();
            }
        }

        if (attachMonitor)
        {
            job.TryAttachCompletionMonitor();
        }

        return job;
    }

    public static WindowsGameJob Open(string name, bool attachMonitor = false)
    {
        var job = FromHandle(OpenJobObjectW(JobAssignProcessAndQuery | JobSetAttributes, false, name));
        if (attachMonitor)
        {
            job.TryAttachCompletionMonitor();
        }

        return job;
    }

    private static WindowsGameJob FromHandle(SafeWaitHandle job)
    {
        if (!job.IsInvalid) return new WindowsGameJob(job);
        var error = Marshal.GetLastWin32Error();
        job.Dispose();
        throw new Win32Exception(error);
    }

    public Process Start(string executable, string arguments, string workingDirectory)
    {
        var commandLine = Marshal.StringToHGlobalUni($"\"{executable}\" {arguments}");
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        ProcessInformation created;
        try
        {
            if (!CreateProcessW(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    CreateSuspended, IntPtr.Zero, workingDirectory, ref startup, out created))
                throw new Win32Exception();
        }
        finally
        {
            Marshal.FreeHGlobal(commandLine);
        }

        using var processHandle = new SafeProcessHandle(created.Process, ownsHandle: true);
        using var threadHandle = new SafeWaitHandle(created.Thread, ownsHandle: true);
        Process? process = null;
        try
        {
            // A wrapper can create its child and exit before an ordinary Process.Start returns.
            if (!AssignProcessToJobObject(_handle, processHandle))
                throw new Win32Exception();

            process = Process.GetProcessById(created.ProcessId);
            _ = process.SafeHandle;
            if (ResumeThread(threadHandle) == uint.MaxValue)
                throw new Win32Exception();

            return process;
        }
        catch
        {
            TerminateProcess(processHandle, 1);
            process?.Dispose();
            throw;
        }
    }

    public ProfileLaunchHandle Track(Process process) =>
        new(process, CompleteAndDisposeAsync(process), GetActiveProcessIds, TryTerminate, includeRootProcess: false);

    public async Task<int> WaitForCompletionAsync(Process process)
    {
        var rootProcessId = process.Id;
        var polledProcesses = new Dictionary<int, SafeProcessHandle>();
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            var exitCode = process.ExitCode;
            CapturePolledProcesses(polledProcesses, rootProcessId);
            while (GetActiveProcessCount() != 0)
            {
                CapturePolledProcesses(polledProcesses, rootProcessId);
                if (_activeProcessesZero is { } zeroSignal)
                {
                    await Task.WhenAny(zeroSignal.Task, Task.Delay(250)).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(50).ConfigureAwait(false);
                }
            }

            CapturePolledProcesses(polledProcesses, rootProcessId);
            var polledNonZero = CollectPolledNonZeroExitCode(polledProcesses);
            JobMonitorResult monitorResult = default;
            if (_monitorTask is { } monitorTask)
            {
                SignalMonitorShutdown();
                monitorResult = await monitorTask.ConfigureAwait(false);
            }

            if (exitCode == 0)
            {
                var childNonZero = monitorResult.NonZeroChildExitCode ?? polledNonZero;
                if (childNonZero is { } nonZero && nonZero != 0)
                {
                    exitCode = nonZero;
                }
                else if (monitorResult.AbnormalChildExit || _terminated)
                {
                    exitCode = 1;
                }
            }

            return exitCode;
        }
        finally
        {
            foreach (var handle in polledProcesses.Values)
            {
                handle.Dispose();
            }
        }
    }

    private async Task<int> CompleteAndDisposeAsync(Process process)
    {
        using (this) return await WaitForCompletionAsync(process).ConfigureAwait(false);
    }

    private void TryAttachCompletionMonitor()
    {
        SafeWaitHandle? port = null;
        try
        {
            port = CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, UIntPtr.Zero, 1);
            if (port.IsInvalid)
            {
                port.Dispose();
                return;
            }

            var association = new AssociateCompletionPort
            {
                CompletionKey = JobCompletionKey,
                CompletionPort = port.DangerousGetHandle()
            };
            if (!SetInformationJobObject(_handle, AssociateCompletionPortInformation, ref association, Marshal.SizeOf<AssociateCompletionPort>()))
            {
                port.Dispose();
                return;
            }

            lock (_monitorLock)
            {
                var monitorPort = port;
                var zeroSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _activeProcessesZero = zeroSignal;
                _completionPort = monitorPort;
                _monitorTask = Task.Run(() => RunCompletionMonitor(monitorPort, zeroSignal));
                port = null;
            }
        }
        catch
        {
            port?.Dispose();
        }
    }

    private static JobMonitorResult RunCompletionMonitor(SafeWaitHandle port, TaskCompletionSource activeProcessesZero)
    {
        var handles = new Dictionary<int, SafeProcessHandle>();
        int? nonZeroChildExitCode = null;
        var abnormalExit = false;

        try
        {
            while (GetQueuedCompletionStatus(port, out var message, out var key, out var overlapped, uint.MaxValue))
            {
                if (key == ShutdownCompletionKey)
                {
                    break;
                }

                if (key != JobCompletionKey)
                {
                    continue;
                }

                var pid = overlapped.ToInt32();
                switch (message)
                {
                    case JobMsgNewProcess when pid > 0 && !handles.ContainsKey(pid):
                        var processHandle = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, pid);
                        if (!processHandle.IsInvalid)
                        {
                            handles[pid] = processHandle;
                        }
                        else
                        {
                            processHandle.Dispose();
                        }
                        break;

                    case JobMsgAbnormalExitProcess:
                        abnormalExit = true;
                        RecordExitedProcess(pid, handles, ref nonZeroChildExitCode);
                        break;

                    case JobMsgExitProcess:
                        RecordExitedProcess(pid, handles, ref nonZeroChildExitCode);
                        break;

                    case JobMsgActiveProcessZero:
                        DrainRemainingHandles(handles, ref nonZeroChildExitCode);
                        activeProcessesZero.TrySetResult();
                        break;
                }
            }

            DrainRemainingHandles(handles, ref nonZeroChildExitCode);
        }
        finally
        {
            activeProcessesZero.TrySetResult();
            foreach (var handle in handles.Values)
            {
                handle.Dispose();
            }

            port.Dispose();
        }

        return new JobMonitorResult(nonZeroChildExitCode, abnormalExit);
    }

    private static void RecordExitedProcess(
        int pid,
        Dictionary<int, SafeProcessHandle> handles,
        ref int? nonZeroChildExitCode)
    {
        if (!handles.Remove(pid, out var processHandle))
        {
            return;
        }

        using (processHandle)
        {
            if (nonZeroChildExitCode is null &&
                GetExitCodeProcess(processHandle, out var code) &&
                code != StillActive &&
                code != 0)
            {
                nonZeroChildExitCode = unchecked((int)code);
            }
        }
    }

    private static void DrainRemainingHandles(
        Dictionary<int, SafeProcessHandle> handles,
        ref int? nonZeroChildExitCode)
    {
        if (handles.Count == 0)
        {
            return;
        }

        foreach (var pid in handles.Keys.ToArray())
        {
            if (handles.TryGetValue(pid, out var processHandle) &&
                GetExitCodeProcess(processHandle, out var code) &&
                code != StillActive)
            {
                handles.Remove(pid);
                using (processHandle)
                {
                    if (nonZeroChildExitCode is null && code != 0)
                    {
                        nonZeroChildExitCode = unchecked((int)code);
                    }
                }
            }
        }
    }

    private void SignalMonitorShutdown()
    {
        lock (_monitorLock)
        {
            if (_completionPort is null || _monitorShutdownPosted || _completionPort.IsClosed)
            {
                return;
            }

            _monitorShutdownPosted = true;
            PostQueuedCompletionStatus(_completionPort, 0, ShutdownCompletionKey, IntPtr.Zero);
        }
    }

    private void CapturePolledProcesses(Dictionary<int, SafeProcessHandle> tracked, int rootProcessId)
    {
        try
        {
            foreach (var pid in GetActiveProcessIds())
            {
                if (pid <= 0 || pid == rootProcessId || tracked.ContainsKey(pid))
                {
                    continue;
                }

                var processHandle = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, pid);
                if (!processHandle.IsInvalid)
                {
                    tracked[pid] = processHandle;
                }
                else
                {
                    processHandle.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or Win32Exception)
        {
        }
    }

    private static int? CollectPolledNonZeroExitCode(Dictionary<int, SafeProcessHandle> tracked)
    {
        foreach (var processHandle in tracked.Values)
        {
            if (GetExitCodeProcess(processHandle, out var code) && code != StillActive && code != 0)
            {
                return unchecked((int)code);
            }
        }

        return null;
    }

    private uint GetActiveProcessCount()
    {
        if (!QueryInformationJobObject(_handle, BasicAccountingInformation, out var info,
                Marshal.SizeOf<JobAccounting>(), IntPtr.Zero))
            throw new Win32Exception();

        return info.ActiveProcesses;
    }

    private int[] GetActiveProcessIds()
    {
        const int headerSize = 2 * sizeof(int);
        for (var capacity = 16; ; capacity = checked(capacity * 2))
        {
            var size = checked(headerSize + capacity * IntPtr.Size);
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (QueryInformationJobObject(_handle, BasicProcessIdList, buffer, size, IntPtr.Zero))
                {
                    var ids = new int[Marshal.ReadInt32(buffer, sizeof(int))];
                    for (var index = 0; index < ids.Length; index++)
                        ids[index] = Marshal.ReadIntPtr(buffer, headerSize + index * IntPtr.Size).ToInt32();

                    return ids;
                }

                var error = Marshal.GetLastWin32Error();
                if (error != ErrorMoreData) throw new Win32Exception(error);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private bool TryTerminate()
    {
        try
        {
            if (GetActiveProcessCount() <= 0)
            {
                return false;
            }

            _terminated = true;
            return TerminateJobObject(_handle, 1);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or Win32Exception)
        {
            return false;
        }
    }

    public void Dispose()
    {
        SignalMonitorShutdown();
        _handle.Dispose();
    }

    private readonly record struct JobMonitorResult(int? NonZeroChildExitCode, bool AbnormalChildExit);

    [StructLayout(LayoutKind.Sequential)]
    private struct AssociateCompletionPort
    {
        public UIntPtr CompletionKey;
        public IntPtr CompletionPort;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        public long TotalUserTime, TotalKernelTime, PeriodUserTime, PeriodKernelTime;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateJobObjectW(ref SecurityAttributes attributes, string name);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle OpenJobObjectW(uint access, bool inheritHandle, string name);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string application, IntPtr commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string directory, ref StartupInfo startup,
        out ProcessInformation process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeWaitHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeWaitHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeWaitHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(
        SafeWaitHandle job, int informationClass, out JobAccounting result, int size, IntPtr returnedSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(
        SafeWaitHandle job, int informationClass, IntPtr result, int size, IntPtr returnedSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        SafeWaitHandle job, int informationClass, ref AssociateCompletionPort information, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle CreateIoCompletionPort(
        IntPtr fileHandle, IntPtr existingCompletionPort, UIntPtr completionKey, uint numberOfConcurrentThreads);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetQueuedCompletionStatus(
        SafeWaitHandle completionPort, out uint numberOfBytesTransferred, out UIntPtr completionKey, out IntPtr overlapped, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PostQueuedCompletionStatus(
        SafeWaitHandle completionPort, uint numberOfBytesTransferred, UIntPtr completionKey, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(
        uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
}

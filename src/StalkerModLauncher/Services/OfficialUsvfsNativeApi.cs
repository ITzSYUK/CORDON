using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using StalkerModLauncher.Resources;
using System.Text;

namespace StalkerModLauncher.Services;

public sealed class OfficialUsvfsNativeApi : IUsvfsNativeApi
{
    internal const int ErrorElevationRequired = 740;
    private const int ErrorInsufficientBuffer = 122;
    private readonly byte[] _logBuffer = new byte[8192];
    private readonly object _logBufferSync = new();

    public IntPtr CreateParameters()
    {
        var parameters = Native.usvfsCreateParameters();
        if (parameters == IntPtr.Zero)
        {
            throw new InvalidOperationException(Strings.Error_UsvfsParametersNull);
        }

        return parameters;
    }

    public void FreeParameters(IntPtr parameters)
    {
        if (parameters != IntPtr.Zero)
        {
            Native.usvfsFreeParameters(parameters);
        }
    }

    public void SetInstanceName(IntPtr parameters, string name) =>
        Native.usvfsSetInstanceName(parameters, ToNullTerminatedUtf8(name));
    public void SetDebugMode(IntPtr parameters, bool debugMode) => Native.usvfsSetDebugMode(parameters, debugMode);
    public void SetLogLevel(IntPtr parameters, UsvfsLogLevel level) => Native.usvfsSetLogLevel(parameters, level);
    public void SetCrashDumpType(IntPtr parameters, UsvfsCrashDumpType type) => Native.usvfsSetCrashDumpType(parameters, type);
    public void SetCrashDumpPath(IntPtr parameters, string path) =>
        Native.usvfsSetCrashDumpPath(parameters, ToNullTerminatedUtf8(path));
    public void InitLogging(bool toLocal) => Native.usvfsInitLogging(toLocal);
    public bool CreateVfs(IntPtr parameters) => Native.usvfsCreateVFS(parameters);
    public void DisconnectVfs() => Native.usvfsDisconnectVFS();
    public void ClearVirtualMappings() => Native.usvfsClearVirtualMappings();

    public IReadOnlyList<int> GetVfsProcessIds()
    {
        return ReadVfsProcessIdsWithRetry(
            Native.usvfsGetVFSProcessList,
            (capacity, buffer) =>
            {
                var ok = Native.usvfsGetVFSProcessList(ref capacity, buffer);
                return (ok, capacity, ok ? 0 : Marshal.GetLastWin32Error());
            });
    }

    internal delegate bool ProcessCountQuery(ref nuint count, IntPtr buffer);

    internal static IReadOnlyList<int> ReadVfsProcessIdsWithRetry(
        ProcessCountQuery queryCount,
        Func<nuint, IntPtr, (bool Ok, nuint Count, int LastError)> fillIds)
    {
        const int maxAttempts = 5;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            nuint count = 0;
            if (!queryCount(ref count, IntPtr.Zero))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    LocalizedText.Format(Strings.Error_NativeOperationFailedFormat, "usvfsGetVFSProcessList"));
            }

            if (count == 0)
            {
                return [];
            }

            var bufferCapacity = checked(count + 8);
            var buffer = Marshal.AllocHGlobal(checked((int)bufferCapacity * sizeof(uint)));
            try
            {
                var (ok, filledCount, error) = fillIds(bufferCapacity, buffer);
                if (ok && filledCount <= bufferCapacity)
                {
                    var result = new int[checked((int)filledCount)];
                    for (var index = 0; index < result.Length; index++)
                    {
                        result[index] = Marshal.ReadInt32(buffer, index * sizeof(uint));
                    }

                    return result;
                }

                if (attempt == maxAttempts - 1 || (error != ErrorInsufficientBuffer && filledCount <= bufferCapacity))
                {
                    throw new Win32Exception(
                        error,
                        LocalizedText.Format(Strings.Error_NativeOperationFailedFormat, "usvfsGetVFSProcessList"));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return [];
    }

    public bool TryGetLogMessage(out string message)
    {
        lock (_logBufferSync)
        {
            var buffer = _logBuffer;
            if (!Native.usvfsGetLogMessages(buffer, (nuint)buffer.Length, blocking: false))
            {
                message = string.Empty;
                return false;
            }

            var length = Array.IndexOf(buffer, (byte)0);
            if (length < 0)
            {
                length = buffer.Length;
            }

            message = Encoding.UTF8.GetString(buffer, 0, length);
            return true;
        }
    }

    public bool LinkDirectoryStatic(string sourcePath, string destinationPath, UsvfsLinkOptions flags)
    {
        return Native.usvfsVirtualLinkDirectoryStatic(sourcePath, destinationPath, flags);
    }

    public bool LinkFile(string sourcePath, string destinationPath, UsvfsLinkOptions flags)
    {
        return Native.usvfsVirtualLinkFile(sourcePath, destinationPath, flags);
    }

    public Task<UsvfsProcessHandle> CreateProcessHookedAsync(
        string executablePath,
        string commandLine,
        string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        const uint createSuspended = 0x00000004;
        var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
        if (!Native.usvfsCreateProcessHooked(
                executablePath,
                [.. commandLine, '\0'],
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                createSuspended,
                IntPtr.Zero,
                workingDirectory,
                ref startup,
                out var processInfo))
        {
            throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                LocalizedText.Format(Strings.Error_NativeOperationFailedFormat, "usvfsCreateProcessHooked"));
        }

        System.Diagnostics.Process? process = null;
        try
        {
            process = System.Diagnostics.Process.GetProcessById(unchecked((int)processInfo.dwProcessId));
            // Keep a handle open before the child can exit, so Process remains usable afterwards.
            _ = process.Handle;
            if (Native.ResumeThread(processInfo.hThread) == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return Task.FromResult(new UsvfsProcessHandle(process, WaitForExitAsync(processInfo, cancellationToken)));
        }
        catch
        {
            Native.TerminateProcess(processInfo.hProcess, 1);
            Native.CloseHandle(processInfo.hThread);
            Native.CloseHandle(processInfo.hProcess);
            process?.Dispose();
            throw;
        }
    }

    private static async Task<int> WaitForExitAsync(ProcessInformation processInfo, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var processWait = new ManualResetEvent(false)
        {
            SafeWaitHandle = new SafeWaitHandle(processInfo.hProcess, ownsHandle: false)
        };
        var registeredWait = ThreadPool.RegisterWaitForSingleObject(
            processWait,
            static (state, _) => ((TaskCompletionSource<int>)state!).TrySetResult(0),
            completion,
            Timeout.Infinite,
            executeOnlyOnce: true);
        using var cancellationRegistration = cancellationToken.Register(
            static state =>
            {
                var (tcs, token) = ((TaskCompletionSource<int>, CancellationToken))state!;
                tcs.TrySetCanceled(token);
            },
            (completion, cancellationToken));
        try
        {
            await completion.Task.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (!Native.GetExitCodeProcess(processInfo.hProcess, out var exitCode))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    LocalizedText.Format(Strings.Error_NativeOperationFailedFormat, "GetExitCodeProcess"));
            }

            await WaitForVfsProcessTreeAsync(cancellationToken).ConfigureAwait(false);

            return unchecked((int)exitCode);
        }
        finally
        {
            using var unregistered = new ManualResetEvent(false);
            if (!registeredWait.Unregister(unregistered))
            {
                unregistered.WaitOne(1000);
            }

            Native.CloseHandle(processInfo.hThread);
            Native.CloseHandle(processInfo.hProcess);
        }
    }

    private static async Task WaitForVfsProcessTreeAsync(CancellationToken cancellationToken)
    {
        const int requiredEmptyPolls = 10;
        var emptyPolls = 0;
        while (emptyPolls < requiredEmptyPolls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            nuint processCount = 0;
            if (!Native.usvfsGetVFSProcessList(ref processCount, IntPtr.Zero))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    LocalizedText.Format(Strings.Error_NativeOperationFailedFormat, "usvfsGetVFSProcessList"));
            }

            emptyPolls = processCount == 0 ? emptyPolls + 1 : 0;
            if (emptyPolls < requiredEmptyPolls)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static byte[] ToNullTerminatedUtf8(string value) =>
        [.. Encoding.UTF8.GetBytes(value), 0];

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    private static class Native
    {
        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr usvfsCreateParameters();

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void usvfsFreeParameters(IntPtr parameters);

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void usvfsSetInstanceName(IntPtr parameters, [In] byte[] name);

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void usvfsSetDebugMode(IntPtr parameters, [MarshalAs(UnmanagedType.Bool)] bool debugMode);

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void usvfsSetLogLevel(IntPtr parameters, UsvfsLogLevel level);

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void usvfsSetCrashDumpType(IntPtr parameters, UsvfsCrashDumpType type);

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void usvfsSetCrashDumpPath(IntPtr parameters, [In] byte[] path);

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.StdCall)]
        public static extern void usvfsInitLogging([MarshalAs(UnmanagedType.I1)] bool toLocal);

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.StdCall)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool usvfsCreateVFS(IntPtr parameters);

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.StdCall)]
        public static extern void usvfsDisconnectVFS();

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.StdCall)]
        public static extern void usvfsClearVirtualMappings();

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool usvfsGetVFSProcessList(ref nuint count, IntPtr processIds);

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.StdCall)]
        [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool usvfsGetLogMessages(
            [Out] byte[] buffer,
            nuint size,
            [MarshalAs(UnmanagedType.I1)] bool blocking);

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool usvfsVirtualLinkDirectoryStatic(
            string source,
            string destination,
            UsvfsLinkOptions flags);

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool usvfsVirtualLinkFile(
            string source,
            string destination,
            UsvfsLinkOptions flags);

        [DllImport("usvfs_x64.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool usvfsCreateProcessHooked(
            string? lpApplicationName,
            [In, Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref StartupInfo lpStartupInfo,
            out ProcessInformation lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint ResumeThread(IntPtr thread);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TerminateProcess(IntPtr process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr handle);
    }
}

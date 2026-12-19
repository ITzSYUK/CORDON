using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using StalkerModLauncher.Models;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class UsvfsRuntimeTests
{
    [Fact]
    public async Task SessionRetainsProcessThatExitedBeforeStartReturns()
    {
        using var exited = Process.Start(new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec")!,
            Arguments = "/c exit 0",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        await exited.WaitForExitAsync();
        var native = new FakeUsvfsNativeApi { StartedProcess = exited };
        await using var session = new UsvfsRuntime(native).CreateSession(
            new UsvfsMappingPlan(@"C:\game", @"C:\overwrite", []),
            new UsvfsRuntimeOptions("test-instance"));

        var returned = session.StartProcess(new UsvfsProcessLaunchRequest(@"C:\game\start.exe", "", @"C:\game"));

        Assert.Same(exited, returned);
        Assert.Equal(0, await session.GetExitCodeAsync());
    }

    [Theory]
    [InlineData(false, UsvfsLogLevel.Info)]
    [InlineData(true, UsvfsLogLevel.Debug)]
    public async Task CreateSessionUsesDebugLoggingOnlyWhenDebuggerModeIsRequested(bool debugMode, UsvfsLogLevel logLevel)
    {
        var native = new FakeUsvfsNativeApi();
        var runtime = new UsvfsRuntime(native);
        await using var session = runtime.CreateSession(
            new UsvfsMappingPlan(@"C:\game", @"C:\overwrite", []),
            new UsvfsRuntimeOptions("test-instance", DebugMode: debugMode));

        Assert.Equal(debugMode, native.DebugMode);
        Assert.Equal(logLevel, native.LogLevel);
    }

    [Fact]
    public async Task RunAsyncAppliesMappingsInPriorityOrderAndRunsHookedProcess()
    {
        var native = new FakeUsvfsNativeApi();
        var runtime = new UsvfsRuntime(native);
        var plan = new UsvfsMappingPlan(
            @"C:\game",
            @"C:\workspace\userdata\overwrite",
            [
                new UsvfsMappingOperation(
                    UsvfsMappingKind.DirectoryStatic,
                    @"C:\mod",
                    @"C:\game",
                    "patch",
                    2),
                new UsvfsMappingOperation(
                    UsvfsMappingKind.DirectoryStatic,
                    @"C:\game",
                    @"C:\game",
                    "base",
                    1),
                new UsvfsMappingOperation(
                    UsvfsMappingKind.File,
                    @"C:\workspace\userdata\writable-game-files\localization.ltx",
                    @"C:\game\gamedata\configs\localization.ltx",
                    "profile writable files",
                    3),
                new UsvfsMappingOperation(
                    UsvfsMappingKind.DirectoryStatic,
                    @"C:\workspace\userdata\overwrite",
                    @"C:\game",
                    "profile overwrite",
                    4,
                    MonitorChanges: true,
                    CreateTarget: true)
            ]);

        var result = await runtime.RunAsync(
            plan,
            new UsvfsProcessLaunchRequest(@"C:\game\bin\xrEngine.exe", "-nointro", @"C:\game"),
            new UsvfsRuntimeOptions("test-instance"));

        Assert.Equal(Environment.ProcessId, result.ProcessId);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("create-vfs", native.Calls);
        Assert.True(native.LogToConsole);
        Assert.Contains("clear-mappings", native.Calls);
        Assert.Contains("disconnect", native.Calls);
        Assert.Contains("free-parameters", native.Calls);
        Assert.Equal(
            ["base", "patch", "profile writable files", "profile overwrite"],
            native.Mappings.Select(mapping => mapping.SourceName).ToArray());
        Assert.Equal(UsvfsLinkOptions.Recursive, native.Mappings[0].Flags);
        Assert.Equal(
            UsvfsLinkOptions.Recursive | UsvfsLinkOptions.MonitorChanges | UsvfsLinkOptions.CreateTarget,
            native.Mappings[3].Flags);
        Assert.Equal("\"C:\\game\\bin\\xrEngine.exe\" -nointro", native.CommandLine);
        Assert.Equal(@"C:\game", native.WorkingDirectory);
    }

    [Fact]
    public async Task RunAsyncDisconnectsAndFreesParametersWhenMappingFails()
    {
        var native = new FakeUsvfsNativeApi { FailNextMapping = true };
        var runtime = new UsvfsRuntime(native);
        var plan = new UsvfsMappingPlan(
            @"C:\game",
            @"C:\overwrite",
            [
                new UsvfsMappingOperation(
                    UsvfsMappingKind.DirectoryStatic,
                    @"C:\mod",
                    @"C:\game",
                    "mod",
                    1)
            ]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunAsync(
            plan,
            new UsvfsProcessLaunchRequest(@"C:\game\xrEngine.exe", null, @"C:\game"),
            new UsvfsRuntimeOptions("test-instance")));

        Assert.Contains("disconnect", native.Calls);
        Assert.Contains("free-parameters", native.Calls);
    }

    [Fact]
    public async Task CreateSessionRejectsConcurrentSessionAndAllowsNextAfterDispose()
    {
        var runtime = new UsvfsRuntime(new FakeUsvfsNativeApi());
        var plan = new UsvfsMappingPlan(@"C:\game", @"C:\overwrite", []);
        var options = new UsvfsRuntimeOptions("test-instance");
        var first = runtime.CreateSession(plan, options);

        var error = Assert.Throws<InvalidOperationException>(() => runtime.CreateSession(plan, options));
        Assert.Contains("уже запущен", error.Message);

        await first.DisposeAsync();
        await using var next = runtime.CreateSession(plan, options);
    }

    [Fact]
    public async Task CreateSessionDrainsDiagnosticMessagesToProfileLog()
    {
        var root = Path.Combine(Path.GetTempPath(), "StalkerModLauncherUsvfsLogTests", Guid.NewGuid().ToString("N"));
        try
        {
            var native = new FakeUsvfsNativeApi();
            native.LogMessages.Enqueue("hooked file: gamedata\\config\\system.ltx");
            var runtime = new UsvfsRuntime(native);
            var logPath = Path.Combine(root, "userdata", "logs", "usvfs.log");
            var plan = new UsvfsMappingPlan(@"C:\virtual", @"C:\overwrite", []);

            await using (runtime.CreateSession(
                             plan,
                             new UsvfsRuntimeOptions(
                                 "test-instance",
                                 LogToConsole: false,
                                 DiagnosticLogPath: logPath)))
            {
            }

            Assert.False(native.LogToConsole);
            Assert.Contains("hooked file", await File.ReadAllTextAsync(logPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CreateSessionRotatesBufferedUtf8MessagesAtByteLimit()
    {
        var root = Path.Combine(Path.GetTempPath(), "StalkerModLauncherUsvfsLogTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var logPath = Path.Combine(root, "usvfs.log");
            var prefix = new string('x', 2 * 1024 * 1024 - 6);
            File.WriteAllText(logPath, prefix, new UTF8Encoding(false));
            var native = new FakeUsvfsNativeApi();
            native.LogMessages.Enqueue("я");
            native.LogMessages.Enqueue("🙂");
            native.LogMessages.Enqueue("tail");

            await using (new UsvfsRuntime(native).CreateSession(
                             new UsvfsMappingPlan(@"C:\virtual", @"C:\overwrite", []),
                             new UsvfsRuntimeOptions("test-instance", DiagnosticLogPath: logPath)))
            {
            }

            Assert.Equal(prefix + "я" + Environment.NewLine, await File.ReadAllTextAsync(Path.Combine(root, "usvfs.old.log")));
            Assert.Equal("🙂" + Environment.NewLine + "tail" + Environment.NewLine, await File.ReadAllTextAsync(logPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CreateSessionFlushesDiagnosticBatchBeforeSessionEnds()
    {
        var root = Path.Combine(Path.GetTempPath(), "StalkerModLauncherUsvfsLogTests", Guid.NewGuid().ToString("N"));
        try
        {
            var native = new FakeUsvfsNativeApi();
            var logPath = Path.Combine(root, "usvfs.log");
            await using (new UsvfsRuntime(native).CreateSession(
                             new UsvfsMappingPlan(@"C:\virtual", @"C:\overwrite", []),
                             new UsvfsRuntimeOptions("test-instance", DiagnosticLogPath: logPath)))
            {
                native.LogMessages.Enqueue("live diagnostic");
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    if (!File.Exists(logPath))
                    {
                        return false;
                    }

                    using var reader = new StreamReader(new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                    return reader.ReadToEnd().Contains("live diagnostic", StringComparison.Ordinal);
                }, TimeSpan.FromSeconds(5)));
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task LogCollectorBacksOffWhileIdleAndDrainsBurstAndShutdownTail()
    {
        var root = Path.Combine(Path.GetTempPath(), "StalkerModLauncherUsvfsLogTests", Guid.NewGuid().ToString("N"));
        try
        {
            var native = new FakeUsvfsNativeApi();
            var logPath = Path.Combine(root, "usvfs.log");
            using var collector = new UsvfsLogCollector(native, logPath);
            Assert.True(SpinWait.SpinUntil(() => native.LogPollCount > 0, TimeSpan.FromSeconds(5)));
            var initialPollCount = native.LogPollCount;
            var idleWatch = Stopwatch.StartNew();
            await Task.Delay(750);
            Assert.InRange(native.LogPollCount - initialPollCount, 1, 6 + (int)(idleWatch.ElapsedMilliseconds / 100));

            var messages = Enumerable.Range(0, 20000).Select(index => $"message-{index}").ToArray();
            foreach (var message in messages)
            {
                native.LogMessages.Enqueue(message);
            }

            Assert.True(SpinWait.SpinUntil(() => native.LogMessages.IsEmpty, TimeSpan.FromSeconds(5)));
            await Task.Delay(300);
            native.LogMessages.Enqueue("shutdown tail");
            collector.Dispose();

            Assert.Equal(messages.Append("shutdown tail"), await File.ReadAllLinesAsync(logPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void X86HostProcessListIgnoresInvalidEntries()
    {
        var path = Path.Combine(Path.GetTempPath(), $"stalker-usvfs-pids-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllLines(path, ["123", "invalid", "0", "456", "123"]);

            Assert.Equal([123, 456], X86UsvfsHostRuntime.ReadProcessIds(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task EarlyDisposeCancelsAndAwaitsWaitTaskBeforeDisconnectingAndDrainingDisconnectLogs()
    {
        var root = Path.Combine(Path.GetTempPath(), "StalkerModLauncherUsvfsLogTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var logPath = Path.Combine(root, "usvfs.log");
            var native = new FakeUsvfsNativeApi
            {
                DisconnectLogMessage = "vfs disconnected tail",
                BlockWaitUntilCancelled = true
            };
            var runtime = new UsvfsRuntime(native);
            var session = runtime.CreateSession(
                new UsvfsMappingPlan(@"C:\virtual", @"C:\overwrite", []),
                new UsvfsRuntimeOptions("test-instance", DiagnosticLogPath: logPath));

            using var process = session.StartProcess(new UsvfsProcessLaunchRequest(@"C:\game\xrEngine.exe", null, @"C:\game"));
            await session.DisposeAsync();

            var waitCanceledIndex = native.Calls.IndexOf("wait-canceled");
            var disconnectIndex = native.Calls.IndexOf("disconnect");
            var drainAfterDisconnectIndex = native.Calls.IndexOf("drain-after-disconnect");
            Assert.True(waitCanceledIndex >= 0);
            Assert.True(disconnectIndex > waitCanceledIndex);
            Assert.True(drainAfterDisconnectIndex > disconnectIndex);
            Assert.True(native.LogMessages.IsEmpty);
            Assert.Contains("vfs disconnected tail", await File.ReadAllTextAsync(logPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ElevationRequiredErrorDisconnectsLocalVfsAndUsesElevatedRunner()
    {
        var native = new FakeUsvfsNativeApi { ElevationRequiredOnStart = true };
        var callsAtElevatedStart = Array.Empty<string>();
        using var child = Process.Start(new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec")!,
            Arguments = "/c exit 42",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        await child.WaitForExitAsync();

        var runtime = new UsvfsRuntime(
            native,
            allowElevationFallback: true,
            elevatedRunner: (_, _, _, _) =>
            {
                callsAtElevatedStart = native.Calls.ToArray();
                return new ElevatedUsvfsProcessHandle(child, Task.FromResult(42), ProcessListPath: null, ConfigPath: null);
            });

        await using var session = runtime.CreateSession(
            new UsvfsMappingPlan(@"C:\game", @"C:\overwrite", []),
            new UsvfsRuntimeOptions("test-instance"));
        var started = session.StartProcess(new UsvfsProcessLaunchRequest(@"C:\game\xrEngine.exe", null, @"C:\game"));

        Assert.Same(child, started);
        Assert.Contains("disconnect", callsAtElevatedStart);
        Assert.Equal(42, await session.GetExitCodeAsync());
        await session.DisposeAsync();
        Assert.Equal(1, native.Calls.Count(c => c == "disconnect"));
    }

    [Fact]
    public void ReadVfsProcessIdsWithRetryHandlesGrowingProcessCount()
    {
        var probeCall = 0;
        var ids = OfficialUsvfsNativeApi.ReadVfsProcessIdsWithRetry(
            (ref nuint count, IntPtr _) =>
            {
                probeCall++;
                count = probeCall == 1 ? (nuint)1 : (nuint)12;
                return true;
            },
            (capacity, buffer) =>
            {
                if (probeCall == 1)
                {
                    return (false, (nuint)12, 122);
                }

                System.Runtime.InteropServices.Marshal.WriteInt32(buffer, 0, 1001);
                System.Runtime.InteropServices.Marshal.WriteInt32(buffer, sizeof(uint), 1002);
                return (true, (nuint)2, 0);
            });

        Assert.Equal(2, probeCall);
        Assert.Equal([1001, 1002], ids);
    }

    [Fact]
    public async Task LogCollectorSurvivesLockedLogRotationAndContinuesCollecting()
    {
        var root = Path.Combine(Path.GetTempPath(), "StalkerModLauncherUsvfsLogTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var logPath = Path.Combine(root, "usvfs.log");
            var oldLogPath = Path.Combine(root, "usvfs.old.log");
            File.WriteAllText(logPath, new string('a', 2 * 1024 * 1024 - 16), new UTF8Encoding(false));
            using var lockStream = new FileStream(oldLogPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

            var native = new FakeUsvfsNativeApi();
            using var collector = new UsvfsLogCollector(native, logPath);
            native.LogMessages.Enqueue(new string('b', 32));
            native.LogMessages.Enqueue("after-locked-rotation");

            Assert.True(SpinWait.SpinUntil(() => native.LogMessages.IsEmpty, TimeSpan.FromSeconds(5)));
            await Task.Delay(100);
            collector.Dispose();

            using var reader = new StreamReader(new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            Assert.Contains("after-locked-rotation", reader.ReadToEnd());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void X86HostWriteConfigurationIncludesDebugAndConsoleFlagsAndTryReadHostError()
    {
        var root = Path.Combine(Path.GetTempPath(), $"stalker-usvfs-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var configPath = Path.Combine(root, "session.bin");
            var plan = new UsvfsMappingPlan(
                @"C:\game",
                @"C:\overwrite",
                [new UsvfsMappingOperation(UsvfsMappingKind.DirectoryStatic, @"C:\mod", @"C:\game", "mod", 1)]);
            X86UsvfsHostRuntime.Session.WriteConfiguration(
                configPath,
                plan,
                new UsvfsProcessLaunchRequest(@"C:\game\xr_3da.exe", "-dbg", @"C:\game") { StartFromVirtualPath = true },
                new UsvfsRuntimeOptions("test-inst", DebugMode: true, LogToConsole: true, DiagnosticLogPath: null));

            using (var reader = new BinaryReader(File.OpenRead(configPath), Encoding.UTF8))
            {
                Assert.Equal(0x35534656u, reader.ReadUInt32());
                Assert.Equal("test-inst", ReadUtf8String(reader));
                Assert.Equal(@"C:\game\xr_3da.exe", ReadUtf8String(reader));
                Assert.Equal("-dbg", ReadUtf8String(reader));
                Assert.Equal(@"C:\game", ReadUtf8String(reader));
                Assert.Equal(string.Empty, ReadUtf8String(reader));
                Assert.Equal(1, reader.ReadByte());
                Assert.Equal(1, reader.ReadByte());
                Assert.Equal(1u, reader.ReadUInt32());
            }

            var errorPath = configPath + ".error";
            File.WriteAllText(errorPath, "USVFS x86 host mapping failed\n");
            Assert.Equal("USVFS x86 host mapping failed", X86UsvfsHostRuntime.Session.TryReadHostError(errorPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        static string ReadUtf8String(BinaryReader reader)
        {
            var len = reader.ReadUInt32();
            return Encoding.UTF8.GetString(reader.ReadBytes(checked((int)len)));
        }
    }

    private sealed class FakeUsvfsNativeApi : IUsvfsNativeApi
    {
        private static readonly IntPtr Parameters = new(42);
        private int _logPollCount;
        private bool _disconnected;

        public List<string> Calls { get; } = [];
        public List<MappingCall> Mappings { get; } = [];
        public bool FailNextMapping { get; init; }
        public bool ElevationRequiredOnStart { get; init; }
        public bool BlockWaitUntilCancelled { get; init; }
        public string? DisconnectLogMessage { get; init; }
        public Process? StartedProcess { get; init; }
        public string? CommandLine { get; private set; }
        public string? WorkingDirectory { get; private set; }
        public bool? LogToConsole { get; private set; }
        public bool? DebugMode { get; private set; }
        public UsvfsLogLevel? LogLevel { get; private set; }
        public ConcurrentQueue<string> LogMessages { get; } = new();
        public int LogPollCount => Volatile.Read(ref _logPollCount);

        public IntPtr CreateParameters()
        {
            Calls.Add("create-parameters");
            return Parameters;
        }

        public void FreeParameters(IntPtr parameters)
        {
            Assert.Equal(Parameters, parameters);
            Calls.Add("free-parameters");
        }

        public void SetInstanceName(IntPtr parameters, string name)
        {
            Assert.Equal("test-instance", name);
            Calls.Add("set-instance");
        }

        public void SetDebugMode(IntPtr parameters, bool debugMode)
        {
            DebugMode = debugMode;
            Calls.Add("set-debug");
        }

        public void SetLogLevel(IntPtr parameters, UsvfsLogLevel level)
        {
            LogLevel = level;
            Calls.Add("set-log-level");
        }
        public void SetCrashDumpType(IntPtr parameters, UsvfsCrashDumpType type) => Calls.Add("set-dump-type");
        public void SetCrashDumpPath(IntPtr parameters, string path) => Calls.Add("set-dump-path");
        public void InitLogging(bool toLocal)
        {
            LogToConsole = toLocal;
            Calls.Add("init-logging");
        }

        public bool CreateVfs(IntPtr parameters)
        {
            Calls.Add("create-vfs");
            return true;
        }

        public void DisconnectVfs()
        {
            _disconnected = true;
            Calls.Add("disconnect");
            if (!string.IsNullOrEmpty(DisconnectLogMessage))
            {
                LogMessages.Enqueue(DisconnectLogMessage);
            }
        }

        public void ClearVirtualMappings() => Calls.Add("clear-mappings");
        public IReadOnlyList<int> GetVfsProcessIds() => [];
        public bool TryGetLogMessage(out string message)
        {
            Interlocked.Increment(ref _logPollCount);
            if (!LogMessages.TryDequeue(out message!))
            {
                return false;
            }

            if (_disconnected && !Calls.Contains("drain-after-disconnect"))
            {
                Calls.Add("drain-after-disconnect");
            }

            return true;
        }

        public bool LinkDirectoryStatic(string sourcePath, string destinationPath, UsvfsLinkOptions flags)
        {
            Mappings.Add(new MappingCall("dir", sourcePath, destinationPath, InferSourceName(sourcePath), flags));
            return !FailNextMapping;
        }

        public bool LinkFile(string sourcePath, string destinationPath, UsvfsLinkOptions flags)
        {
            Mappings.Add(new MappingCall("file", sourcePath, destinationPath, InferSourceName(sourcePath), flags));
            return !FailNextMapping;
        }

        public Task<UsvfsProcessHandle> CreateProcessHookedAsync(
            string executablePath,
            string commandLine,
            string workingDirectory,
            CancellationToken cancellationToken = default)
        {
            if (ElevationRequiredOnStart)
            {
                throw new System.ComponentModel.Win32Exception(OfficialUsvfsNativeApi.ErrorElevationRequired);
            }

            CommandLine = commandLine;
            WorkingDirectory = workingDirectory;
            Calls.Add("create-process-hooked");
            var exitTask = BlockWaitUntilCancelled
                ? Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        Calls.Add("wait-canceled");
                    }

                    return 0;
                })
                : Task.FromResult(0);
            return Task.FromResult(new UsvfsProcessHandle(StartedProcess ?? Process.GetCurrentProcess(), exitTask));
        }

        private static string InferSourceName(string sourcePath)
        {
            if (sourcePath.EndsWith("game", StringComparison.OrdinalIgnoreCase))
            {
                return "base";
            }

            if (sourcePath.EndsWith("mod", StringComparison.OrdinalIgnoreCase))
            {
                return "patch";
            }

            if (sourcePath.EndsWith("localization.ltx", StringComparison.OrdinalIgnoreCase))
            {
                return "profile writable files";
            }

            return "profile overwrite";
        }
    }

    private sealed record MappingCall(
        string Kind,
        string SourcePath,
        string DestinationPath,
        string SourceName,
        UsvfsLinkOptions Flags);
}

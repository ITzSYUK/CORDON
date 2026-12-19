using System.Diagnostics;
using DiscordRPC;
using StalkerModLauncher.Models;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class GameSessionTrackerTests
{
    [Theory]
    [InlineData(LaunchBackendKind.LinkedWorkspace)]
    [InlineData(LaunchBackendKind.Standalone)]
    public async Task DirectProfileStaysActiveAfterLauncherExits(LaunchBackendKind backend)
    {
        var fixture = Directory.CreateTempSubdirectory("CordonGameSession-").FullName;
        var game = Path.Combine(fixture, "game");
        var executable = Path.Combine(game, "launcher.exe");
        ProfileLaunchHandle? launch = null;
        try
        {
            Directory.CreateDirectory(game);
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), executable);
            File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true | false | appdata");
            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var profile = new ModProfile
            {
                GameInstallPath = game,
                ExecutableRelativePath = "launcher.exe",
                IsStandalone = backend == LaunchBackendKind.Standalone,
                LaunchBackendKind = backend,
                LaunchArguments = $"/d /c start \"\" /b /d \"{Environment.SystemDirectory}\" \"{powershell}\" -NoProfile -Command \"Start-Sleep -Seconds 30\""
            };
            if (profile.IsStandalone)
                profile.Mods.Add(new ModEntry { SourcePath = game });

            var paths = new AppPaths(Path.Combine(fixture, "config"), Path.Combine(fixture, "workspaces"), false);
            var builder = new WorkspaceBuilder(paths);
            var launcher = new ProfileLauncher(
                [new LinkedWorkspaceLaunchBackend(builder), new StandaloneLaunchBackend()],
                profileManager: new ProfileManager(paths, builder));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            launch = await launcher.LaunchAsync(game, profile, new Progress<string>(), cancellationToken: timeout.Token);
            await launch.Process.WaitForExitAsync(timeout.Token);
            var rootId = launch.ProcessId;

            using var tracker = new GameSessionTracker();
            var session = tracker.TrackAsync(launch.Process, "Fixture", false, launch.Completion);
            Assert.False(session.IsCompleted);
            var active = launch.GetActiveProcessIds();
            Assert.NotEmpty(active);
            Assert.DoesNotContain(rootId, active);
            using var child = Process.GetProcessById(active[0]);
            Assert.True(launch.TryTerminate());
            Assert.Equal(1, (await session.WaitAsync(timeout.Token)).ExitCode);
            await child.WaitForExitAsync(timeout.Token);
            Assert.Empty(launch.GetActiveProcessIds());
        }
        finally
        {
            launch?.TryTerminate();
            if (launch?.Completion is { } completion)
                await completion.WaitAsync(TimeSpan.FromSeconds(5));
            launch?.Process.Dispose();
            Directory.Delete(fixture, recursive: true);
        }
    }

    [Fact]
    public async Task DirectProfileReturnsNonZeroExitCodeWhenChildCrashesBehindWrapper()
    {
        var fixture = Directory.CreateTempSubdirectory("CordonChildCrash-").FullName;
        var game = Path.Combine(fixture, "game");
        var executable = Path.Combine(game, "launcher.exe");
        ProfileLaunchHandle? launch = null;
        try
        {
            Directory.CreateDirectory(game);
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            File.Copy(cmd, executable);
            File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true | false | appdata");
            var profile = new ModProfile
            {
                GameInstallPath = game,
                ExecutableRelativePath = "launcher.exe",
                IsStandalone = true,
                LaunchBackendKind = LaunchBackendKind.Standalone,
                LaunchArguments = $"/d /c start \"\" /b /d \"{Environment.SystemDirectory}\" \"{cmd}\" /d /c \"ping -n 2 127.0.0.1 >nul & exit 23\""
            };
            profile.Mods.Add(new ModEntry { SourcePath = game });

            var paths = new AppPaths(Path.Combine(fixture, "config"), Path.Combine(fixture, "workspaces"), false);
            var builder = new WorkspaceBuilder(paths);
            var launcher = new ProfileLauncher(
                [new StandaloneLaunchBackend()],
                profileManager: new ProfileManager(paths, builder));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            launch = await launcher.LaunchAsync(game, profile, new Progress<string>(), cancellationToken: timeout.Token);

            using var tracker = new GameSessionTracker();
            var result = await tracker.TrackAsync(launch.Process, "CrashFixture", false, launch.Completion).WaitAsync(timeout.Token);

            Assert.Equal(23, result.ExitCode);
        }
        finally
        {
            launch?.TryTerminate();
            if (launch?.Completion is { } completion)
                await completion.WaitAsync(TimeSpan.FromSeconds(5));
            Directory.Delete(fixture, recursive: true);
        }
    }

    [Fact]
    public async Task ElevatedHelperUsesNamedJobAndReturnsGameExitCode()
    {
        var name = $@"Local\CORDON-Game-{Guid.NewGuid():N}";
        using var owner = WindowsGameJob.Create(name);
        var startInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "CORDON.exe"))
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory
        };
        startInfo.ArgumentList.Add(ProcessLauncher.ElevatedLaunchArgument);
        startInfo.ArgumentList.Add(name);
        startInfo.ArgumentList.Add(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        startInfo.ArgumentList.Add("/d /c exit 23");
        startInfo.ArgumentList.Add(Environment.SystemDirectory);
        using var helper = Process.Start(startInfo)!;
        try
        {
            await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(23, helper.ExitCode);
        }
        finally
        {
            if (!helper.HasExited) helper.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void CreateResultRecordsSessionsAtLeastFiveSecondsLong()
    {
        var started = new DateTime(2026, 6, 7, 10, 0, 0, DateTimeKind.Utc);

        var result = GameSessionTracker.CreateResult(started, started.AddSeconds(5), 7);

        Assert.True(result.ShouldRecord);
        Assert.Equal(TimeSpan.FromSeconds(5), result.Duration);
        Assert.Equal(7, result.ExitCode);
        Assert.Equal(started, result.StartedAtUtc);
    }

    [Fact]
    public void CreateResultIgnoresVeryShortSessions()
    {
        var started = new DateTime(2026, 6, 7, 10, 0, 0, DateTimeKind.Utc);

        var result = GameSessionTracker.CreateResult(started, started.AddSeconds(4));

        Assert.False(result.ShouldRecord);
    }

    [Fact]
    public void CreateResultClampsNegativeDuration()
    {
        var started = new DateTime(2026, 6, 7, 10, 0, 0, DateTimeKind.Utc);

        var result = GameSessionTracker.CreateResult(started, started.AddSeconds(-1));

        Assert.Equal(TimeSpan.Zero, result.Duration);
        Assert.False(result.ShouldRecord);
    }

    [Fact]
    public async Task DiagnosticCallbackDuringTrackDoesNotDeadlockWithParallelDispose()
    {
        using var diagnosticEntered = new ManualResetEventSlim(false);
        using var disposeCompleted = new ManualResetEventSlim(false);
        string? reportedDiagnostic = null;

        var tracker = new GameSessionTracker((clientId, diagnostic) =>
            new DiscordPresenceService(clientId, diagnostic, _ => new FailingSetPresenceClient()));
        tracker.ConfigureDiscord("client-id", message =>
        {
            reportedDiagnostic = message;
            diagnosticEntered.Set();
            Assert.True(disposeCompleted.Wait(TimeSpan.FromSeconds(5)));
        });

        using var process = Process.GetCurrentProcess();
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var trackTask = Task.Run(() => tracker.TrackAsync(process, "Profile", publishDiscordStatus: true, completion.Task));

        Assert.True(diagnosticEntered.Wait(TimeSpan.FromSeconds(5)));
        var disposeTask = Task.Run(() =>
        {
            tracker.Dispose();
            disposeCompleted.Set();
        });

        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        completion.SetResult(0);
        await trackTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(string.IsNullOrWhiteSpace(reportedDiagnostic));
    }

    [Fact]
    public void DiscordPresenceServiceDisposePreventsFurtherClientCallsAndIsIdempotent()
    {
        var client = new RecordingDiscordClient();
        var service = new DiscordPresenceService("client-id", null, _ => client);

        service.Initialize();
        service.SetPlaying("Zone");
        service.Dispose();
        service.Dispose();
        service.Initialize();
        service.SetPlaying("AfterDispose");
        service.Clear();

        Assert.Equal(1, client.InitializeCalls);
        Assert.Equal(1, client.SetPresenceCalls);
        Assert.Equal(1, client.ClearCalls);
        Assert.Equal(1, client.DisposeCalls);
    }

    private sealed class FailingSetPresenceClient : IDiscordRpcClient
    {
        public bool IsInitialized { get; private set; }
        public bool Initialize()
        {
            IsInitialized = true;
            return true;
        }

        public void SetPresence(RichPresence presence) => throw new InvalidOperationException("IPC pipe failure");
        public void ClearPresence() { }
        public void Dispose() => IsInitialized = false;
    }

    private sealed class RecordingDiscordClient : IDiscordRpcClient
    {
        public int InitializeCalls { get; private set; }
        public int SetPresenceCalls { get; private set; }
        public int ClearCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public bool IsInitialized { get; private set; }

        public bool Initialize()
        {
            InitializeCalls++;
            IsInitialized = true;
            return true;
        }

        public void SetPresence(RichPresence presence) => SetPresenceCalls++;
        public void ClearPresence() => ClearCalls++;
        public void Dispose()
        {
            DisposeCalls++;
            IsInitialized = false;
        }
    }
}

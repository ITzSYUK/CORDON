using System.Diagnostics;
using StalkerModLauncher.Models;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class LaunchCoordinatorTests
{
    [Fact]
    public async Task StartAsyncLaunchesProfileAndStartsSessionTracking()
    {
        using var process = Process.GetCurrentProcess();
        var launcher = new FakeProfileLauncher(process);
        var tracker = new FakeSessionTracker();
        using var coordinator = new LaunchCoordinator(launcher, tracker);
        var profile = new ModProfile { Name = "Test profile" };

        var session = await coordinator.StartAsync("game path", profile, new Progress<string>());
        var result = await session.Completion;

        Assert.Equal(process.Id, session.ProcessId);
        Assert.Equal("game path", launcher.GamePath);
        Assert.Same(profile, launcher.Profile);
        Assert.Same(process, tracker.Process);
        Assert.Equal("Test profile", tracker.ProfileName);
        Assert.True(tracker.PublishDiscordStatus);
        Assert.Equal(TimeSpan.FromMinutes(2), result.Duration);
    }

    [Fact]
    public void ConfigureDiscordAndDisposeAreDelegatedToTracker()
    {
        using var process = Process.GetCurrentProcess();
        var tracker = new FakeSessionTracker();
        var coordinator = new LaunchCoordinator(new FakeProfileLauncher(process), tracker);

        coordinator.ConfigureDiscord("client-id");
        coordinator.Dispose();

        Assert.Equal("client-id", tracker.DiscordClientId);
        Assert.True(tracker.IsDisposed);
    }

    [Fact]
    public async Task StartAsyncDoesNotPublishDiscordStatusWhenProfileDisablesIt()
    {
        using var process = Process.GetCurrentProcess();
        var tracker = new FakeSessionTracker();
        using var coordinator = new LaunchCoordinator(new FakeProfileLauncher(process), tracker);
        var profile = new ModProfile { Name = "Local only", IsDiscordStatusEnabled = false };

        var session = await coordinator.StartAsync("game path", profile, new Progress<string>());
        await session.Completion;

        Assert.False(tracker.PublishDiscordStatus);
    }

    [Fact]
    public async Task StartAsyncReadsProcessIdBeforeImmediateTrackCompletionDisposesProcess()
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var completedProcess = Process.Start(startInfo)!;
        await completedProcess.WaitForExitAsync();

        var launcher = new FakeProfileLauncher(completedProcess, Task.FromResult(0));
        using var realTracker = new GameSessionTracker();
        using var coordinator = new LaunchCoordinator(
            launcher,
            realTracker,
            new GameLaunchReadinessMonitor(TimeSpan.FromSeconds(2)));
        var profile = new ModProfile { Name = "Immediate exit", IsDiscordStatusEnabled = false };

        var session = await coordinator.StartAsync("game path", profile, new Progress<string>());
        var readiness = await session.Readiness;
        var completion = await session.Completion;

        Assert.True(session.ProcessId > 0);
        Assert.Equal(GameLaunchReadinessStatus.ExitedBeforeReady, readiness.Status);
        Assert.Equal(0, completion.ExitCode);
    }

    private sealed class FakeProfileLauncher(Process process, Task<int>? completion = null) : IProfileLauncher
    {
        public string? GamePath { get; private set; }
        public ModProfile? Profile { get; private set; }

        public Task<ProfileLaunchHandle> LaunchAsync(
            string gamePath,
            ModProfile profile,
            IProgress<string> progress,
            string? savedGamePath = null,
            CancellationToken cancellationToken = default)
        {
            GamePath = gamePath;
            Profile = profile;
            return Task.FromResult(new ProfileLaunchHandle(process, completion));
        }
    }

    private sealed class FakeSessionTracker : IGameSessionTracker
    {
        public Process? Process { get; private set; }
        public string? ProfileName { get; private set; }
        public string? DiscordClientId { get; private set; }
        public bool IsDisposed { get; private set; }

        public void ConfigureDiscord(string clientId, Action<string>? diagnostic = null)
        {
            DiscordClientId = clientId;
        }

        public bool PublishDiscordStatus { get; private set; }

        public Task<GameSessionResult> TrackAsync(
            Process process,
            string profileName,
            bool publishDiscordStatus,
            Task<int>? sessionCompletion = null)
        {
            Process = process;
            ProfileName = profileName;
            PublishDiscordStatus = publishDiscordStatus;
            return Task.FromResult(new GameSessionResult(TimeSpan.FromMinutes(2), true));
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }
}

using System.Diagnostics;
using StalkerModLauncher.Models;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class GameLaunchReadinessMonitorTests
{
    [Fact]
    public void EvaluateReadySignalAcceptsMainWindow()
    {
        var signal = GameLaunchReadinessMonitor.EvaluateReadySignal(
            [new GameProcessReadinessState(true, 4 * 1024 * 1024)],
            null);

        Assert.Contains("окно", signal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EvaluateReadySignalRejectsSmallProcessWithoutWindowOrLog()
    {
        var signal = GameLaunchReadinessMonitor.EvaluateReadySignal(
            [new GameProcessReadinessState(false, 4 * 1024 * 1024)],
            null);

        Assert.Null(signal);
    }

    [Fact]
    public void EvaluateReadySignalAcceptsFreshGameLog()
    {
        var signal = GameLaunchReadinessMonitor.EvaluateReadySignal([], @"C:\profile\logs\xray.log");

        Assert.Contains("xray.log", signal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MonitorAsyncReturnsExitedBeforeReadyWhenProcessCrashedWithFreshLog()
    {
        var root = Directory.CreateTempSubdirectory("CordonReadinessCrash-").FullName;
        try
        {
            var game = Path.Combine(root, "game");
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(game);
            Directory.CreateDirectory(Path.Combine(workspace, "userdata", "logs"));
            File.WriteAllText(
                Path.Combine(workspace, "userdata", "logs", "xray_crash.log"),
                "fatal error");

            var profile = new ModProfile
            {
                GameInstallPath = game,
                WorkspacePath = workspace
            };
            using var process = Process.GetCurrentProcess();
            var handle = new ProfileLaunchHandle(process, completion: Task.FromResult(1));
            var monitor = new GameLaunchReadinessMonitor(TimeSpan.FromSeconds(2));

            var result = await monitor.MonitorAsync(handle, profile, DateTime.UtcNow.AddMinutes(-1));

            Assert.Equal(GameLaunchReadinessStatus.ExitedBeforeReady, result.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

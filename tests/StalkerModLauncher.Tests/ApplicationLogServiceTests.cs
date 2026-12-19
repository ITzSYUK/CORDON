using StalkerModLauncher.Models;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class ApplicationLogServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "StalkerModLauncherTests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task WriteAppendsFileEntryAndReturnsDisplayEntry()
    {
        using var service = new ApplicationLogService(new AppPaths(_root, Path.Combine(_root, "workspaces"), false));
        var timestamp = new DateTime(2026, 6, 8, 12, 34, 56);

        var display = service.Write("Test message", timestamp);
        await service.FlushAsync();

        Assert.Equal("[12:34:56] Test message", display);
        Assert.Contains("[2026-06-08 12:34:56] Test message", File.ReadAllText(Path.Combine(_root, "launcher.log")));
    }

    [Fact]
    public async Task WriteRotatesLargeFile()
    {
        Directory.CreateDirectory(_root);
        var logPath = Path.Combine(_root, "launcher.log");
        File.WriteAllBytes(logPath, new byte[1024 * 1024]);
        using var service = new ApplicationLogService(new AppPaths(_root, Path.Combine(_root, "workspaces"), false));

        service.Write("After rotation", new DateTime(2026, 6, 8, 12, 35, 0));
        await service.FlushAsync();

        Assert.True(File.Exists(Path.Combine(_root, "launcher.old.log")));
        Assert.Contains("After rotation", File.ReadAllText(logPath));
        Assert.True(new FileInfo(logPath).Length < 1024 * 1024);
    }

    [Fact]
    public async Task WritePreservesEntryWhenRotationTargetIsLocked()
    {
        Directory.CreateDirectory(_root);
        var logPath = Path.Combine(_root, "launcher.log");
        var previousLogPath = Path.Combine(_root, "launcher.old.log");
        File.WriteAllBytes(logPath, new byte[1024 * 1024]);
        File.WriteAllText(previousLogPath, "locked old log");
        using var lockedPrevious = new FileStream(previousLogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var service = new ApplicationLogService(new AppPaths(_root, Path.Combine(_root, "workspaces"), false));

        service.Write("Preserved when rotation fails", new DateTime(2026, 6, 8, 12, 36, 0));
        await service.FlushAsync();

        Assert.Contains("Preserved when rotation fails", File.ReadAllText(logPath));
    }

    [Fact]
    public async Task ErrorsOnlyLevelSkipsOrdinaryFileEntriesButKeepsErrors()
    {
        using var service = new ApplicationLogService(new AppPaths(_root, Path.Combine(_root, "workspaces"), false))
        {
            Level = LauncherLogLevel.ErrorsOnly
        };

        service.Write("Ordinary message", messageLevel: LauncherLogLevel.Standard);
        service.Write("Failure message", messageLevel: LauncherLogLevel.ErrorsOnly);
        await service.FlushAsync();

        var log = File.ReadAllText(Path.Combine(_root, "launcher.log"));
        Assert.DoesNotContain("Ordinary message", log);
        Assert.Contains("Failure message", log);
    }

    [Fact]
    public async Task ErrorsOnlyLevelDoesNotInferSeverityFromMessageText()
    {
        using var service = new ApplicationLogService(new AppPaths(_root, Path.Combine(_root, "workspaces"), false))
        {
            Level = LauncherLogLevel.ErrorsOnly
        };

        service.Write("Launcher UI startup failed: test");
        await service.FlushAsync();

        Assert.False(File.Exists(Path.Combine(_root, "launcher.log")));
    }

    [Fact]
    public async Task DetailedLevelWritesEveryExplicitSeverity()
    {
        using var service = new ApplicationLogService(new AppPaths(_root, Path.Combine(_root, "workspaces"), false))
        {
            Level = LauncherLogLevel.Detailed
        };

        service.Write("Error", messageLevel: LauncherLogLevel.ErrorsOnly);
        service.Write("Standard", messageLevel: LauncherLogLevel.Standard);
        service.Write("Detailed", messageLevel: LauncherLogLevel.Detailed);
        await service.FlushAsync();

        var log = File.ReadAllText(Path.Combine(_root, "launcher.log"));
        Assert.Contains("Error", log);
        Assert.Contains("Standard", log);
        Assert.Contains("Detailed", log);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

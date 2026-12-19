using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class SingleInstanceGuardTests
{
    [Fact]
    public void SecondGuardWithSameNameIsNotPrimary()
    {
        var name = $"StalkerModLauncherTests-{Guid.NewGuid():N}";
        using var first = new SingleInstanceGuard(name);
        using var second = new SingleInstanceGuard(name);

        Assert.True(first.IsPrimaryInstance);
        Assert.False(second.IsPrimaryInstance);
    }

    [Fact]
    public void GuardCanBeReacquiredAfterDispose()
    {
        var name = $"StalkerModLauncherTests-{Guid.NewGuid():N}";
        using (var first = new SingleInstanceGuard(name))
        {
            Assert.True(first.IsPrimaryInstance);
        }

        using var second = new SingleInstanceGuard(name);
        Assert.True(second.IsPrimaryInstance);
    }

    [Fact]
    public async Task GuardCanBeDisposedFromDifferentThreadWithoutThrowing()
    {
        var name = $"StalkerModLauncherTests-{Guid.NewGuid():N}";
        var guard = new SingleInstanceGuard(name);
        Assert.True(guard.IsPrimaryInstance);

        await Task.Run(guard.Dispose);

        using var reacquired = new SingleInstanceGuard(name);
        Assert.True(reacquired.IsPrimaryInstance);
    }

    [Fact]
    public void GuardRecoversAbandonedMutexAsPrimary()
    {
        var name = $"StalkerModLauncherTests-{Guid.NewGuid():N}";
        var mutexName = $"Local\\{name}";
        using var keeperHandle = new Mutex(initiallyOwned: false, mutexName);
        var thread = new Thread(() =>
        {
            using var abandonedMutex = new Mutex(initiallyOwned: false, mutexName);
            Assert.True(abandonedMutex.WaitOne(0));
            // Exit thread without calling ReleaseMutex() while keeperHandle keeps kernel mutex alive.
        });
        thread.Start();
        thread.Join();

        using var guard = new SingleInstanceGuard(name);
        Assert.True(guard.IsPrimaryInstance);
    }
}

using StalkerModLauncher.Infrastructure;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class DebouncedAsyncActionTests
{
    [Fact]
    public async Task ScheduleCollapsesRapidCallsIntoSingleAction()
    {
        var executionCount = 0;
        var executed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var action = new DebouncedAsyncAction(
            () =>
            {
                Interlocked.Increment(ref executionCount);
                executed.TrySetResult();
                return Task.CompletedTask;
            },
            TimeSpan.FromMilliseconds(40));

        action.Schedule();
        action.Schedule();
        action.Schedule();
        await executed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        Assert.Equal(1, executionCount);
    }

    [Fact]
    public async Task CancelPreventsPendingAction()
    {
        var executionCount = 0;
        using var action = new DebouncedAsyncAction(
            () =>
            {
                Interlocked.Increment(ref executionCount);
                return Task.CompletedTask;
            },
            TimeSpan.FromMilliseconds(40));

        action.Schedule();
        action.Cancel();
        await Task.Delay(120);

        Assert.Equal(0, executionCount);
    }

    [Fact]
    public async Task ScheduleAfterDisposeDoesNotExecute()
    {
        var executionCount = 0;
        var action = new DebouncedAsyncAction(
            () =>
            {
                Interlocked.Increment(ref executionCount);
                return Task.CompletedTask;
            },
            TimeSpan.FromMilliseconds(20));

        action.Dispose();
        action.Schedule();
        await Task.Delay(80);

        Assert.Equal(0, executionCount);
    }

    [Fact]
    public async Task OverlappingSchedulesSerializeActionExecutionWithoutConcurrentRuns()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeExecutions = 0;
        var maxConcurrentExecutions = 0;
        var runNumber = 0;

        using var action = new DebouncedAsyncAction(
            async () =>
            {
                var currentActive = Interlocked.Increment(ref activeExecutions);
                maxConcurrentExecutions = Math.Max(maxConcurrentExecutions, currentActive);
                try
                {
                    var currentRun = Interlocked.Increment(ref runNumber);
                    if (currentRun == 1)
                    {
                        firstStarted.TrySetResult();
                        await releaseFirst.Task;
                    }
                    else
                    {
                        secondCompleted.TrySetResult();
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref activeExecutions);
                }
            },
            TimeSpan.FromMilliseconds(20));

        action.Schedule();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        action.Schedule();
        await Task.Delay(60);
        Assert.False(secondCompleted.Task.IsCompleted);

        releaseFirst.SetResult();
        await secondCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, maxConcurrentExecutions);
        Assert.Equal(2, runNumber);
    }

    [Fact]
    public async Task ActionExceptionIsReportedAndDoesNotBlockSubsequentSchedules()
    {
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = 0;

        using var action = new DebouncedAsyncAction(
            () =>
            {
                if (Interlocked.Increment(ref attempt) == 1)
                {
                    throw new InvalidOperationException("debounce failure");
                }

                recovered.TrySetResult();
                return Task.CompletedTask;
            },
            TimeSpan.FromMilliseconds(20),
            ex => reported.TrySetResult(ex));

        action.Schedule();
        var ex = await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<InvalidOperationException>(ex);

        action.Schedule();
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, attempt);
    }
}

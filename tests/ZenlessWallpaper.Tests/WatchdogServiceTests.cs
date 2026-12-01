using ZenlessWallpaper.Services;

namespace ZenlessWallpaper.Tests;

public sealed class WatchdogServiceTests
{
    [Fact]
    public async Task RunTickAsync_SkipsOverlappingTicksWhileInFlight_AndRecoversAfterCompletionOrException()
    {
        var invocations = 0;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shouldThrowOnNext = false;

        using var watchdog = new WatchdogService(async () =>
        {
            var count = Interlocked.Increment(ref invocations);
            if (count == 1)
            {
                firstEntered.TrySetResult();
                return await releaseFirst.Task;
            }

            if (shouldThrowOnNext)
            {
                shouldThrowOnNext = false;
                throw new InvalidOperationException("simulated transient watchdog failure");
            }

            return true;
        });

        var firstTick = watchdog.RunTickAsync();
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Overlapping ticks while the first tick is awaiting must be skipped immediately.
        var overlappedTick1 = watchdog.RunTickAsync();
        var overlappedTick2 = watchdog.RunTickAsync();
        await Task.WhenAll(overlappedTick1, overlappedTick2);

        Assert.Equal(1, Volatile.Read(ref invocations));

        releaseFirst.SetResult(false);
        await firstTick;

        // After the first tick completes, the next tick runs and even if it throws,
        // the single-flight gate resets cleanly for subsequent ticks.
        shouldThrowOnNext = true;
        await watchdog.RunTickAsync();
        Assert.Equal(2, Volatile.Read(ref invocations));

        await watchdog.RunTickAsync();
        Assert.Equal(3, Volatile.Read(ref invocations));

        watchdog.Dispose();
    }
}

using Microsoft.Extensions.Time.Testing;
using smodr.Services;

namespace smodr.Tests.Services;

/// <summary>
///     .NET timers stop while Windows sleeps (they run on unbiased interrupt time), but the wall clock keeps going.
///     A sleep timer whose deadline passed during system sleep must fire soon after resume, not after the
///     remaining awake time.
/// </summary>
[TestClass]
public sealed class PlaybackSleepTimerSuspendTests
{
    [TestMethod]
    public async Task DeadlinePassedDuringSystemSleepFiresSoonAfterResume()
    {
        var clock = new SuspendingClock(new DateTimeOffset(2026, 12, 15, 22, 0, 0, TimeSpan.Zero));
        using var timer = new PlaybackSleepTimer(clock);
        var fired = 0;
        var firedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        timer.Elapsed += (_, _) =>
        {
            Interlocked.Increment(ref fired);
            firedSignal.TrySetResult();
        };

        timer.Start(TimeSpan.FromMinutes(30));
        clock.Advance(TimeSpan.FromMinutes(5));
        clock.Sleep(TimeSpan.FromHours(1));

        var awakeAfterResume = await AdvanceUntilAsync(clock, firedSignal.Task, TimeSpan.FromMinutes(2));

        Assert.IsTrue(firedSignal.Task.IsCompleted,
            "The timer waited for 25 more awake minutes although its deadline passed during sleep.");
        Assert.IsLessThanOrEqualTo(TimeSpan.FromSeconds(15), awakeAfterResume);
        Assert.IsNull(timer.Remaining);
        await Task.Delay(50);
        Assert.AreEqual(1, Volatile.Read(ref fired));
    }

    [TestMethod]
    public async Task ShortSleepStillWaitsForTheRestOfTheDeadline()
    {
        var clock = new SuspendingClock(new DateTimeOffset(2026, 12, 15, 22, 0, 0, TimeSpan.Zero));
        using var timer = new PlaybackSleepTimer(clock);
        var firedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        timer.Elapsed += (_, _) => firedSignal.TrySetResult();

        timer.Start(TimeSpan.FromMinutes(30));
        clock.Advance(TimeSpan.FromMinutes(5));
        clock.Sleep(TimeSpan.FromMinutes(10));

        await AdvanceUntilAsync(clock, firedSignal.Task, TimeSpan.FromMinutes(14));
        Assert.IsFalse(firedSignal.Task.IsCompleted, "Fired before the wall-clock deadline.");
        Assert.IsTrue(timer.Remaining <= TimeSpan.FromMinutes(1));

        var more = await AdvanceUntilAsync(clock, firedSignal.Task, TimeSpan.FromMinutes(2));
        Assert.IsTrue(firedSignal.Task.IsCompleted);
        Assert.IsLessThanOrEqualTo(TimeSpan.FromMinutes(1).Add(TimeSpan.FromSeconds(15)), more);
    }

    [TestMethod]
    public async Task WallClockSetBackDoesNotDelayTheTimer()
    {
        var clock = new SuspendingClock(new DateTimeOffset(2026, 12, 15, 22, 0, 0, TimeSpan.Zero));
        using var timer = new PlaybackSleepTimer(clock);
        var firedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        timer.Elapsed += (_, _) => firedSignal.TrySetResult();

        timer.Start(TimeSpan.FromMinutes(15));
        clock.Sleep(TimeSpan.FromHours(-2));

        var awake = await AdvanceUntilAsync(clock, firedSignal.Task, TimeSpan.FromMinutes(16));
        Assert.IsTrue(firedSignal.Task.IsCompleted);
        Assert.IsLessThanOrEqualTo(TimeSpan.FromMinutes(15).Add(TimeSpan.FromSeconds(1)), awake);
    }

    private static async Task<TimeSpan> AdvanceUntilAsync(FakeTimeProvider clock, Task fired, TimeSpan limit)
    {
        var advanced = TimeSpan.Zero;
        while (!fired.IsCompleted && advanced < limit)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            advanced += TimeSpan.FromSeconds(1);
            // Let the timer's continuation run and schedule its next wait.
            await Task.Delay(2);
        }

        return advanced;
    }

    /// <summary>Fake time whose wall clock can jump while timers stand still, as during system sleep.</summary>
    private sealed class SuspendingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private long _offsetTicks;

        public void Sleep(TimeSpan duration)
        {
            Interlocked.Add(ref _offsetTicks, duration.Ticks);
        }

        public override DateTimeOffset GetUtcNow()
        {
            return base.GetUtcNow().AddTicks(Interlocked.Read(ref _offsetTicks));
        }
    }
}

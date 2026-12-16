using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using smodr.Services;

namespace smodr.Tests.Services;

/// <summary>
///     A station whose playlist lists several streams: <see cref="StreamCandidates" /> as shoutkit-android#383 tests
///     it, and <see cref="LiveRadioRecovery" /> falling over before anything plays without spending the reconnect
///     budget, then spending one reconnect per pass through the list.
/// </summary>
[TestClass]
[TestCategory("RuntimeRace")]
public sealed class LiveRadioRecoveryFallOverTests
{
    private static readonly Uri _first = new("https://a.example/1");
    private static readonly Uri _second = new("https://b.example/2");
    private static readonly Uri _third = new("https://c.example/3.m3u8");
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(3);

    private static StreamCandidates Candidates(params Uri[] urls)
    {
        return new StreamCandidates(urls, true);
    }

    // --- StreamCandidates, ported from StreamCandidatesTest ---

    [TestMethod]
    public void AFailureBeforeAnythingPlayedMovesToTheNextEntry()
    {
        var candidates = Candidates(_first, _second, _third);
        Assert.AreEqual(_first, candidates.Current);
        Assert.AreEqual(_second, candidates.Next());
        Assert.AreEqual(_third, candidates.Next());
        Assert.AreEqual(_third, candidates.Current);
    }

    [TestMethod]
    public void AfterTheLastEntryTheListRewindsForTheReconnect()
    {
        var candidates = Candidates(_first, _second);
        Assert.AreEqual(_second, candidates.Next());
        Assert.IsNull(candidates.Next());
        Assert.AreEqual(_first, candidates.Current);
        // The reconnect tries the whole list again.
        Assert.AreEqual(_second, candidates.Next());
    }

    [TestMethod]
    public void OnceAnEntryHasPlayedTheListStaysOnIt()
    {
        var candidates = Candidates(_first, _second, _third);
        candidates.Next();
        candidates.MarkPlayed();
        Assert.IsTrue(candidates.HasPlayed);
        Assert.IsNull(candidates.Next());
        Assert.AreEqual(_second, candidates.Current);
    }

    [TestMethod]
    public void ASingleStreamHasNothingToFallBackTo()
    {
        var candidates = StreamCandidates.Of(_first);
        Assert.IsNull(candidates.Next());
        Assert.AreEqual(_first, candidates.Current);
        Assert.IsFalse(candidates.HasPlayed);
    }

    [TestMethod]
    public void AnEmptyListIsRefused()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new StreamCandidates([]));
    }

    [TestMethod]
    public void AResumeStartsFromTheEntryThatPlayedAndRewindsToIt()
    {
        var candidates = Candidates(_first, _second, _third).StartingAt(1);
        Assert.AreEqual(_second, candidates.Current);
        Assert.AreEqual(_third, candidates.Next());
        Assert.AreEqual(_first, candidates.Next());
        Assert.IsNull(candidates.Next());
        Assert.AreEqual(_second, candidates.Current);
    }

    // --- LiveRadioRecovery ---

    [TestMethod]
    public async Task FailuresBeforePlaybackWalkTheListWithoutSpendingTheBudget()
    {
        var clock = new FakeTimeProvider();
        var restarts = Channel.CreateUnbounded<long>();
        var retired = new List<long>();
        var exhausted = 0;
        var diagnostics = new RuntimeDiagnosticCounters();
        using var recovery = new LiveRadioRecovery(epoch => restarts.Writer.TryWrite(epoch), _ => exhausted++, clock,
            maxRetries: 1, beforeRetry: retired.Add, diagnostics: diagnostics);
        recovery.Begin(Candidates(_first, _second, _third));
        Assert.AreEqual(_first, recovery.CurrentStream);

        foreach (var next in new[] { _second, _third })
        {
            recovery.Fail();
            Assert.AreEqual(next, recovery.CurrentStream);
            Assert.IsFalse(recovery.IsReconnecting, "A fall-over is not a reconnect.");
            clock.Advance(TimeSpan.FromMilliseconds(250));
            var epoch = await restarts.Reader.ReadAsync().AsTask().WaitAsync(_wait);
            Assert.IsTrue(recovery.IsCurrent(epoch));
        }

        Assert.HasCount(2, retired);
        Assert.AreEqual(2L, diagnostics.Snapshot()[nameof(RuntimeCounter.StreamFallOver)]);
        Assert.AreEqual(0L, diagnostics.Snapshot()[nameof(RuntimeCounter.RecoveryRetryScheduled)]);

        // After the last entry the list rewinds, and the failure spends the one reconnect.
        recovery.Fail();
        Assert.AreEqual(_first, recovery.CurrentStream);
        Assert.IsTrue(recovery.IsReconnecting);
        Assert.AreEqual(1L, diagnostics.Snapshot()[nameof(RuntimeCounter.RecoveryRetryScheduled)]);
        clock.Advance(TimeSpan.FromSeconds(2));
        await restarts.Reader.ReadAsync().AsTask().WaitAsync(_wait);

        // That reconnect walks the list again, still without spending anything.
        recovery.Fail();
        Assert.AreEqual(_second, recovery.CurrentStream);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await restarts.Reader.ReadAsync().AsTask().WaitAsync(_wait);
        recovery.Fail();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await restarts.Reader.ReadAsync().AsTask().WaitAsync(_wait);
        Assert.AreEqual(0, exhausted);

        // The second pass is spent too: the budget of one is gone.
        recovery.Fail();
        Assert.AreEqual(1, exhausted);
        Assert.IsFalse(recovery.IsRequested);
        Assert.AreEqual(_first, recovery.CurrentStream);
    }

    [TestMethod]
    public async Task OnceAnEntryPlaysDropsReconnectToThatEntryOnly()
    {
        var clock = new FakeTimeProvider();
        var restarts = Channel.CreateUnbounded<long>();
        var diagnostics = new RuntimeDiagnosticCounters();
        using var recovery = new LiveRadioRecovery(epoch => restarts.Writer.TryWrite(epoch), _ => { }, clock,
            diagnostics: diagnostics);
        recovery.Begin(Candidates(_first, _second, _third));
        recovery.Fail();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await restarts.Reader.ReadAsync().AsTask().WaitAsync(_wait);
        recovery.Playing();
        Assert.IsTrue(recovery.HasPlayed);

        recovery.Fail();
        Assert.AreEqual(_second, recovery.CurrentStream);
        Assert.IsTrue(recovery.IsReconnecting);
        Assert.AreEqual(1L, diagnostics.Snapshot()[nameof(RuntimeCounter.StreamFallOver)]);
        Assert.AreEqual(1L, diagnostics.Snapshot()[nameof(RuntimeCounter.RecoveryRetryScheduled)]);
    }

    [TestMethod]
    public async Task AStallBeforePlaybackFallsOverToo()
    {
        var clock = new FakeTimeProvider();
        var restarts = Channel.CreateUnbounded<long>();
        using var recovery = new LiveRadioRecovery(epoch => restarts.Writer.TryWrite(epoch), _ => { }, clock);
        recovery.Begin(Candidates(_first, _second));
        clock.Advance(TimeSpan.FromSeconds(30));
        // The stall timer's continuation may run off this thread; step the clock until the switch restarts.
        var epoch = await AdvanceUntilRestartAsync(clock, restarts.Reader);
        Assert.AreEqual(_second, recovery.CurrentStream);
        Assert.IsFalse(recovery.IsReconnecting);
        Assert.IsTrue(recovery.IsCurrent(epoch));
    }

    [TestMethod]
    public async Task AnEntryHandedOverAfterAPlaylistReadGetsTheWholeStallWindow()
    {
        // The ceiling starts when the player is given the stream (shoutkit#328, shoutkit-android#384), so the
        // time the playlist read took is not taken from the first entry's window.
        var clock = new FakeTimeProvider();
        var restarts = Channel.CreateUnbounded<long>();
        var diagnostics = new RuntimeDiagnosticCounters();
        using var recovery = new LiveRadioRecovery(epoch => restarts.Writer.TryWrite(epoch), _ => { }, clock,
            diagnostics: diagnostics);
        var epoch = recovery.Begin();
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.IsTrue(recovery.UseCandidates(epoch, Candidates(_first, _second)));
        clock.Advance(TimeSpan.FromSeconds(29));
        await Task.Delay(100);
        Assert.AreEqual(_first, recovery.CurrentStream);
        Assert.AreEqual(0L, diagnostics.Snapshot()[nameof(RuntimeCounter.StreamFallOver)]);

        // An entry that never reports a state still gives way at its own ceiling, without spending the budget.
        clock.Advance(TimeSpan.FromSeconds(1));
        await AdvanceUntilRestartAsync(clock, restarts.Reader);
        Assert.AreEqual(_second, recovery.CurrentStream);
        Assert.AreEqual(0L, diagnostics.Snapshot()[nameof(RuntimeCounter.RecoveryRetryScheduled)]);
    }

    [TestMethod]
    public async Task RepeatedBufferingAfterTheHandOverDoesNotPushTheCeilingBack()
    {
        var clock = new FakeTimeProvider();
        var restarts = Channel.CreateUnbounded<long>();
        using var recovery = new LiveRadioRecovery(epoch => restarts.Writer.TryWrite(epoch), _ => { }, clock);
        var epoch = recovery.Begin();
        Assert.IsTrue(recovery.UseCandidates(epoch, Candidates(_first, _second)));
        for (var second = 0; second < 30; second += 5)
        {
            recovery.Buffering();
            clock.Advance(TimeSpan.FromSeconds(5));
        }

        await AdvanceUntilRestartAsync(clock, restarts.Reader);
        Assert.AreEqual(_second, recovery.CurrentStream);
    }

    private static async Task<long> AdvanceUntilRestartAsync(FakeTimeProvider clock, ChannelReader<long> restarts)
    {
        for (var step = 0; step < 300; step++)
        {
            if (restarts.TryRead(out var epoch))
            {
                return epoch;
            }

            clock.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(10);
        }

        throw new AssertFailedException("No restart after the stall.");
    }

    [TestMethod]
    public void DuplicateFailuresWhileSwitchingMoveOnlyOnce()
    {
        var clock = new FakeTimeProvider();
        using var recovery = new LiveRadioRecovery(_ => { }, _ => { }, clock);
        recovery.Begin(Candidates(_first, _second, _third));
        recovery.Fail();
        recovery.Fail();
        Assert.AreEqual(_second, recovery.CurrentStream);
    }

    [TestMethod]
    public async Task APauseDuringAFallOverCancelsTheSwitch()
    {
        var clock = new FakeTimeProvider();
        var restarts = Channel.CreateUnbounded<long>();
        using var recovery = new LiveRadioRecovery(epoch => restarts.Writer.TryWrite(epoch), _ => { }, clock);
        recovery.Begin(Candidates(_first, _second));
        recovery.Fail();
        recovery.Pause();
        clock.Advance(TimeSpan.FromSeconds(1));
        await Task.Yield();
        Assert.IsFalse(restarts.Reader.TryRead(out _));
    }

    [TestMethod]
    public async Task ResolvedCandidatesApplyOnlyToTheirOwnRequest()
    {
        var clock = new FakeTimeProvider();
        var restarts = Channel.CreateUnbounded<long>();
        using var recovery = new LiveRadioRecovery(epoch => restarts.Writer.TryWrite(epoch), _ => { }, clock);
        var stale = recovery.Begin();
        Assert.IsNull(recovery.CurrentStream);
        var current = recovery.Begin();
        Assert.IsFalse(recovery.UseCandidates(stale, Candidates(_first, _second)));
        Assert.IsNull(recovery.CurrentStream);
        Assert.IsTrue(recovery.UseCandidates(current, Candidates(_first, _second)));
        recovery.Fail();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await restarts.Reader.ReadAsync().AsTask().WaitAsync(_wait);
        Assert.AreEqual(_second, recovery.CurrentStream);
    }

    [TestMethod]
    public async Task APlaylistCheckShowsReconnectingAndItsFailureSpendsTheBudget()
    {
        var clock = new FakeTimeProvider();
        var restarts = Channel.CreateUnbounded<long>();
        var diagnostics = new RuntimeDiagnosticCounters();
        using var recovery = new LiveRadioRecovery(epoch => restarts.Writer.TryWrite(epoch), _ => { }, clock,
            diagnostics: diagnostics);
        var request = recovery.Begin(StreamCandidates.Of(_first));
        var check = recovery.BeginPlaylistCheck();
        Assert.IsNotNull(check);
        Assert.IsFalse(recovery.IsCurrent(request));
        Assert.IsTrue(recovery.IsReconnecting);

        // It is a playlist: its streams are tried as if the station had named one.
        Assert.IsTrue(recovery.UseCandidates(check.Value, Candidates(_second, _third)));
        Assert.AreEqual(_second, recovery.CurrentStream);
        recovery.Fail();
        Assert.AreEqual(_third, recovery.CurrentStream);
        Assert.AreEqual(0L, diagnostics.Snapshot()[nameof(RuntimeCounter.RecoveryRetryScheduled)]);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await restarts.Reader.ReadAsync().AsTask().WaitAsync(_wait);

        // Not a playlist: the failure goes to the budget as usual.
        var other = recovery.Begin(StreamCandidates.Of(_first));
        Assert.IsNotNull(recovery.BeginPlaylistCheck());
        Assert.IsFalse(recovery.IsCurrent(other));
        recovery.Fail();
        Assert.AreEqual(1L, diagnostics.Snapshot()[nameof(RuntimeCounter.RecoveryRetryScheduled)]);
    }

    [TestMethod]
    public void NoPlaylistCheckOnceSomethingHasPlayed()
    {
        var clock = new FakeTimeProvider();
        using var recovery = new LiveRadioRecovery(_ => { }, _ => { }, clock);
        recovery.Begin(StreamCandidates.Of(_first));
        recovery.Playing();
        Assert.IsNull(recovery.BeginPlaylistCheck());
        recovery.Pause();
        Assert.IsNull(recovery.BeginPlaylistCheck());
    }
}

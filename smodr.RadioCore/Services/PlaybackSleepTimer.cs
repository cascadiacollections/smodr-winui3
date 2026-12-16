namespace smodr.Services;

/// <summary>
///     A one-shot timer independent of the current station. It fires after its duration of awake time or at
///     its wall-clock deadline, whichever comes first. .NET timers stop while Windows sleeps, so a deadline
///     that passes during system sleep fires within one 10-second poll of resume, as the countdown shows; a wall
///     clock set back does not delay it.
/// </summary>
public sealed class PlaybackSleepTimer : IDisposable
{
    private static readonly TimeSpan _wallClockPoll = TimeSpan.FromSeconds(10);
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _cancellation;
    private bool _disposed;
    private DateTimeOffset? _endsAt;
    private long _generation;

    public PlaybackSleepTimer(TimeProvider? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _clock = clock ?? TimeProvider.System;
        _delay = delay ?? ((duration, token) => Task.Delay(duration, _clock, token));
    }

    public DateTimeOffset? EndsAt
    {
        get
        {
            lock (_gate)
            {
                return _endsAt;
            }
        }
    }

    public TimeSpan? Remaining
    {
        get
        {
            lock (_gate)
            {
                return _endsAt is { } end ? TimeSpan.FromTicks(Math.Max(0, (end - _clock.GetUtcNow()).Ticks)) : null;
            }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? previous;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            previous = _cancellation;
            _cancellation = null;
            _endsAt = null;
            ++_generation;
        }

        CancelPrevious(previous);
    }

    public event EventHandler? Elapsed;

    public void Start(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromHours(24))
        {
            throw new ArgumentOutOfRangeException(nameof(duration));
        }

        CancellationTokenSource? previous;
        CancellationTokenSource current;
        DateTimeOffset endsAt;
        long generation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previous = _cancellation;
            current = new CancellationTokenSource();
            _cancellation = current;
            endsAt = _clock.GetUtcNow() + duration;
            _endsAt = endsAt;
            generation = ++_generation;
        }

        CancelPrevious(previous);
        _ = RunAsync(duration, endsAt, generation, current);
    }

    public void Cancel()
    {
        CancellationTokenSource? previous;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            previous = _cancellation;
            _cancellation = null;
            _endsAt = null;
            ++_generation;
        }

        CancelPrevious(previous);
    }

    private async Task RunAsync(TimeSpan duration, DateTimeOffset endsAt, long generation,
        CancellationTokenSource cancellation)
    {
        var elapsed = false;
        try
        {
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token))
            {
                var awake = _delay(duration, stop.Token);
                var wallClock = WaitForWallClockAsync(endsAt, stop.Token);
                var first = await Task.WhenAny(awake, wallClock).ConfigureAwait(false);
                await stop.CancelAsync().ConfigureAwait(false);
                await first.ConfigureAwait(false);
            }

            lock (_gate)
            {
                if (!_disposed && !cancellation.IsCancellationRequested && generation == _generation)
                {
                    _cancellation = null;
                    _endsAt = null;
                    elapsed = true;
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            AppDiagnostics.Record("sleep-timer.delay", exception);
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _cancellation = null;
                    _endsAt = null;
                }
            }
        }
        finally
        {
            cancellation.Dispose();
        }

        if (elapsed)
        {
            try { Elapsed?.Invoke(this, EventArgs.Empty); }
            catch (Exception exception) { AppDiagnostics.Record("sleep-timer.elapsed", exception); }
        }
    }

    private async Task WaitForWallClockAsync(DateTimeOffset endsAt, CancellationToken cancellationToken)
    {
        for (var remaining = endsAt - _clock.GetUtcNow();
             remaining > TimeSpan.Zero;
             remaining = endsAt - _clock.GetUtcNow())
        {
            await Task.Delay(remaining < _wallClockPoll ? remaining : _wallClockPoll, _clock, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static void CancelPrevious(CancellationTokenSource? cancellation)
    {
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException)
        {
            /* The previous timer just completed. */
        }
    }
}

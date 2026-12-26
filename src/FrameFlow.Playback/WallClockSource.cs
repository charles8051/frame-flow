// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph;
using FrameFlow.Media;

namespace FrameFlow.Playback;

/// <summary>
/// Wallclock-backed <see cref="IClockSource"/> used when no audio sink is
/// producing the master clock (the ADR-0003 fallback path). The timeline is a
/// pure function of an immutable clock snapshot and <see cref="TimeProvider"/>
/// read <b>on demand</b> (ADR-0057).
/// </summary>
public sealed class WallClockSource : IClockSource, ISeekableClock, IAsyncDisposable
{
    // Upper bound on a single sleep slice in the WaitUntilAsync pull loop. Active
    // pacing sleeps the (sub-frame) remaining time directly; this cap bounds
    // how promptly the loop re-checks a frozen clock (pause / pre-start) and
    // keeps timer behavior deterministic under manual TimeProviders.
    private static readonly TimeSpan MaxSleep = TimeSpan.FromMilliseconds(50);

    private readonly TimeProvider _timeProvider;

    internal TimeProvider Provider => _timeProvider;

    // Immutable snapshot swapped atomically so readers on any thread never observe
    // torn combinations of (RunningSinceTs, Accumulated, IsRunning, BaseOffset).
    private sealed record ClockState(
        long RunningSinceTs,
        TimeSpan Accumulated,
        bool IsRunning,
        TimeSpan BaseOffset
    );

    private ClockState _state = new(0, TimeSpan.Zero, false, TimeSpan.Zero);

    // Never disposed: WaitUntilCoreAsync may read _shutdownCts.Token concurrently with DisposeAsync.
#pragma warning disable CA2213
    private readonly CancellationTokenSource _shutdownCts = new();
#pragma warning restore CA2213
    private int _disposed;

    /// <summary>Creates a wallclock paced by <see cref="HighResolutionTimeProvider.Preferred"/>.</summary>
    public WallClockSource()
        : this(null) { }

    /// <summary>Creates a wallclock paced by <paramref name="timeProvider"/>.</summary>
    public WallClockSource(TimeProvider? timeProvider) =>
        _timeProvider = timeProvider ?? HighResolutionTimeProvider.Preferred;

    private TimeSpan CurrentTime(ClockState s) =>
        s.BaseOffset + (s.IsRunning ? s.Accumulated + _timeProvider.GetElapsedTime(s.RunningSinceTs) : s.Accumulated);

    private void Transition(Func<ClockState, ClockState> nextFactory)
    {
        while (true)
        {
            var prev = Volatile.Read(ref _state);
            var next = nextFactory(prev);
            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, next, prev), prev))
                return;
        }
    }

    /// <inheritdoc/>
    public TimeSpan Latest => CurrentTime(Volatile.Read(ref _state));

    /// <inheritdoc/>
    public ValueTask WaitUntilAsync(TimeSpan target, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (CurrentTime(Volatile.Read(ref _state)) >= target)
            return ValueTask.CompletedTask;
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled(cancellationToken);
        return new ValueTask(WaitUntilCoreAsync(target, cancellationToken));
    }

    private async Task WaitUntilCoreAsync(TimeSpan target, CancellationToken cancellationToken)
    {
        // Not a linked source: its dispose, on the way out of a cancelled sleep, would wait for the
        // canceller to finish the link callback it is still in (#785).
        using var linked = LinkedCancellation.Create(cancellationToken, _shutdownCts.Token);
        var token = linked.Token;
        while (true)
        {
            var remaining = target - CurrentTime(Volatile.Read(ref _state));
            if (remaining <= TimeSpan.Zero)
                return;
            var slice = remaining < MaxSleep ? remaining : MaxSleep;
            await Task.Delay(slice, _timeProvider, token).ConfigureAwait(false);
        }
    }

    /// <summary>Starts (or restarts) the wallclock at zero. Idempotent.</summary>
    public void Start()
    {
        ThrowIfDisposed();
        long now = _timeProvider.GetTimestamp();
        Transition(_ => new ClockState(now, TimeSpan.Zero, true, TimeSpan.Zero));
    }

    /// <summary>Suspends the clock at the current value.</summary>
    public void Pause()
    {
        ThrowIfDisposed();
        Transition(prev =>
            prev.IsRunning
                ? new ClockState(
                    0,
                    prev.Accumulated + _timeProvider.GetElapsedTime(prev.RunningSinceTs),
                    false,
                    prev.BaseOffset
                )
                : prev
        );
    }

    /// <summary>Resumes the clock from the current (paused) value.</summary>
    public void Resume()
    {
        ThrowIfDisposed();
        Transition(prev =>
            prev.IsRunning
                ? prev
                : new ClockState(_timeProvider.GetTimestamp(), prev.Accumulated, true, prev.BaseOffset)
        );
    }

    /// <summary>Discontinuously jumps the value to <paramref name="position"/>.</summary>
    public void Seek(TimeSpan position)
    {
        ThrowIfDisposed();
        Transition(prev =>
            new ClockState(
                prev.IsRunning ? _timeProvider.GetTimestamp() : 0,
                TimeSpan.Zero,
                prev.IsRunning,
                position
            )
        );
    }

    /// <inheritdoc cref="ISeekableClock.SeekBaseline"/>
    public void SeekBaseline(TimeSpan position) => Seek(position);

    /// <summary>Whether the wallclock is currently advancing.</summary>
    public bool IsRunning => Volatile.Read(ref _state).IsRunning;

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return default;

        // Release any in-flight WaitUntilAsync waits without disposing _shutdownCts.
        _shutdownCts.Cancel();
        return default;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(WallClockSource));
    }
}

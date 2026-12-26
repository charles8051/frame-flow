// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback;

/// <summary>
/// Wraps an audio sink's <see cref="IClockSource"/> and seamlessly hands off to monotonic wallclock
/// time once the audio stream has ended and drained (#671).
/// </summary>
/// <remarks>
/// While audio is active, reads and waits delegate straight to the inner audio clock. Once
/// <see cref="NotifyAudioDrained"/> fires, the clock continues advancing from the drained audio
/// position on <see cref="TimeProvider"/>, honoring <see cref="Pause"/> and <see cref="Resume"/>.
/// Seeking or starting a new run resets back to following the audio clock.
/// </remarks>
internal sealed class AudioFailoverClockSource : IClockSource, ISeekableClock, IAsyncDisposable
{
    private readonly IClockSource _inner;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private AudioEndClockState _state = AudioEndClockState.Initial;
    private long _generation;

    // Swapped under _gate and cancelled without disposing so concurrent waiters can safely observe
    // tokens captured just before a transition (matching WallClockSource / ClockSelectVideoSink).
#pragma warning disable CA2213
    private CancellationTokenSource _recheck = new();
    private readonly CancellationTokenSource _shutdownCts = new();
#pragma warning restore CA2213
    private int _disposed;

    public AudioFailoverClockSource(IClockSource inner, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _timeProvider = timeProvider ?? HighResolutionTimeProvider.Preferred;
    }

    /// <summary>True once playback has handed off from the drained audio clock to monotonic time.</summary>
    public bool IsHandedOff
    {
        get
        {
            lock (_gate)
                return _state.HandedOff;
        }
    }

    /// <summary>True when the wrapped audio clock supports seeding its baseline origin.</summary>
    public bool InnerIsSeekable => _inner is ISeekableClock;

    /// <inheritdoc/>
    public TimeSpan Latest
    {
        get
        {
            AudioEndClockState state;
            lock (_gate)
                state = _state;
            // Read _inner.Latest outside _gate so an audio clock that takes its own lock or raises
            // re-entrant callbacks cannot deadlock with this wrapper.
            var audioLatest = state.HandedOff ? TimeSpan.Zero : _inner.Latest;
            return state.Read(audioLatest, _timeProvider.GetTimestamp(), _timeProvider.TimestampFrequency);
        }
    }

    /// <inheritdoc/>
    public ValueTask WaitUntilAsync(TimeSpan target, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled(cancellationToken);
        if (Volatile.Read(ref _disposed) != 0)
            return ValueTask.CompletedTask;
        if (Latest >= target)
            return ValueTask.CompletedTask;

        return new ValueTask(WaitUntilCoreAsync(target, cancellationToken));
    }

    private async Task WaitUntilCoreAsync(TimeSpan target, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            AudioEndClockState state;
            CancellationToken recheckToken;
            lock (_gate)
            {
                state = _state;
                recheckToken = _recheck.Token;
            }

            using var linked = LinkedCancellation.Create(cancellationToken, recheckToken, _shutdownCts.Token);
            var token = linked.Token;

            if (!state.HandedOff)
            {
                if (_inner.Latest >= target)
                    return;
                try
                {
                    await _inner.WaitUntilAsync(target, token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    continue;
                }
            }

            var delay = state.TimeUntil(
                target,
                TimeSpan.Zero,
                _timeProvider.GetTimestamp(),
                _timeProvider.TimestampFrequency
            );
            if (delay == TimeSpan.Zero)
                return;

            try
            {
                if (delay is null)
                    await WaitForTokenAsync(token).ConfigureAwait(false);
                else
                    await Task.Delay(delay.Value, _timeProvider, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                continue;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private static Task WaitForTokenAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return Task.FromCanceled(token);

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reg = token.UnsafeRegister(
            static s => ((TaskCompletionSource)s!).TrySetCanceled(),
            tcs
        );
        return AwaitAndUnregisterAsync(tcs.Task, reg);

        static async Task AwaitAndUnregisterAsync(Task task, CancellationTokenRegistration registration)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            finally
            {
                await registration.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Anchors the monotonic continuation at the audio clock's current drained position and wakes
    /// any waiters blocked on the stopped audio clock.
    /// </summary>
    public void NotifyAudioDrained()
    {
        long gen;
        lock (_gate)
            gen = _generation;
        NotifyAudioDrained(gen);
    }

    /// <summary>
    /// Anchors the monotonic continuation at the audio clock's current drained position if and only
    /// if <paramref name="expectedGeneration"/> still matches the current run/seek generation.
    /// </summary>
    public void NotifyAudioDrained(long expectedGeneration)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        // Read outside _gate to avoid lock-ordering inversion with the audio sink's own lock.
        var drainedPosition = _inner.Latest;
        var now = _timeProvider.GetTimestamp();
        CancellationTokenSource? toCancel = null;
        lock (_gate)
        {
            if (_generation != expectedGeneration || _state.HandedOff)
                return;
            _state = _state.OnAudioDrained(drainedPosition, now);
            toCancel = SwapRecheckUnderLock();
        }
        toCancel?.Cancel();
    }

    /// <summary>Records that playback is paused; freezes the continuation if already handed off.</summary>
    public void Pause()
    {
        var now = _timeProvider.GetTimestamp();
        var freq = _timeProvider.TimestampFrequency;
        CancellationTokenSource? toCancel = null;
        lock (_gate)
        {
            var next = _state.OnPause(TimeSpan.Zero, now, freq);
            if (next != _state)
            {
                _state = next;
                toCancel = SwapRecheckUnderLock();
            }
        }
        toCancel?.Cancel();
    }

    /// <summary>Records that playback is running; resumes the continuation if already handed off.</summary>
    public void Resume()
    {
        var now = _timeProvider.GetTimestamp();
        CancellationTokenSource? toCancel = null;
        lock (_gate)
        {
            var next = _state.OnResume(now);
            if (next != _state)
            {
                _state = next;
                toCancel = SwapRecheckUnderLock();
            }
        }
        toCancel?.Cancel();
    }

    /// <summary>
    /// Returns to following the audio clock for a new run (seek or loop rewind) and returns the
    /// new generation token so stale drain notifications from earlier runs are ignored.
    /// </summary>
    public long ResetForRun(bool paused)
    {
        long gen;
        CancellationTokenSource? toCancel = null;
        lock (_gate)
        {
            gen = ++_generation;
            var next = _state.ResetForRun(paused);
            if (next != _state)
            {
                _state = next;
                toCancel = SwapRecheckUnderLock();
            }
        }
        toCancel?.Cancel();
        return gen;
    }

    /// <inheritdoc/>
    public void SeekBaseline(TimeSpan position)
    {
        CancellationTokenSource? toCancel;
        lock (_gate)
        {
            _generation++;
            _state = _state.ResetForRun(_state.Paused);
            toCancel = SwapRecheckUnderLock();
        }
        toCancel?.Cancel();
        (_inner as ISeekableClock)?.SeekBaseline(position);
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return default;

        CancellationTokenSource toCancel;
        lock (_gate)
            toCancel = SwapRecheckUnderLock();

        toCancel.Cancel();
        _shutdownCts.Cancel();
        return default;
    }

    private CancellationTokenSource SwapRecheckUnderLock()
    {
        var previous = _recheck;
        _recheck = new CancellationTokenSource();
        return previous;
    }
}

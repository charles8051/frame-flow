// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;

namespace FrameFlow.Tests.Shared;

/// <summary>
/// A clock that stays at a fixed instant and hands out inert timers that never fire on their own.
/// Tests can observe the first requested due time, check disposal, or fire the captured callback
/// manually.
/// </summary>
internal sealed class FrozenTimeProvider(DateTimeOffset? now = null) : TimeProvider
{
    private readonly DateTimeOffset _now = now ?? DateTimeOffset.UnixEpoch;
    private TimerCallback? _callback;
    private object? _state;

    /// <summary>Completes with the due time passed to the first <see cref="CreateTimer"/> call.</summary>
    public TaskCompletionSource<TimeSpan> FirstDueTime { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Whether the returned timer has been disposed.</summary>
    public bool TimerDisposed { get; private set; }

    /// <summary>Fires the last captured timer callback manually.</summary>
    public void Fire() => _callback!(_state);

    public override DateTimeOffset GetUtcNow() => _now;

    public override long GetTimestamp() => 0;

    public override long TimestampFrequency => Stopwatch.Frequency;

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        _callback = callback;
        _state = state;
        FirstDueTime.TrySetResult(dueTime);
        return new InertTimer(this);
    }

    private sealed class InertTimer(FrozenTimeProvider owner) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose() => owner.TimerDisposed = true;

        public ValueTask DisposeAsync()
        {
            owner.TimerDisposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

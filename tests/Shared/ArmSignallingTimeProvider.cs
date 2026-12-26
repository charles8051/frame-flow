// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Time.Testing;

namespace FrameFlow.Tests.Shared;

/// <summary>
/// A <see cref="FakeTimeProvider"/> that signals tests when timers are created, so a test can
/// advance simulated time only after the code under test has armed its wait.
/// </summary>
internal sealed class ArmSignallingTimeProvider : FakeTimeProvider
{
    private readonly object _gate = new();
    private readonly List<(int Count, TaskCompletionSource Done)> _waits = [];
    private TaskCompletionSource _next = NewSignal();
    private int _armed;

    /// <summary>Runs as each timer is armed, with the total count created so far.</summary>
    public Action<int>? OnArmed { get; init; }

    /// <summary>Completes when the first timer created after this was read is armed.</summary>
    public Task NextTimerCreated => Volatile.Read(ref _next).Task;

    /// <summary>Completes once <paramref name="count"/> timers have been armed.</summary>
    public Task Armed(int count)
    {
        var done = NewSignal();
        lock (_gate)
        {
            if (Volatile.Read(ref _armed) >= count)
                done.TrySetResult();
            else
                _waits.Add((count, done));
        }
        return done.Task;
    }

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        int armed = Interlocked.Increment(ref _armed);
        OnArmed?.Invoke(armed);
        lock (_gate)
        {
            foreach (var (count, done) in _waits)
            {
                if (armed >= count)
                    done.TrySetResult();
            }
        }
        Interlocked.Exchange(ref _next, NewSignal()).TrySetResult();
        return timer;
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

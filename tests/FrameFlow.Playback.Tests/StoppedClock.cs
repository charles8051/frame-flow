// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Playback.Tests;

/// <summary>A clock that stands at zero and never advances, using no timers.</summary>
internal sealed class StoppedClock : IClockSource
{
    private readonly TaskCompletionSource _never = new();

    public TimeSpan Latest => TimeSpan.Zero;

    public ValueTask WaitUntilAsync(TimeSpan target, CancellationToken cancellationToken = default) =>
        target <= TimeSpan.Zero
            ? ValueTask.CompletedTask
            : new(_never.Task.WaitAsync(cancellationToken));
}

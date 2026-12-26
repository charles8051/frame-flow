// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph;

namespace FrameFlow.Video.Core;

/// <summary>
/// Pure cadence decimator for <see cref="VideoOperators.SampleFps"/>.
/// Tracks the active <see cref="TimelineId"/> and next permitted presentation timestamp without
/// clocks, locks, or mutable state.
/// </summary>
internal readonly record struct FrameRateSampler(
    TimeSpan MinInterval,
    TimelineId? LastTimeline,
    TimeSpan? NextAllowedPts
)
{
    /// <summary>Creates a sampler emitting at most <paramref name="maxFps"/> frames per second.</summary>
    public static FrameRateSampler FromMaxFps(double maxFps)
    {
        if (!double.IsFinite(maxFps) || maxFps <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxFps),
                maxFps,
                "maxFps must be a finite positive number."
            );
        }

        var ticks = Math.Max(1L, (long)Math.Round(TimeSpan.TicksPerSecond / maxFps));
        return new FrameRateSampler(TimeSpan.FromTicks(ticks), null, null);
    }

    /// <summary>
    /// Decides whether a frame with (<paramref name="timeline"/>, <paramref name="pts"/>) is
    /// emitted or dropped, returning the next sampler state.
    /// </summary>
    public (FrameRateSampler Next, bool Emit) Step(TimelineId timeline, TimeSpan pts)
    {
        if (
            LastTimeline != timeline
            || NextAllowedPts is not { } nextAllowed
            || pts < nextAllowed - MinInterval
        )
        {
            return (new FrameRateSampler(MinInterval, timeline, pts + MinInterval), true);
        }

        if (pts >= nextAllowed)
        {
            var stepped = nextAllowed + MinInterval;
            var next = pts >= stepped ? pts + MinInterval : stepped;
            return (new FrameRateSampler(MinInterval, timeline, next), true);
        }

        return (this, false);
    }

    /// <summary>Clears timeline and timestamp state so a subsequent graph run starts fresh.</summary>
    public FrameRateSampler Reset() => new(MinInterval, null, null);
}

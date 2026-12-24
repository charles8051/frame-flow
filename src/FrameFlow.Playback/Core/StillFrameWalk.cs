// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

namespace FrameFlow.Playback.Core;

/// <summary>
/// Where a still run's walk aims the demuxer, and where the next one does when a walk began too late
/// (<see cref="StillFrameOutcome.BeganTooLate"/>). The bound and the clocks do not move with it.
/// </summary>
/// <param name="Aim">Where this walk seeks. Zero is the source's start.</param>
/// <param name="Step">How much further back the next walk aims.</param>
internal readonly record struct StillFrameWalk(TimeSpan Aim, TimeSpan Step)
{
    /// <summary>How much further back the second walk aims.</summary>
    internal static readonly TimeSpan FirstStep = TimeSpan.FromSeconds(1);

    /// <summary>The first walk, aimed at <paramref name="aim"/>, or at the source's start when that is earlier.</summary>
    public static StillFrameWalk From(TimeSpan aim) =>
        new(aim > TimeSpan.Zero ? aim : TimeSpan.Zero, FirstStep);

    /// <summary>
    /// The first walk to the frame <paramref name="bound"/> names. One before a time aims just below it,
    /// so a keyframe at that time, which is the one being left, is not where the walk starts.
    /// </summary>
    // [[frame-step-adr/D9]]
    public static StillFrameWalk Toward(StillFrameBound bound) =>
        From(bound.Kind is StillFrameBoundKind.Before ? bound.Time - TimeSpan.FromTicks(1) : bound.Time);

    /// <summary>
    /// Whether this walk begins at the source's start. Its selection never answers that it began too
    /// late, so there is no walk after it.
    /// </summary>
    public bool FromSourceStart => Aim <= TimeSpan.Zero;

    /// <summary>
    /// The next walk: one <see cref="Step"/> further back, never before the source's start, with the
    /// step doubled, so a frame far into a long source does not cost a decode from its start.
    /// </summary>
    // [[frame-step-adr/D3]]
    public StillFrameWalk Back() =>
        new(
            Aim > Step ? Aim - Step : TimeSpan.Zero,
            Step < TimeSpan.MaxValue / 2 ? Step * 2 : TimeSpan.MaxValue
        );
}

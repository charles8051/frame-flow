// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

namespace FrameFlow.Playback.Core;

/// <summary>Which frame a <see cref="StillFrameBound"/> names, relative to its time.</summary>
internal enum StillFrameBoundKind
{
    /// <summary>The last frame at or before the time, or the first frame past it when there is none.</summary>
    Covering,

    /// <summary>The last frame strictly before the time.</summary>
    Before,

    /// <summary>The first frame strictly after the time.</summary>
    After,
}

/// <summary>The one frame a still run is to show.</summary>
internal readonly record struct StillFrameBound(StillFrameBoundKind Kind, TimeSpan Time)
{
    /// <summary>The frame on screen at <paramref name="time"/>: a paused seek.</summary>
    public static StillFrameBound Covering(TimeSpan time) => new(StillFrameBoundKind.Covering, time);

    /// <summary>The frame before the one shown at <paramref name="time"/>: a backward step.</summary>
    public static StillFrameBound Before(TimeSpan time) => new(StillFrameBoundKind.Before, time);

    /// <summary>The frame after the one shown at <paramref name="time"/>: a forward step.</summary>
    public static StillFrameBound After(TimeSpan time) => new(StillFrameBoundKind.After, time);
}

/// <summary>What the holder of the frames does with one of them.</summary>
internal enum StillFrameFate
{
    /// <summary>Hold it as the candidate, in place of any held before. Nothing to do when none is.</summary>
    Hold,

    /// <summary>Dispose it. It is not shown.</summary>
    Drop,

    /// <summary>Pass it downstream.</summary>
    Release,
}

/// <summary>What a <see cref="StillFrameSelection"/> has concluded.</summary>
internal enum StillFrameOutcome
{
    /// <summary>Nothing yet: it needs another frame, or the end of the input.</summary>
    Open,

    /// <summary>The frame was selected and released. Every later frame passes.</summary>
    Selected,

    /// <summary>No frame of the source meets the bound. Nothing was released.</summary>
    None,

    /// <summary>
    /// This walk cannot tell, because it may have begun too late to decode the frame wanted.
    /// Nothing was released, and the walk has to begin again from further back
    /// (<see cref="StillFrameWalk.Back"/>).
    /// </summary>
    BeganTooLate,
}

/// <summary>
/// Picks the one frame a still run shows out of the frames one walk decodes. Pure: each frame's
/// time in, what to do with the frames out. The caller holds the frames, at most one at a time.
/// </summary>
/// <remarks>
/// <para>
/// <b>The range.</b> A frame can be the one only inside a range of times. It has a low end when the
/// bound is <see cref="StillFrameBoundKind.After"/>, which starts just past the bound's time, and
/// when an item start applies, which starts at it. A frame below the low end is never selected.
/// </para>
/// <para>
/// <b>Proof.</b> A decoder can withhold frames after a seek, so a walk whose first frame is already
/// past the frame wanted has not shown that none is there. Two things show it, because frames arrive
/// in time order: the walk began at the source's start, or it decoded a frame below the low end of
/// the range and so went over all of it. A held candidate needs no proof.
/// </para>
/// <para>
/// <b>Order.</b> Of frames that share a time, a "last" bound selects the one that arrived last and
/// <see cref="StillFrameBoundKind.After"/> the one that arrived first. A frame earlier than the
/// candidate does not replace it. On a stream whose times go backwards the choice can be wrong.
/// </para>
/// </remarks>
internal readonly record struct StillFrameSelection
{
    private StillFrameBound Bound { get; init; }

    /// <summary>The item's start, or null when none applies to this bound.</summary>
    private TimeSpan? Start { get; init; }

    /// <summary>Whether a frame of the range that has not been decoded by now does not exist.</summary>
    private bool NothingEarlier { get; init; }

    /// <summary>The time of the held candidate, or null when none is held.</summary>
    private TimeSpan? Candidate { get; init; }

    /// <summary>What the frames read so far have settled.</summary>
    public StillFrameOutcome Outcome { get; private init; }

    /// <summary>The selection at the start of a walk.</summary>
    /// <param name="bound">The frame wanted.</param>
    /// <param name="itemStart">
    /// The item's start, or null for an item that has none. It applies only when the bound's time is
    /// at or past it, so a seek to before the start is not limited.
    /// </param>
    /// <param name="fromSourceStart">Whether the walk begins at the source's start.</param>
    public static StillFrameSelection For(StillFrameBound bound, TimeSpan? itemStart, bool fromSourceStart)
    {
        // [[frame-step-adr/D3]]
        var start = itemStart <= bound.Time ? itemStart : null;
        // Nothing is both before the item's start and at or after it, so no walk could find a frame.
        var empty = bound.Kind is StillFrameBoundKind.Before && start == bound.Time;
        return new() { Bound = bound, Start = start, NothingEarlier = fromSourceStart || empty };
    }

    /// <summary>The next decoded frame.</summary>
    /// <param name="time">Its time, or null when the decoder knows none.</param>
    /// <returns>
    /// The selection after it, and what to do with the frame held before and with this one.
    /// <c>Held</c> is carried out first, so a candidate is released ahead of the frame that settled it.
    /// </returns>
    public (StillFrameSelection Next, StillFrameFate Held, StillFrameFate Incoming) Read(TimeSpan? time)
    {
        if (Outcome is StillFrameOutcome.Selected)
            return (this, StillFrameFate.Hold, StillFrameFate.Release);

        // A frame with no time is never selected and settles nothing.
        if (Outcome is not StillFrameOutcome.Open || time is not { } at)
            return (this, StillFrameFate.Hold, StillFrameFate.Drop);

        if (IsBelowRange(at))
            return (this with { NothingEarlier = true }, StillFrameFate.Hold, StillFrameFate.Drop);

        if (IsPastBound(at))
        {
            if (Candidate is not null)
                return (Settled(StillFrameOutcome.Selected), StillFrameFate.Release, StillFrameFate.Release);
            // This frame is the one for a covering or an after bound, but only once nothing earlier
            // can be. [[frame-step-adr/D3]]
            if (!NothingEarlier)
                return (Settled(StillFrameOutcome.BeganTooLate), StillFrameFate.Hold, StillFrameFate.Drop);
            return Bound.Kind is StillFrameBoundKind.Before
                ? (Settled(StillFrameOutcome.None), StillFrameFate.Hold, StillFrameFate.Drop)
                : (Settled(StillFrameOutcome.Selected), StillFrameFate.Hold, StillFrameFate.Release);
        }

        if (at < Candidate)
            return (this, StillFrameFate.Hold, StillFrameFate.Drop);
        return (
            this with { Candidate = at },
            Candidate is null ? StillFrameFate.Hold : StillFrameFate.Drop,
            StillFrameFate.Hold
        );
    }

    /// <summary>
    /// The input ended: the decoder has given every frame up to the end of the source or the item.
    /// A walk that was stopped has not ended.
    /// </summary>
    /// <returns>The selection after it, never open, and what to do with the frame held.</returns>
    public (StillFrameSelection Next, StillFrameFate Held) End()
    {
        if (Outcome is not StillFrameOutcome.Open)
            return (this, StillFrameFate.Hold);
        if (Candidate is not null)
            return (Settled(StillFrameOutcome.Selected), StillFrameFate.Release);
        return (
            Settled(NothingEarlier ? StillFrameOutcome.None : StillFrameOutcome.BeganTooLate),
            StillFrameFate.Hold
        );
    }

    private bool IsBelowRange(TimeSpan at) =>
        Bound.Kind is StillFrameBoundKind.After ? at <= Bound.Time : at < Start;

    /// <summary>Whether a frame in or above the range settles the choice.</summary>
    private bool IsPastBound(TimeSpan at) =>
        Bound.Kind is StillFrameBoundKind.Before ? at >= Bound.Time : at > Bound.Time;

    private StillFrameSelection Settled(StillFrameOutcome outcome) =>
        this with { Outcome = outcome, Candidate = null };
}

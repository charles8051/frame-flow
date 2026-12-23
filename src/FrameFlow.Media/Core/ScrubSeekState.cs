// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

namespace FrameFlow.Media.Core;

/// <summary>One seek of a scrub.</summary>
/// <param name="Number">Tells its end from that of a seek abandoned before it.</param>
/// <param name="Target">Where to.</param>
/// <param name="AwaitsFrame">Whether it ends when its frame has landed, and not when it is accepted.</param>
internal readonly record struct ScrubSeek(long Number, TimeSpan Target, bool AwaitsFrame);

/// <summary>What the dispatcher does next.</summary>
/// <param name="State">The state it is in now.</param>
/// <param name="Send">The seek to send, if any.</param>
/// <param name="AbandonsWait">Whether to stop waiting for the frame of the seek that was in flight.</param>
internal readonly record struct ScrubStep(ScrubSeekState State, ScrubSeek? Send = null, bool AbandonsWait = false);

/// <summary>
/// Which seek a scrub sends next: one at a time, and the latest target next. The seeks of a drag wait
/// for their frames. A target that is final waits for none, and takes the place of such a wait at once.
/// </summary>
// [[frame-step-adr/D6]]
internal readonly record struct ScrubSeekState
{
    /// <summary>The seek that has been sent and has not ended.</summary>
    public ScrubSeek? InFlight { get; private init; }

    /// <summary>The seek to send when that one ends.</summary>
    public (TimeSpan Target, bool AwaitsFrame)? Pending { get; private init; }

    /// <summary>Whether the last target came from a drag that has not ended.</summary>
    public bool Dragging { get; private init; }

    public TimeSpan LastRequested { get; private init; }

    private long LastNumber { get; init; }

    /// <summary>A final target: a click, a key, or where a drag ended.</summary>
    public ScrubStep Commit(TimeSpan target) =>
        (this with { Dragging = false, LastRequested = target }).Want(target, awaitsFrame: false);

    /// <summary>A target the drag passes over.</summary>
    public ScrubStep Drag(TimeSpan target) =>
        (this with { Dragging = true, LastRequested = target }).Want(target, awaitsFrame: true);

    /// <summary>The drag is over: its last target is final. Nothing, when no drag has gone on.</summary>
    public ScrubStep EndDrag() => Dragging ? Commit(LastRequested) : new(this);

    /// <summary>The seek <paramref name="number"/> has ended. Nothing, for one that was abandoned.</summary>
    public ScrubStep Ended(long number)
    {
        if (InFlight?.Number != number)
            return new(this);
        var idle = this with { InFlight = null, Pending = null };
        return Pending is var (target, awaitsFrame) ? idle.Start(target, awaitsFrame) : new(idle);
    }

    private ScrubStep Want(TimeSpan target, bool awaitsFrame)
    {
        // A frame may never land, so a final target does not wait for one.
        var abandons = InFlight is { AwaitsFrame: true } && !awaitsFrame;
        if (InFlight is not null && !abandons)
            return new(this with { Pending = (target, awaitsFrame) });
        return (this with { Pending = null }).Start(target, awaitsFrame) with { AbandonsWait = abandons };
    }

    private ScrubStep Start(TimeSpan target, bool awaitsFrame)
    {
        var seek = new ScrubSeek(LastNumber + 1, target, awaitsFrame);
        return new(this with { InFlight = seek, LastNumber = seek.Number }, seek);
    }
}

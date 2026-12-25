// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;

namespace FrameFlow.Playback.Core;

/// <summary>What a <see cref="PausedFrameWindow"/> says to a request for a frame.</summary>
internal enum PausedFrameAnswerKind
{
    /// <summary>It cannot tell. The request has to be walked.</summary>
    Miss,

    /// <summary>It holds the frame a walk would select, at <see cref="PausedFrameAnswer.Index"/>.</summary>
    Hit,

    /// <summary>No frame of the source meets the bound, as a walk would find.</summary>
    None,
}

/// <summary>The answer to one request.</summary>
/// <param name="Kind">Which answer.</param>
/// <param name="Index">The frame's place in the window, counted from its oldest, for a hit.</param>
internal readonly record struct PausedFrameAnswer(PausedFrameAnswerKind Kind, int Index = 0);

/// <summary>What the holder of the frames does once the window has been offered one.</summary>
/// <param name="Evicted">How many of the oldest frames it lets go. First.</param>
/// <param name="Kept">Whether it then keeps the frame offered, as the newest.</param>
/// <param name="Stops">Whether the run offers no more: its frames do not fit.</param>
internal readonly record struct PausedFrameTake(int Evicted, bool Kept, bool Stops);

/// <summary>
/// Which decoded frames a paused item keeps, and what they prove about a request for one. Pure: the
/// frames' times and sizes, in the order they were decoded. The caller holds the frames.
/// </summary>
/// <remarks>
/// <para>
/// <b>Consecutive.</b> One walk fills it, with every frame it decodes that has a time and is not earlier than
/// the one before. <see cref="StillFrameSelection"/> ignores the others too. Frames leave from the oldest
/// end alone, so no frame of the source is missing between two of the window's.
/// </para>
/// <para>
/// <b>The answer</b> is that same selection, over these times. It is told that the source has nothing
/// earlier, or nothing later, only when the window knows it. A selection that stays open is a miss.
/// </para>
/// </remarks>
// [[frame-cache-adr/D1]] [[frame-cache-adr/D2]]
internal sealed record PausedFrameWindow
{
    /// <summary>The fewest frames of an item that have to fit for any to be kept.</summary>
    // [[frame-cache-adr/D7]]
    public const int FewestFrames = 8;

    /// <summary>A window with no frames, and no walk.</summary>
    public static PausedFrameWindow Empty { get; } = new();

    private PausedFrameWindow() { }

    private ImmutableQueue<(TimeSpan Time, long Bytes)> Frames { get; init; } =
        ImmutableQueue<(TimeSpan Time, long Bytes)>.Empty;

    /// <summary>How many frames it has.</summary>
    public int Count { get; private init; }

    /// <summary>The pixel bytes of those frames.</summary>
    public long Bytes { get; private init; }

    /// <summary>The time of the oldest frame. Zero when it has none.</summary>
    public TimeSpan Oldest => Frames.IsEmpty ? TimeSpan.Zero : Frames.Peek().Time;

    /// <summary>The time of the newest frame. Zero when it has none.</summary>
    public TimeSpan Newest { get; private init; }

    /// <summary>The frames' times, oldest first.</summary>
    public IEnumerable<TimeSpan> Times => Frames.Select(static f => f.Time);

    /// <summary>Whether the oldest frame is the first of the source.</summary>
    private bool FromStart { get; init; }

    /// <summary>Whether the input of the walk ended after the newest frame.</summary>
    private bool Ended { get; init; }

    /// <summary>Where the run stopped then, or null when it read to the end of the source.</summary>
    private TimeSpan? EndedAt { get; init; }

    /// <summary>
    /// Whether the walk that has begun starts at the source's start, until its first frame is taken in.
    /// Null once one is, or with no walk.
    /// </summary>
    private bool? Begins { get; init; }

    /// <summary>
    /// A new walk begins to fill it. The first frame of that walk replaces the ones here, so a walk that
    /// decodes nothing leaves them.
    /// </summary>
    /// <param name="fromSourceStart">Whether the walk begins at the source's start.</param>
    public PausedFrameWindow BeginWalk(bool fromSourceStart) => this with { Begins = fromSourceStart };

    /// <summary>The walk has decoded a frame.</summary>
    /// <param name="time">Its time, or null when the decoder knows none.</param>
    /// <param name="bytes">The size of its pixels.</param>
    /// <param name="limit">The most bytes to keep.</param>
    public (PausedFrameWindow Next, PausedFrameTake Take) Offer(TimeSpan? time, long bytes, long limit)
    {
        if (time is not { } at)
            return (this, default);
        if (bytes > limit / FewestFrames)
            return (Empty, new(Count, Kept: false, Stops: true));

        var kept = this;
        var evicted = 0;
        if (Begins is { } fromStart)
        {
            kept = Empty with { FromStart = fromStart };
            evicted = Count;
        }
        else if (Count > 0 && at < Newest)
        {
            return (this, default);
        }

        while (kept.Bytes + bytes > limit)
        {
            kept = kept.WithoutOldest();
            evicted++;
        }

        kept = kept with
        {
            Frames = kept.Frames.Enqueue((at, bytes)),
            Count = kept.Count + 1,
            Bytes = kept.Bytes + bytes,
            Newest = at,
        };
        return (kept, new(evicted, Kept: true, Stops: false));
    }

    /// <summary>
    /// The input of the walk has ended: the decoder has given every frame up to
    /// <paramref name="runEnd"/>, or to the end of the source. A walk that was stopped has not ended.
    /// </summary>
    public PausedFrameWindow End(TimeSpan? runEnd) =>
        Begins is null && Count > 0 ? this with { Ended = true, EndedAt = runEnd } : this;

    /// <summary>What it knows about the frame a request wants.</summary>
    /// <param name="bound">The frame wanted.</param>
    /// <param name="itemStart">The item's start, or null for one that starts with its source.</param>
    /// <param name="runEnd">
    /// Where the run of the request would stop, or null when it would read to the end of the source. It
    /// would leave out the frames at or past it, and so does this.
    /// </param>
    public PausedFrameAnswer Ask(StillFrameBound bound, TimeSpan? itemStart, TimeSpan? runEnd)
    {
        if (Count == 0)
            return new(PausedFrameAnswerKind.Miss);

        var selection = StillFrameSelection.For(bound, itemStart, FromStart);
        var candidate = 0;
        var index = 0;
        foreach (var (time, _) in Frames)
        {
            if (time >= runEnd)
                break;

            (selection, var held, var incoming) = selection.Read(time);
            if (selection.Outcome is not StillFrameOutcome.Open)
                return AnswerOf(selection.Outcome, held is StillFrameFate.Release ? candidate : index);
            if (incoming is StillFrameFate.Hold)
                candidate = index;
            index++;
        }

        return Ended && EndedAt == runEnd
            ? AnswerOf(selection.End().Next.Outcome, candidate)
            : new(PausedFrameAnswerKind.Miss);
    }

    private static PausedFrameAnswer AnswerOf(StillFrameOutcome outcome, int index) =>
        outcome switch
        {
            StillFrameOutcome.Selected => new(PausedFrameAnswerKind.Hit, index),
            StillFrameOutcome.None => new(PausedFrameAnswerKind.None),
            _ => new(PausedFrameAnswerKind.Miss),
        };

    private PausedFrameWindow WithoutOldest()
    {
        var rest = Frames.Dequeue(out var oldest);
        return this with
        {
            Frames = rest,
            Count = Count - 1,
            Bytes = Bytes - oldest.Bytes,
            FromStart = false,
        };
    }
}

/// <summary>How many requests for a frame an item's window has answered since the item was loaded.</summary>
/// <param name="Hits">Answered from the window, that there is no such frame included.</param>
/// <param name="MissesInWindow">Walked while the window held frames.</param>
/// <param name="MissesWithoutWindow">Walked with no window to ask.</param>
internal sealed record PausedFrameCounts(long Hits, long MissesInWindow, long MissesWithoutWindow)
{
    public static PausedFrameCounts Zero { get; } = new(0, 0, 0);
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// The frames a paused item keeps, as a fold over their times and sizes, and what they answer. The rule is
/// that an answer is what a walk over the whole source would have come to, or a miss.
/// </summary>
public sealed class PausedFrameWindowTests
{
    private const long Unlimited = long.MaxValue;

    private static TimeSpan At(int seconds) => TimeSpan.FromSeconds(seconds);

    // ── The answer ──────────────────────────────────────────────────────────

    // A source is a list of times, some unknown, some equal and some out of order. A walk begins at one of its
    // frames, and stops at another or reads to the end.
    private static readonly Gen<int?[]> GenSource = Gen.Select(Gen.Int[0, 14], Gen.Int[0, 9])
        .Select((time, unknown) => unknown == 0 ? (int?)null : time)
        .Array[0, 14];

    // Where the times go backwards, two walks that begin or stop at different places need not agree with each
    // other. So both begin with the source there, and stop at the same place.
    private static readonly Gen<Case> GenCase =
        from ordered in Gen.Bool
        from times in ordered ? GenSource.Select(s => s.Order().ToArray()) : GenSource
        from first in ordered ? Gen.Int[0, times.Length] : Gen.Const(0)
        from read in Gen.Int[0, times.Length + 1 - first]
        from room in Gen.Int[PausedFrameWindow.FewestFrames, 16]
        from walkEnd in Gen.Int[0, 15].Nullable()
        from kind in Gen.Enum<StillFrameBoundKind>()
        from time in Gen.Int[0, 15]
        from start in Gen.Int[0, 15].Nullable()
        from end in ordered ? Gen.OneOf(Gen.Const(walkEnd), Gen.Int[0, 15].Nullable()) : Gen.Const(walkEnd)
        select new Case(times, first, read, room, walkEnd, new StillFrameBound(kind, At(time)), start, end);

    [Fact]
    public void AnAnswer_IsWhatAWalkOverTheWholeSourceComesTo_OrAMiss() =>
        GenCase.Sample(
            c =>
            {
                var (window, held) = Walked(c);
                var itemStart = c.Start is { } s ? At(s) : (TimeSpan?)null;
                var runEnd = c.End is { } e ? At(e) : (TimeSpan?)null;

                var answer = window.Ask(c.Bound, itemStart, runEnd);

                // As the run of the request reads the source: from its start, up to where the run stops.
                var whole = c.Times.Select((t, i) => (Time: t, Source: i)).Where(f => !(f.Time >= c.End)).ToArray();
                var (outcome, selected) = Select(whole.Select(f => f.Time).ToArray(), c.Bound, itemStart);
                return answer.Kind switch
                {
                    PausedFrameAnswerKind.Hit => outcome == StillFrameOutcome.Selected
                        && held[answer.Index] == whole[selected].Source,
                    PausedFrameAnswerKind.None => outcome == StillFrameOutcome.None,
                    _ => true,
                };
            },
            iter: 200_000
        );

    [Fact]
    public void ARequestStrictlyInsideTheWindow_IsNeverAMiss() =>
        Gen.Select(Gen.Int[1, 5].Array[3, 20], Gen.Int[0, 20], Gen.Enum<StillFrameBoundKind>())
            .Sample(
                (gaps, pick, kind) =>
                {
                    var times = gaps.Select((_, i) => gaps.Take(i + 1).Sum()).ToArray();
                    var window = Walk(times.Select(t => (int?)t), fromStart: false);

                    // Between the second frame and the last but one, there is a frame on each side.
                    var inside = At(times[1 + pick % (times.Length - 2)]);
                    return window.Ask(new StillFrameBound(kind, inside), null, null).Kind == PausedFrameAnswerKind.Hit;
                }
            );

    [Fact]
    public void AStepBack_AndThenOneForward_ReturnToTheSameTime() =>
        Gen.Select(Gen.Int[1, 5].Array[2, 20], Gen.Int[0, 20])
            .Sample(
                (gaps, pick) =>
                {
                    var times = gaps.Select((_, i) => At(gaps.Take(i + 1).Sum())).ToArray();
                    var window = Walk(gaps.Select((_, i) => (int?)gaps.Take(i + 1).Sum()), fromStart: false);
                    var from = 1 + pick % (times.Length - 1);

                    var back = window.Ask(StillFrameBound.Before(times[from]), null, null);
                    var forward = window.Ask(StillFrameBound.After(times[back.Index]), null, null);
                    return back == new PausedFrameAnswer(PausedFrameAnswerKind.Hit, from - 1)
                        && forward == new PausedFrameAnswer(PausedFrameAnswerKind.Hit, from);
                }
            );

    [Fact]
    public void BeforeTheOldestFrame_IsNone_OnlyWhereTheWindowBeginsWithTheSource()
    {
        var before = StillFrameBound.Before(At(3));
        Assert.Equal(PausedFrameAnswerKind.None, Walk([3, 4, 5], fromStart: true).Ask(before, null, null).Kind);
        Assert.Equal(PausedFrameAnswerKind.Miss, Walk([3, 4, 5], fromStart: false).Ask(before, null, null).Kind);

        // With no room for one more, the first of nine is gone, and there was one before what is now the oldest.
        var full = Walk(Enumerable.Range(3, 9).Select(t => (int?)t), fromStart: true, limit: 8);
        Assert.Equal(PausedFrameAnswerKind.Miss, full.Ask(StillFrameBound.Before(At(4)), null, null).Kind);
    }

    [Fact]
    public void AfterTheNewestFrame_IsNone_OnlyWhereARunOfTheRequestWouldEndThereToo()
    {
        var after = StillFrameBound.After(At(5));
        var open = Walk([3, 4, 5], fromStart: false);
        Assert.Equal(PausedFrameAnswerKind.Miss, open.Ask(after, null, null).Kind);
        Assert.Equal(PausedFrameAnswerKind.None, open.End(null).Ask(after, null, null).Kind);
        Assert.Equal(PausedFrameAnswerKind.None, open.End(At(6)).Ask(after, null, At(6)).Kind);
        Assert.Equal(PausedFrameAnswerKind.Miss, open.End(At(6)).Ask(after, null, null).Kind);
        Assert.Equal(PausedFrameAnswerKind.Miss, open.End(null).Ask(after, null, At(6)).Kind);
    }

    [Fact]
    public void InAClip_AFrameOutsideIt_IsNoAnswer()
    {
        var window = Walk([2, 3, 4, 5, 6], fromStart: false);

        // The frame before the clip's first is there, and is not the clip's.
        Assert.Equal(PausedFrameAnswerKind.None, window.Ask(StillFrameBound.Before(At(4)), itemStart: At(4), null).Kind);
        Assert.Equal(PausedFrameAnswerKind.Miss, window.Ask(StillFrameBound.After(At(5)), null, runEnd: At(6)).Kind);
        Assert.Equal(new(PausedFrameAnswerKind.Hit, 4), window.Ask(StillFrameBound.After(At(5)), null, runEnd: At(7)));
    }

    // ── What it keeps ───────────────────────────────────────────────────────

    [Fact]
    public void ItsBytesStayWithinTheLimit_AndItsFramesAreTheLastOfTheWalk_EachLetGoOnce() =>
        Gen.Select(Gen.Int[1, 9].Array[0, 40], Gen.Long[0, 100])
            .Sample(
                (sizes, limit) =>
                {
                    var window = PausedFrameWindow.Empty.BeginWalk(fromSourceStart: true);
                    var held = new Queue<int>();
                    var letGo = new List<int>();
                    for (var i = 0; i < sizes.Length; i++)
                    {
                        (window, var take) = window.Offer(At(i), sizes[i], limit);
                        for (var n = 0; n < take.Evicted; n++)
                            letGo.Add(held.Dequeue());
                        if (take.Kept)
                            held.Enqueue(i);
                        if (window.Count != held.Count || window.Bytes != held.Sum(f => (long)sizes[f]) || window.Bytes > limit)
                            return false;
                        if (take.Stops)
                            return window.Count == 0 && sizes[i] * PausedFrameWindow.FewestFrames > limit;
                    }

                    return letGo.Concat(held).SequenceEqual(Enumerable.Range(0, sizes.Length))
                        && window.Times.SequenceEqual(held.Select(At));
                }
            );

    [Fact]
    public void ANewWalk_ReplacesTheFrames_WithItsFirst_AndNotBefore()
    {
        var window = Walk([3, 4, 5], fromStart: true).End(null).BeginWalk(fromSourceStart: false);
        Assert.Equal(PausedFrameAnswerKind.Hit, window.Ask(StillFrameBound.Before(At(5)), null, null).Kind);

        // One that ends or decodes a frame with no time has taken nothing in.
        window = window.End(At(9)).Offer(null, 1, Unlimited).Next;
        Assert.Equal(PausedFrameAnswerKind.None, window.Ask(StillFrameBound.After(At(5)), null, null).Kind);

        (window, var take) = window.Offer(At(1), 1, Unlimited);
        Assert.Equal(new PausedFrameTake(Evicted: 3, Kept: true, Stops: false), take);
        Assert.Equal([At(1)], window.Times);
        Assert.Equal(PausedFrameAnswerKind.Miss, window.Ask(StillFrameBound.Before(At(1)), null, null).Kind);
        Assert.Equal(PausedFrameAnswerKind.Miss, window.Ask(StillFrameBound.After(At(1)), null, null).Kind);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(80, 11)]
    public void FramesOfWhichFewerThanEightFit_AreNotKept_AndThoseThereAreLetGo(long limit, long bytes)
    {
        var (window, take) = Walk([3, 4], fromStart: true).BeginWalk(true).Offer(At(1), bytes, limit);

        Assert.Equal(new PausedFrameTake(Evicted: 2, Kept: false, Stops: true), take);
        Assert.Equal(0, window.Count);
        Assert.Equal(PausedFrameAnswerKind.Miss, window.Ask(StillFrameBound.Covering(At(3)), null, null).Kind);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private sealed record Case(
        int?[] Times,
        int First,
        int Read,
        int Room,
        int? WalkEnd,
        StillFrameBound Bound,
        int? Start,
        int? End
    );

    // The window one walk of the case leaves, and which frames of the source are in it.
    private static (PausedFrameWindow Window, List<int> Held) Walked(Case c)
    {
        var window = PausedFrameWindow.Empty.BeginWalk(fromSourceStart: c.First == 0);
        var held = new List<int>();
        for (var i = c.First; i < c.First + c.Read; i++)
        {
            if (i == c.Times.Length)
            {
                window = window.End(c.WalkEnd is { } end ? At(end) : null);
                break;
            }
            if (c.Times[i] >= c.WalkEnd)
                continue; // the filter that ends the run comes before the window
            (window, var take) = window.Offer(c.Times[i] is { } t ? At(t) : null, 1, c.Room);
            held.RemoveRange(0, take.Evicted);
            if (take.Kept)
                held.Add(i);
        }
        return (window, held);
    }

    private static PausedFrameWindow Walk(IEnumerable<int?> times, bool fromStart, long limit = Unlimited) =>
        times.Aggregate(
            PausedFrameWindow.Empty.BeginWalk(fromStart),
            (window, t) => window.Offer(t is { } at ? At(at) : null, 1, limit).Next
        );

    // The selection a walk makes over all of the source, and which frame it is.
    private static (StillFrameOutcome Outcome, int Index) Select(int?[] times, StillFrameBound bound, TimeSpan? itemStart)
    {
        var selection = StillFrameSelection.For(bound, itemStart, fromSourceStart: true);
        var candidate = -1;
        for (var i = 0; i < times.Length; i++)
        {
            (selection, var held, var incoming) = selection.Read(times[i] is { } t ? At(t) : null);
            if (selection.Outcome != StillFrameOutcome.Open)
                return (selection.Outcome, held == StillFrameFate.Release ? candidate : i);
            if (incoming == StillFrameFate.Hold)
                candidate = i;
        }
        return (selection.End().Next.Outcome, candidate);
    }
}

using CsCheck;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

/// <summary>Which decoded frame a still run shows, and when it goes further back (frame-step decision 3).</summary>
public sealed class StillFrameSelectionTests
{
    // Decided ends of a walk, written as the times of the frames released in order.

    [Theory]
    [InlineData(25, new[] { 20, 30, 40 })] // between two frames: the one on screen
    [InlineData(20, new[] { 20, 30, 40 })] // exactly a frame's time: that frame
    [InlineData(40, new[] { 40 })] // the last frame's time: settled by the end
    [InlineData(99, new[] { 40 })] // past the last frame: the last one
    public void Covering_SelectsTheLastFrameAtOrBeforeTheTime(int time, int[] released)
    {
        var walk = Walk.Over([10, 20, 30, 40], StillFrameBound.Covering(Ms(time)));

        Assert.Equal(StillFrameOutcome.Selected, walk.Outcome);
        Assert.Equal(released, walk.ReleasedMs);
    }

    [Theory]
    [InlineData(25, new[] { 20, 30, 40 })]
    [InlineData(20, new[] { 10, 20, 30, 40 })] // strict
    [InlineData(99, new[] { 40 })]
    public void Before_SelectsTheLastFrameStrictlyBeforeTheTime(int time, int[] released)
    {
        var walk = Walk.Over([10, 20, 30, 40], StillFrameBound.Before(Ms(time)));

        Assert.Equal(StillFrameOutcome.Selected, walk.Outcome);
        Assert.Equal(released, walk.ReleasedMs);
    }

    [Theory]
    [InlineData(25, new[] { 30, 40 })]
    [InlineData(20, new[] { 30, 40 })] // strict
    public void After_SelectsTheFirstFrameStrictlyAfterTheTime(int time, int[] released)
    {
        var walk = Walk.Over([10, 20, 30, 40], StillFrameBound.After(Ms(time)));

        Assert.Equal(StillFrameOutcome.Selected, walk.Outcome);
        Assert.Equal(released, walk.ReleasedMs);
    }

    [Fact]
    public void TheCandidateIsReleasedAheadOfTheFrameThatSettlesIt()
    {
        var selection = StillFrameSelection.For(StillFrameBound.Covering(Ms(25)), null, fromSourceStart: false);

        (selection, var held, var incoming) = selection.Read(Ms(10));
        Assert.Equal((StillFrameFate.Hold, StillFrameFate.Hold), (held, incoming));
        (selection, held, incoming) = selection.Read(Ms(20));
        Assert.Equal((StillFrameFate.Drop, StillFrameFate.Hold), (held, incoming));
        Assert.Equal(StillFrameOutcome.Open, selection.Outcome);
        (selection, held, incoming) = selection.Read(Ms(30));
        Assert.Equal((StillFrameFate.Release, StillFrameFate.Release), (held, incoming));
        Assert.Equal(StillFrameOutcome.Selected, selection.Outcome);
    }

    [Fact]
    public void Covering_FallsToTheFirstFramePastTheTime_WhenTheWalkBeganAtTheSourceStart()
    {
        var walk = Walk.Over([10, 20], StillFrameBound.Covering(Ms(5)));

        Assert.Equal(StillFrameOutcome.Selected, walk.Outcome);
        Assert.Equal([10, 20], walk.ReleasedMs);
    }

    [Fact]
    public void AWalkWhoseFirstFrameIsPastTheTime_ReleasesNothingAndGoesFurtherBack()
    {
        Assert.All(Enum.GetValues<StillFrameBoundKind>(), kind =>
        {
            var walk = Walk.Over([20, 30], new StillFrameBound(kind, Ms(15)), fromSourceStart: false);

            Assert.Equal(StillFrameOutcome.BeganTooLate, walk.Outcome);
            Assert.Empty(walk.Released);
        });
    }

    [Fact]
    public void AnInputThatEndsWithNoFrame_IsNoneOnlyFromTheSourceStart()
    {
        Assert.All(Enum.GetValues<StillFrameBoundKind>(), kind =>
        {
            var bound = new StillFrameBound(kind, Ms(15));

            Assert.Equal(StillFrameOutcome.None, Walk.Over([], bound).Outcome);
            Assert.Equal(StillFrameOutcome.BeganTooLate, Walk.Over([], bound, fromSourceStart: false).Outcome);
        });
    }

    [Fact]
    public void After_IsProvenByDecodingTheFrameShown()
    {
        var after = StillFrameBound.After(Ms(20));

        Assert.Equal([30], Walk.Over([20, 30], after, fromSourceStart: false).ReleasedMs);
        // The frame shown was the last one.
        Assert.Equal(StillFrameOutcome.None, Walk.Over([10, 20], after, fromSourceStart: false).Outcome);
    }

    [Fact]
    public void Before_TheFirstFrame_IsNone_AndEveryLaterFrameIsDropped()
    {
        var walk = Walk.Over([10, 20, 30], StillFrameBound.Before(Ms(10)));

        Assert.Equal(StillFrameOutcome.None, walk.Outcome);
        Assert.Empty(walk.ReleasedMs);
    }

    [Fact]
    public void AFrameBelowTheItemStart_IsNeverSelected_AndProvesThereIsNothingEarlier()
    {
        // The item starts between two frames, so the frame on screen at its start is not its own.
        var walk = Walk.Over(
            [10, 20, 30],
            StillFrameBound.Covering(Ms(15)),
            itemStart: Ms(15),
            fromSourceStart: false);

        Assert.Equal(StillFrameOutcome.Selected, walk.Outcome);
        Assert.Equal([20, 30], walk.ReleasedMs);
    }

    [Fact]
    public void AnItemStartPastTheTime_DoesNotApply()
    {
        var walk = Walk.Over([10, 20, 30], StillFrameBound.Covering(Ms(15)), itemStart: Ms(25));

        Assert.Equal([10, 20, 30], walk.ReleasedMs);
    }

    [Fact]
    public void AnItemThatStartsPastTheLastFrame_HasNoFrame()
    {
        var walk = Walk.Over(
            [10, 20],
            StillFrameBound.Covering(Ms(40)),
            itemStart: Ms(30),
            fromSourceStart: false);

        Assert.Equal(StillFrameOutcome.None, walk.Outcome);
        Assert.Empty(walk.ReleasedMs);
    }

    [Fact]
    public void Before_TheItemStart_IsNone_HoweverLateTheWalkBegan()
    {
        // No frame can be both, so a walk further back would find nothing either.
        var walk = Walk.Over(
            [20, 30],
            StillFrameBound.Before(Ms(20)),
            itemStart: Ms(20),
            fromSourceStart: false);

        Assert.Equal(StillFrameOutcome.None, walk.Outcome);
    }

    [Fact]
    public void OfFramesThatShareATime_ALastBoundTakesTheLast_AndAfterTakesTheFirst()
    {
        Assert.Equal(2, Walk.Over([10, 20, 20, 30], StillFrameBound.Covering(Ms(20))).Released[0]);
        Assert.Equal(2, Walk.Over([10, 20, 20, 30], StillFrameBound.Before(Ms(30))).Released[0]);
        Assert.Equal(1, Walk.Over([10, 20, 20, 30], StillFrameBound.After(Ms(10))).Released[0]);
        // Every frame at the time shown is passed over.
        Assert.Equal(3, Walk.Over([10, 20, 20, 30], StillFrameBound.After(Ms(20))).Released[0]);
        Assert.Equal(0, Walk.Over([10, 20, 20, 30], StillFrameBound.Before(Ms(20))).Released[0]);
    }

    [Fact]
    public void AFrameWithNoTime_IsDroppedUntilTheSelection_AndPassesAfterIt()
    {
        var walk = Walk.Over([null, 10, null, 20, null], StillFrameBound.Covering(Ms(15)));

        Assert.Equal([1, 3, 4], walk.Released);
        Assert.Equal([0, 2], walk.Dropped);
    }

    [Fact]
    public void FramesWithNoTimeAlone_ProveNothing()
    {
        var bound = StillFrameBound.Covering(Ms(15));

        Assert.Equal(StillFrameOutcome.None, Walk.Over([null, null], bound).Outcome);
        Assert.Equal(StillFrameOutcome.BeganTooLate, Walk.Over([null, null], bound, fromSourceStart: false).Outcome);
    }

    [Fact]
    public void ATimeThatGoesBackwards_DoesNotReplaceTheCandidate()
    {
        var walk = Walk.Over([10, 20, 15, 30], StillFrameBound.Covering(Ms(25)));

        Assert.Equal([1, 3], walk.Released);
    }

    [Fact]
    public void AWalkThatDecides_DecidesAsTheWholeSourceWould()
    {
        // The source, the frame the walk begins at, and what is asked of it. A walk that begins at
        // the first frame may still not know that it is the first.
        Gen.Select(GenTimes, Gen.Int[0, 12], GenBound, GenStart, Gen.Bool)
            .Sample((source, from, bound, start, knowsItIsAtTheStart) =>
            {
                from %= source.Length + 1;
                var fromSourceStart = from == 0 && knowsItIsAtTheStart;
                var named = Named(source, bound, start);

                var walk = Walk.Over(source, bound, start, fromSourceStart, from);

                switch (walk.Outcome)
                {
                    case StillFrameOutcome.Selected:
                        Assert.Equal(named, walk.Released[0]);
                        // Everything past the bound follows it: a later step takes those frames.
                        Assert.DoesNotContain(walk.Dropped, i => source[i] > bound.Time);
                        break;
                    case StillFrameOutcome.None:
                        Assert.Null(named);
                        Assert.Empty(walk.Released);
                        break;
                    default:
                        Assert.Equal(StillFrameOutcome.BeganTooLate, walk.Outcome);
                        Assert.False(fromSourceStart);
                        Assert.Empty(walk.Released);
                        // A frame before the time would have been the one, or shown that none is earlier.
                        Assert.DoesNotContain(source.Skip(from), t => t < bound.Time);
                        break;
                }
            }, iter: Iterations);
    }

    [Fact]
    public void GoingFurtherBack_EndsOnTheFrameTheWholeSourceNames()
    {
        // Units of 100 ms, so walks a second and more apart begin at different frames. The decoder
        // withholds every frame until `late` past the aim, except from the source's start.
        Gen.Select(GenTimes, GenBound, GenStart, Gen.Int[0, 60])
            .Sample((times, boundMs, startMs, late) =>
            {
                TimeSpan?[] source = [.. times.Select(t => t * 100)];
                var bound = boundMs with { Time = boundMs.Time * 100 };
                var start = startMs * 100;

                var aim = StillFrameWalk.From(bound.Time);
                Walk walk;
                while (true)
                {
                    var from = aim.FromSourceStart
                        ? 0
                        : Array.FindIndex(source, t => t >= aim.Aim + Ms(late * 100));
                    walk = Walk.Over(source, bound, start, aim.FromSourceStart, from < 0 ? source.Length : from);
                    if (walk.Outcome is not StillFrameOutcome.BeganTooLate)
                        break;
                    Assert.False(aim.FromSourceStart);
                    aim = aim.Back();
                }

                Assert.Equal(Named(source, bound, start), walk.Released.Cast<int?>().FirstOrDefault());
            }, iter: Iterations);
    }

    [Fact]
    public void WhateverOrderTheTimesComeIn_NoFrameOutsideTheItemIsSelected()
    {
        // Walk checks on the way that each frame is released or dropped once and one at most is held.
        Gen.Select(GenTime.Array[0, 12], GenBound, GenStart, Gen.Bool)
            .Sample((source, bound, start, fromSourceStart) =>
            {
                var walk = Walk.Over(source, bound, start, fromSourceStart);

                Assert.Equal(walk.Outcome is StillFrameOutcome.Selected, walk.Released.Count > 0);
                if (walk.Released.Count == 0)
                    return;
                Assert.NotNull(source[walk.Released[0]]);
                if (start <= bound.Time)
                    Assert.True(source[walk.Released[0]] >= start);
            }, iter: Iterations);
    }

    [Fact]
    public void AStepForwardThenBack_ReturnsToTheSameTime()
    {
        GenShown.Sample((source, shown, forwardFrom, backFrom) =>
        {
            var forward = Walk.Over(source, StillFrameBound.After(source[shown]!.Value), null, false, forwardFrom);
            Assert.Equal(shown + 1, forward.Released[0]);

            var next = source[forward.Released[0]]!.Value;
            var back = Walk.Over(source, StillFrameBound.Before(next), null, false, backFrom);
            Assert.Equal(shown, back.Released[0]);
        }, iter: Iterations);
    }

    [Fact]
    public void ASeekToTheTimeOfAFrame_SelectsThatFrame()
    {
        GenShown.Sample((source, shown, from, _) =>
        {
            var walk = Walk.Over(source, StillFrameBound.Covering(source[shown]!.Value), null, false, from);

            Assert.Equal(shown, walk.Released[0]);
        }, iter: Iterations);
    }

    private const int Iterations = 10_000;

    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);

    /// <summary>A time in a range small enough that bounds, starts and frames often meet, or none.</summary>
    private static readonly Gen<TimeSpan?> GenTime = Gen.Int[-6, 24].Select(ms => ms < -1 ? (TimeSpan?)null : Ms(ms + 1));

    /// <summary>Times that never go backwards, some of them equal and some unknown.</summary>
    private static readonly Gen<TimeSpan?[]> GenTimes = GenTime
        .Array[0, 12]
        .Select(times =>
        {
            var known = new Queue<TimeSpan?>(times.Where(t => t is not null).Order());
            return times.Select(t => t is null ? null : known.Dequeue()).ToArray();
        });

    private static readonly Gen<TimeSpan?> GenStart = GenTime;

    private static readonly Gen<StillFrameBound> GenBound = Gen.Select(
        Gen.Int[0, 2],
        Gen.Int[0, 27],
        (kind, ms) => new StillFrameBound((StillFrameBoundKind)kind, Ms(ms)));

    /// <summary>
    /// Distinct times, a frame shown that is not the last, and two places at or before it where a
    /// walk can begin.
    /// </summary>
    private static readonly Gen<(TimeSpan?[] Source, int Shown, int From, int OtherFrom)> GenShown =
        from gaps in Gen.Int[1, 5].Array[2, 12]
        from shown in Gen.Int[0, gaps.Length - 2]
        from start in Gen.Int[0, shown]
        from other in Gen.Int[0, shown]
        select (
            gaps.Select((_, i) => (TimeSpan?)Ms(gaps.Take(i + 1).Sum())).ToArray(),
            shown,
            start,
            other
        );

    /// <summary>The frame of the whole source that the bound names, straight from the decision's table.</summary>
    private static int? Named(TimeSpan?[] source, StillFrameBound bound, TimeSpan? itemStart)
    {
        var own = Enumerable
            .Range(0, source.Length)
            .Where(i => source[i] is { } t && (itemStart is not { } start || start > bound.Time || t >= start))
            .Cast<int?>()
            .ToList();
        return bound.Kind switch
        {
            StillFrameBoundKind.Covering => own.LastOrDefault(i => source[i!.Value] <= bound.Time)
                ?? own.FirstOrDefault(),
            StillFrameBoundKind.Before => own.LastOrDefault(i => source[i!.Value] < bound.Time),
            _ => own.FirstOrDefault(i => source[i!.Value] > bound.Time),
        };
    }

    /// <summary>
    /// One walk carried out as its shell would: it holds a frame, by its place in the source, and
    /// does with it what the selection says.
    /// </summary>
    private sealed class Walk
    {
        private readonly TimeSpan?[] _source;
        private int? _held;

        private Walk(TimeSpan?[] source) => _source = source;

        public StillFrameOutcome Outcome { get; private set; }

        public List<int> Released { get; } = [];

        public List<int> Dropped { get; } = [];

        public int[] ReleasedMs => [.. Released.Select(i => (int)_source[i]!.Value.TotalMilliseconds)];

        public static Walk Over(int?[] sourceMs, StillFrameBound bound, TimeSpan? itemStart = null, bool fromSourceStart = true) =>
            Over([.. sourceMs.Select(ms => ms is { } known ? Ms(known) : (TimeSpan?)null)], bound, itemStart, fromSourceStart, 0);

        public static Walk Over(
            TimeSpan?[] source,
            StillFrameBound bound,
            TimeSpan? itemStart,
            bool fromSourceStart,
            int from = 0)
        {
            var walk = new Walk(source);
            var selection = StillFrameSelection.For(bound, itemStart, fromSourceStart);
            StillFrameFate held;
            for (var i = from; i < source.Length; i++)
            {
                (selection, held, var incoming) = selection.Read(source[i]);
                walk.Settle(held);
                walk.Carry(incoming, i);
            }

            (selection, held) = selection.End();
            walk.Settle(held);

            Assert.Null(walk._held);
            Assert.Equal(
                Enumerable.Range(from, source.Length - from),
                walk.Released.Concat(walk.Dropped).Order());
            Assert.Equal(walk.Released.Order(), walk.Released);
            Assert.NotEqual(StillFrameOutcome.Open, selection.Outcome);
            walk.Outcome = selection.Outcome;
            return walk;
        }

        private void Settle(StillFrameFate fate)
        {
            if (fate is StillFrameFate.Hold)
                return;
            Assert.NotNull(_held);
            Carry(fate, _held.Value);
            _held = null;
        }

        private void Carry(StillFrameFate fate, int frame)
        {
            switch (fate)
            {
                case StillFrameFate.Hold:
                    Assert.Null(_held);
                    _held = frame;
                    break;
                case StillFrameFate.Drop:
                    Dropped.Add(frame);
                    break;
                default:
                    Released.Add(frame);
                    break;
            }
        }
    }
}

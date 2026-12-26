// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// Exhaustive BFS state-space walk and property-based checks for <see cref="ClockSelectProtocol"/>
/// and <see cref="ClockSelectParkState"/>.
/// </summary>
public sealed class ClockSelectProtocolWalkTests
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TwoSeconds = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FrameDuration = TimeSpan.FromMilliseconds(33);

    private readonly record struct CanonicalKey(
        bool Disposed,
        bool RecheckDisposed,
        int ActiveFlushesClamped,
        bool AwaitingFlushDrain,
        bool Paused,
        bool Still,
        bool HasStillRequest,
        bool HasFirstFrameWaiter,
        bool NoFrames,
        bool HoldForSettle,
        bool SettleHeld,
        bool HasSeekFloor,
        bool HasDroppedThisSeek,
        bool InputComplete,
        bool Drained,
        bool HasLastFrameEnd,
        bool HasPresentedEnd,
        bool HasPresentedPts,
        bool HasStillShown,
        bool Starved,
        bool HasStarvationWait
    );

    private static CanonicalKey KeyOf(ClockSelectState s) =>
        new(
            s.Disposed,
            s.RecheckDisposed,
            Math.Min(s.ActiveFlushes, 2),
            s.AwaitingFlushDrain,
            s.Paused,
            s.Still,
            s.HasStillRequest,
            s.HasFirstFrameWaiter,
            s.NoFrames,
            s.HoldForSettle,
            s.SettleHeld,
            s.HasSeekFloor,
            s.DroppedThisSeek > 0,
            s.InputComplete,
            s.Drained,
            s.LastFrameEndPts > TimeSpan.Zero,
            s.PresentedEndPts is not null,
            s.PresentedPts is not null,
            s.StillShown is not null,
            s.Starvation.Starved,
            s.StarvationWait is not null
        );

    [Fact]
    public void ExhaustiveWalk_PreservesLifecycleFlushAndRunInvariants()
    {
        var visited = new HashSet<CanonicalKey>();
        var queue = new Queue<ClockSelectState>();
        var initial = ClockSelectState.Initial;
        visited.Add(KeyOf(initial));
        queue.Enqueue(initial);

        int transitions = 0;
        const int MaxStates = 20_000;

        while (queue.Count > 0 && visited.Count < MaxStates)
        {
            var s = queue.Dequeue();
            AssertInvariants(s);
            AssertDrainReachesCleanTerminal(s);

            foreach (var (next, label) in Expand(s))
            {
                transitions++;
                AssertTransitionInvariants(s, next, label);
                var key = KeyOf(next);
                if (visited.Add(key))
                    queue.Enqueue(next);
            }
        }

        Assert.True(visited.Count > 100, $"Expected a broad reachable graph, visited {visited.Count} states.");
        Assert.True(transitions > 1_000, $"Expected rich transitions, walked {transitions}.");
    }

    private static IEnumerable<(ClockSelectState Next, string Label)> Expand(ClockSelectState s)
    {
        yield return (ClockSelectProtocol.BeginRun(s, TimeSpan.Zero, holdForSettle: false, still: false).Next, "BeginRun");
        yield return (ClockSelectProtocol.BeginRun(s, OneSecond, holdForSettle: true, still: false).Next, "BeginRunFloorHold");
        yield return (ClockSelectProtocol.BeginRun(s, TimeSpan.Zero, holdForSettle: false, still: true).Next, "BeginRunStill");

        yield return (ClockSelectProtocol.OnFrameOffer(s, disposeBegun: false, bufferHadFloor: s.HasSeekFloor, admitted: true).Next, "OfferAdmitted");
        if (s.HasSeekFloor)
            yield return (ClockSelectProtocol.OnFrameOffer(s, disposeBegun: false, bufferHadFloor: true, admitted: false).Next, "OfferDropped");

        yield return (ClockSelectProtocol.BeginFlush(s, disposeBegun: false, bufferedCount: 0).Next, "FlushEmpty");
        if (s.ActiveFlushes < 2)
            yield return (ClockSelectProtocol.BeginFlush(s, disposeBegun: false, bufferedCount: 1).Next, "FlushBuffered");
        if (s.ActiveFlushes > 0)
            yield return (ClockSelectProtocol.CompleteFlush(s, disposeBegun: s.Disposed).Next, "CompleteFlush");

        yield return (ClockSelectProtocol.Pause(s).Next, "Pause");
        yield return (ClockSelectProtocol.Resume(s).Next, "Resume");
        yield return (ClockSelectProtocol.RequestStillFrame(s).Next, "RequestStill");
        yield return (ClockSelectProtocol.RequestFirstFrame(s, bufferEmpty: true).Next, "RequestFirstEmpty");
        yield return (ClockSelectProtocol.SignalNoFrames(s, bufferEmpty: true).Next, "NoFrames");
        yield return (ClockSelectProtocol.RetireStillFrame(s), "RetireStill");
        yield return (ClockSelectProtocol.PlayStillRun(s).Next, "PlayStill");
        yield return (ClockSelectProtocol.SignalInputComplete(s, bufferEmpty: true, clockLatestWhenEmpty: TwoSeconds).Next, "InputComplete");

        yield return (ClockSelectProtocol.ReleaseSeekSettle(s, s.RunId - 1).Next, "ReleaseStale");
        yield return (ClockSelectProtocol.ReleaseSeekSettle(s, s.RunId).Next, "ReleaseCurrent");

        yield return (ClockSelectProtocol.EvaluateDeliveryTurn(s, null, s.InputComplete ? TwoSeconds : null).Next, "EvalTurnEmpty");
        yield return (ClockSelectProtocol.EvaluateDeliveryTurn(s, OneSecond, null).Next, "EvalTurnFrame");
        yield return (ClockSelectProtocol.EvaluateEmptyBufferWait(s, s.InputComplete && !s.Drained ? TimeSpan.Zero : null).Next, "EvalEmptyHold");
        yield return (ClockSelectProtocol.CompleteFrameEndHold(s, rechecked: false, bufferEmpty: true).Next, "CompleteHold");
        yield return (ClockSelectProtocol.CompleteArrivalWait(s, timedOut: true, bufferEmpty: true).Next, "ArrivalTimeout");
        yield return (ClockSelectProtocol.RecordFrameSelected(s, OneSecond, FrameDuration).Next, "SelectFrame");
        yield return (ClockSelectProtocol.RecordStillFrameSelected(s, OneSecond, FrameDuration, answersRequest: true), "SelectStill");

        yield return (ClockSelectProtocol.BeginDispose(s).Next, "BeginDispose");
        if (s.Disposed && !s.RecheckDisposed)
            yield return (ClockSelectProtocol.FinishLoopStop(s).Next, "FinishLoopStop");
    }

    private static void AssertInvariants(ClockSelectState s)
    {
        Assert.True(s.ActiveFlushes >= 0, "ActiveFlushes must never go negative.");
        Assert.False(s.Paused && s.Starvation.Starved, "Starvation.Starved must never be true while Paused.");
        Assert.False(s.Disposed && s.SettleHeld, "SettleHeld must never stay set after disposal begins.");
        if (s.AwaitingFlushDrain)
            Assert.True(s.ActiveFlushes > 0, "AwaitingFlushDrain requires ActiveFlushes > 0.");
    }

    private static void AssertTransitionInvariants(ClockSelectState before, ClockSelectState after, string label)
    {
        if (before.Disposed)
        {
            Assert.True(after.Disposed, $"{label}: Disposed must be monotonic.");
            Assert.Equal(before.RecheckGeneration, after.RecheckGeneration);
        }

        if (before.RecheckDisposed)
        {
            Assert.True(after.RecheckDisposed, $"{label}: RecheckDisposed must be monotonic.");
            Assert.Equal(before.RecheckGeneration, after.RecheckGeneration);
        }

        if (label == "ReleaseStale" && before.SettleHeld)
            Assert.True(after.SettleHeld, "Stale ReleaseSeekSettle must never clear SettleHeld.");

        if (label.StartsWith("BeginRun", StringComparison.Ordinal))
        {
            Assert.Equal(before.RunId + 1, after.RunId);
            Assert.False(after.HasStillRequest);
            Assert.False(after.HasFirstFrameWaiter);
            Assert.False(after.NoFrames);
            Assert.False(after.SettleHeld);
            Assert.False(after.InputComplete);
            Assert.False(after.Drained);
            Assert.Equal(TimeSpan.Zero, after.LastFrameEndPts);
            Assert.Null(after.PresentedEndPts);
            Assert.Null(after.PresentedPts);
            Assert.Null(after.StillShown);
        }
    }

    private static void AssertDrainReachesCleanTerminal(ClockSelectState start)
    {
        var (s, _) = ClockSelectProtocol.BeginDispose(start);
        Assert.True(s.Disposed);
        Assert.False(s.SettleHeld);

        // No post-dispose frame admission or flush acceptance.
        var (_, offer) = ClockSelectProtocol.OnFrameOffer(s, disposeBegun: false, bufferHadFloor: true, admitted: true);
        Assert.Equal(FrameOfferKind.DisposeOnly, offer.Kind);
        var (_, flush) = ClockSelectProtocol.BeginFlush(s, disposeBegun: false, bufferedCount: 3);
        Assert.False(flush.Accepted);

        (s, var stop) = ClockSelectProtocol.FinishLoopStop(s);
        Assert.True(s.RecheckDisposed);
        Assert.Equal(start.ActiveFlushes > 0, stop.AwaitActiveFlushes);

        int signals = 0;
        while (s.ActiveFlushes > 0)
        {
            (s, var done) = ClockSelectProtocol.CompleteFlush(s, disposeBegun: true);
            Assert.False(done.ReleasePermits);
            if (done.SignalFlushesDrained)
                signals++;
        }

        Assert.Equal(start.ActiveFlushes > 0 ? 1 : 0, signals);
        Assert.Equal(0, s.ActiveFlushes);
        Assert.False(s.AwaitingFlushDrain);
    }

    [Fact]
    public void ParkState_FaultsPostDisposeWaiters_AndNeverEnqueuesAfterDispose()
    {
        var park = ClockSelectParkState.Initial;
        Assert.Equal(ClockSelectParkWaitAction.Enqueue, park.EvaluateWait(0, waitAlreadyCompleted: false));

        (park, var gen1) = park.EnterPark();
        Assert.Equal(1L, gen1);
        Assert.Equal(ClockSelectParkWaitAction.CompleteImmediately, park.EvaluateWait(0, waitAlreadyCompleted: false));
        Assert.Equal(ClockSelectParkWaitAction.Enqueue, park.EvaluateWait(1, waitAlreadyCompleted: false));
        Assert.Equal(ClockSelectParkWaitAction.Enqueue, park.EvaluateWait(0, waitAlreadyCompleted: true));

        park = park.ExitPark();
        Assert.Equal(ClockSelectParkWaitAction.Enqueue, park.EvaluateWait(0, waitAlreadyCompleted: false));

        (park, var failedFirst) = park.Dispose();
        Assert.True(failedFirst);
        var (_, failedSecond) = park.Dispose();
        Assert.False(failedSecond);

        Assert.Equal(ClockSelectParkWaitAction.FaultDisposed, park.EvaluateWait(long.MinValue, waitAlreadyCompleted: false));
        var (_, genAfterDispose) = park.EnterPark();
        Assert.Null(genAfterDispose);
    }

    [Fact]
    public void PropertyTest_RandomCommandSequences_PreserveProtocolInvariants()
    {
        Gen.Int[0, 15].Array[1, 60].Sample(commands =>
        {
            var s = ClockSelectState.Initial;
            long expectedRunId = 0;

            foreach (var cmd in commands)
            {
                var prev = s;
                switch (cmd)
                {
                    case 0:
                        (s, _) = ClockSelectProtocol.BeginRun(s, TimeSpan.Zero, false, false);
                        expectedRunId++;
                        Assert.Equal(expectedRunId, s.RunId);
                        break;
                    case 1:
                        (s, _) = ClockSelectProtocol.BeginRun(s, OneSecond, true, false);
                        expectedRunId++;
                        Assert.Equal(expectedRunId, s.RunId);
                        break;
                    case 2:
                        (s, _) = ClockSelectProtocol.BeginRun(s, TimeSpan.Zero, false, true);
                        expectedRunId++;
                        Assert.Equal(expectedRunId, s.RunId);
                        break;
                    case 3:
                        (s, _) = ClockSelectProtocol.OnFrameOffer(s, s.Disposed, s.HasSeekFloor, admitted: true);
                        break;
                    case 4:
                        (s, _) = ClockSelectProtocol.OnFrameOffer(s, s.Disposed, s.HasSeekFloor, admitted: false);
                        break;
                    case 5:
                        (s, _) = ClockSelectProtocol.BeginFlush(s, s.Disposed, 2);
                        break;
                    case 6:
                        if (s.ActiveFlushes > 0)
                            (s, _) = ClockSelectProtocol.CompleteFlush(s, s.Disposed);
                        break;
                    case 7:
                        (s, _) = ClockSelectProtocol.Pause(s);
                        break;
                    case 8:
                        (s, _) = ClockSelectProtocol.Resume(s);
                        break;
                    case 9:
                        (s, _, _) = ClockSelectProtocol.RequestStillFrame(s);
                        break;
                    case 10:
                        (s, _, _) = ClockSelectProtocol.RequestFirstFrame(s, bufferEmpty: true);
                        break;
                    case 11:
                        (s, _) = ClockSelectProtocol.PlayStillRun(s);
                        break;
                    case 12:
                        (s, _) = ClockSelectProtocol.SignalInputComplete(s, bufferEmpty: true, TwoSeconds);
                        break;
                    case 13:
                        (s, _) = ClockSelectProtocol.ReleaseSeekSettle(s, s.RunId - 1);
                        break;
                    case 14:
                        (s, _, _) = ClockSelectProtocol.CompleteArrivalWait(s, timedOut: true, bufferEmpty: true);
                        break;
                    default:
                        (s, _) = ClockSelectProtocol.BeginDispose(s);
                        break;
                }

                AssertInvariants(s);
                if (prev.Disposed)
                {
                    Assert.True(s.Disposed);
                    Assert.Equal(prev.RecheckGeneration, s.RecheckGeneration);
                }
            }
        });
    }

    [Fact]
    public void HoldCapFor_And_ComputePresentationLag_MatchExpectedRules()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), ClockSelectProtocol.HoldCapFor(TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(5)));
        Assert.Equal(TimeSpan.FromSeconds(8), ClockSelectProtocol.HoldCapFor(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5)));

        Assert.Null(ClockSelectProtocol.ComputePresentationLag(1, 2, OneSecond, TwoSeconds));
        Assert.Null(ClockSelectProtocol.ComputePresentationLag(1, 1, null, TwoSeconds));
        Assert.Equal(TimeSpan.Zero, ClockSelectProtocol.ComputePresentationLag(1, 1, TwoSeconds, OneSecond));
        Assert.Equal(OneSecond, ClockSelectProtocol.ComputePresentationLag(1, 1, OneSecond, TwoSeconds));
    }
}

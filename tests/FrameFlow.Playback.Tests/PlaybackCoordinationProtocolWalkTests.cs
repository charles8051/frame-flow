// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Media;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

public sealed class PlaybackCoordinationProtocolWalkTests
{
    private enum OpKind
    {
        BeginSeek,
        PausePlaying,
        PausePaused,
        Unload,
        CompleteActive,
        CancelActive,
        FaultActive,
        CompleteStale,
        Malformed,
        SelectOff,
        SelectOne,
        SelectAll,
        Dispose,
    }

    private static readonly OpKind[] Ops = Enum.GetValues<OpKind>();

    [Fact]
    public void BfsWalk_MaintainsDrainSeekAndDisposeInvariants()
    {
        var seen = new HashSet<(SeekState, RepeatMode, bool, int, int)>();
        var queue = new Queue<(PlaybackCoordinationState State, HashSet<long> LiveDrain, long NextCmd)>();
        var start = PlaybackCoordinationState.Initial(RepeatMode.Off);
        queue.Enqueue((start, [], 1));

        while (queue.Count > 0)
        {
            var (state, liveDrain, nextCmd) = queue.Dequeue();
            var key = (
                state.SeekState,
                state.RepeatMode,
                state.ActiveSeekOperationId > 0,
                state.PendingDrain.Count(e => e.Trigger == PlaybackTrigger.Pause),
                state.PendingDrain.Count(e => e.Trigger == PlaybackTrigger.Unload)
            );
            if (!seen.Add(key) || seen.Count > 250)
                continue;

            foreach (var op in Ops)
            {
                var (next, nextLive, nextId) = ApplyOp(state, liveDrain, nextCmd, op);
                AssertInvariants(next, nextLive);
                queue.Enqueue((next, nextLive, nextId));
            }
        }

        Assert.Contains(seen, k => k.Item1 == SeekState.SeekInProgress);
        Assert.Contains(seen, k => k.Item4 > 0);
        Assert.Contains(seen, k => k.Item5 > 0);
    }

    [Fact]
    public void RandomSequences_EveryQueuedCommandSettlesExactlyOnce_AndStaleOutcomesNoOp()
    {
        Gen.Int[0, Ops.Length - 1]
            .Array[1, 32]
            .Sample(indices =>
            {
                var state = PlaybackCoordinationState.Initial(RepeatMode.Off);
                var queued = new HashSet<long>();
                var settled = new HashSet<long>();
                long nextCmd = 1;

                foreach (var index in indices)
                {
                    var op = Ops[index];
                    if (op is OpKind.CompleteStale or OpKind.Malformed)
                    {
                        var stale = op == OpKind.CompleteStale
                            ? PlaybackCoordinationProtocol.HandleSeekOutcome(
                                state,
                                state.ActiveSeekOperationId + 99,
                                wasCanceled: false,
                                hasError: false
                            )
                            : PlaybackCoordinationProtocol.HandleSeekOutcome(
                                state,
                                state.ActiveSeekOperationId,
                                wasCanceled: true,
                                hasError: true
                            );

                        Assert.Equal(state, stale.Next);
                        Assert.Empty(stale.DrainedCommands);
                        continue;
                    }

                    var (next, activeAfter, updatedCmd, drained) = StepWithDrained(state, queued, nextCmd, op);
                    foreach (var entry in drained)
                    {
                        Assert.True(settled.Add(entry.CommandId), $"Command {entry.CommandId} settled more than once.");
                    }

                    state = next;
                    queued = activeAfter;
                    nextCmd = updatedCmd;
                    AssertInvariants(state, queued);
                }

                var disposed = PlaybackCoordinationProtocol.PrepareDispose(state);
                Assert.Equal(SeekState.NotSeeking, disposed.Next.SeekState);
                Assert.Equal(0, disposed.Next.ActiveSeekOperationId);
                Assert.Empty(disposed.Next.PendingDrain);
                foreach (var entry in disposed.DrainedCommands)
                    Assert.True(settled.Add(entry.CommandId));

                Assert.Equal(queued.Order(), settled.Order());
            }, iter: 500);
    }

    [Fact]
    public void SecondPauseBehindSeek_DoesNotCancelAgain()
    {
        var seeking = PlaybackCoordinationProtocol.BeginSeek(
            PlaybackCoordinationState.Initial(),
            hasSession: true
        ).Next;

        var first = PlaybackCoordinationProtocol.RouteUserTrigger(
            seeking,
            InternalPlaybackState.Playing,
            PlaybackTrigger.Pause,
            commandId: 1,
            hasSession: true,
            hasLoadedSource: true,
            hasQueueStart: false,
            canBeginReplay: false
        );
        Assert.Equal(UserTriggerRoute.QueueBehindSeek, first.Route);
        Assert.True(first.ShouldCancelActiveSeek);
        Assert.True(first.ShouldLogCancel);
        Assert.Equal(seeking.ActiveSeekOperationId, first.CancelledOperationId);

        var second = PlaybackCoordinationProtocol.RouteUserTrigger(
            first.Next,
            InternalPlaybackState.Playing,
            PlaybackTrigger.Pause,
            commandId: 2,
            hasSession: true,
            hasLoadedSource: true,
            hasQueueStart: false,
            canBeginReplay: false
        );
        Assert.Equal(UserTriggerRoute.QueueBehindSeek, second.Route);
        Assert.False(second.ShouldCancelActiveSeek);
        Assert.False(second.ShouldLogCancel);
        Assert.Equal([1L, 2L], second.Next.PendingDrain.Select(static e => e.CommandId));
    }

    [Fact]
    public void PauseWhileAlreadyPaused_DoesNotQueueBehindSeek()
    {
        var seeking = PlaybackCoordinationProtocol.BeginSeek(
            PlaybackCoordinationState.Initial(),
            hasSession: true
        ).Next;

        var decision = PlaybackCoordinationProtocol.RouteUserTrigger(
            seeking,
            InternalPlaybackState.Paused,
            PlaybackTrigger.Pause,
            commandId: 1,
            hasSession: true,
            hasLoadedSource: true,
            hasQueueStart: false,
            canBeginReplay: false
        );

        Assert.Equal(UserTriggerRoute.FirePlaybackTrigger, decision.Route);
        Assert.Empty(decision.Next.PendingDrain);
    }

    [Fact]
    public void RouteUserTrigger_CoversEndedAndIdleRoutes()
    {
        var state = PlaybackCoordinationState.Initial();

        Assert.Equal(
            UserTriggerRoute.StartFromQueue,
            PlaybackCoordinationProtocol.RouteUserTrigger(
                state,
                InternalPlaybackState.Idle,
                PlaybackTrigger.Play,
                1,
                hasSession: false,
                hasLoadedSource: false,
                hasQueueStart: true,
                canBeginReplay: false
            ).Route
        );

        Assert.Equal(
            UserTriggerRoute.StartFromQueue,
            PlaybackCoordinationProtocol.RouteUserTrigger(
                state,
                InternalPlaybackState.Ended,
                PlaybackTrigger.Play,
                2,
                hasSession: false,
                hasLoadedSource: false,
                hasQueueStart: true,
                canBeginReplay: false
            ).Route
        );

        Assert.Equal(
            UserTriggerRoute.RejectInvalidOperation,
            PlaybackCoordinationProtocol.RouteUserTrigger(
                state,
                InternalPlaybackState.Ended,
                PlaybackTrigger.Play,
                3,
                hasSession: true,
                hasLoadedSource: true,
                hasQueueStart: false,
                canBeginReplay: false
            ).Route
        );

        Assert.Equal(
            UserTriggerRoute.ReplayFromEnded,
            PlaybackCoordinationProtocol.RouteUserTrigger(
                state,
                InternalPlaybackState.Ended,
                PlaybackTrigger.Play,
                4,
                hasSession: true,
                hasLoadedSource: true,
                hasQueueStart: false,
                canBeginReplay: true
            ).Route
        );
    }

    [Fact]
    public void EvaluateSeekRequest_CoversAllGuardsAndTransitions()
    {
        var state = PlaybackCoordinationState.Initial();

        Assert.Equal(
            SeekRequestOutcome.RejectNoSession,
            PlaybackCoordinationProtocol.EvaluateSeekRequest(
                state,
                InternalPlaybackState.Paused,
                hasSession: false,
                canFireSeekFromEnded: false,
                canSeekFromEnded: true
            ).Outcome
        );

        Assert.Equal(
            SeekRequestOutcome.RejectInvalidFromEnded,
            PlaybackCoordinationProtocol.EvaluateSeekRequest(
                state,
                InternalPlaybackState.Ended,
                hasSession: true,
                canFireSeekFromEnded: true,
                canSeekFromEnded: false
            ).Outcome
        );

        Assert.Equal(
            SeekRequestOutcome.RouteEndedThenSeek,
            PlaybackCoordinationProtocol.EvaluateSeekRequest(
                state,
                InternalPlaybackState.Ended,
                hasSession: true,
                canFireSeekFromEnded: true,
                canSeekFromEnded: true
            ).Outcome
        );

        var started = PlaybackCoordinationProtocol.EvaluateSeekRequest(
            state,
            InternalPlaybackState.Playing,
            hasSession: true,
            canFireSeekFromEnded: false,
            canSeekFromEnded: true
        );
        Assert.Equal(SeekRequestOutcome.StartSeek, started.Outcome);
        Assert.Equal(1, started.OperationId);
        Assert.False(started.CancelPreviousSeek);
        Assert.Equal(
            new SeekTransitionRecord(SeekState.NotSeeking, SeekState.SeekPending, SeekTrigger.SeekRequested),
            started.FirstTransition
        );
        Assert.Equal(
            new SeekTransitionRecord(SeekState.SeekPending, SeekState.SeekInProgress, SeekTrigger.FlushStarted),
            started.SecondTransition
        );
        Assert.Equal(SeekState.SeekInProgress, started.Next.SeekState);

        var superseding = PlaybackCoordinationProtocol.BeginSeek(started.Next, hasSession: true);
        Assert.Equal(2, superseding.OperationId);
        Assert.True(superseding.CancelPreviousSeek);
    }

    [Fact]
    public void SelectRepeatMode_CoversAllNinePairs_AndRejectsInvalidEnum()
    {
        RepeatMode[] modes = [RepeatMode.Off, RepeatMode.One, RepeatMode.All];
        foreach (var from in modes)
        {
            var initial = PlaybackCoordinationState.Initial(from);
            foreach (var to in modes)
            {
                var decision = PlaybackCoordinationProtocol.SelectRepeatMode(initial, to);
                Assert.Equal(from != to, decision.Changed);
                Assert.Equal(to, decision.Next.RepeatMode);
                Assert.Equal(to, decision.Destination);
            }
        }

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PlaybackCoordinationProtocol.SelectRepeatMode(PlaybackCoordinationState.Initial(), (RepeatMode)99)
        );
    }

    [Fact]
    public void PreSeekEndOfStream_IsDroppedAsStaleRun()
    {
        // #195: an EOS raised under run 1 must be dropped once a seek moves the session to run 2.
        var freshness = PlaybackProtocol.Freshness(
            PlaybackTrigger.LastFrameRendered,
            new TriggerOrigin(Generation: 3, Run: 1),
            new TriggerOrigin(Generation: 3, Run: 2)
        );

        Assert.Equal(TriggerFreshness.StaleRun, freshness);
    }

    private static (
        PlaybackCoordinationState Next,
        HashSet<long> LiveDrain,
        long NextCmd
    ) ApplyOp(PlaybackCoordinationState state, HashSet<long> liveDrain, long nextCmd, OpKind op)
    {
        var copy = new HashSet<long>(liveDrain);
        var (next, updatedLive, updatedCmd, drained) = StepWithDrained(state, copy, nextCmd, op);
        foreach (var entry in drained)
            updatedLive.Remove(entry.CommandId);
        return (next, updatedLive, updatedCmd);
    }

    private static (
        PlaybackCoordinationState Next,
        HashSet<long> SeenQueued,
        long NextCmd,
        IEnumerable<PendingDrainEntry> Drained
    ) StepWithDrained(PlaybackCoordinationState state, HashSet<long> seenQueued, long nextCmd, OpKind op)
    {
        var copy = new HashSet<long>(seenQueued);
        switch (op)
        {
            case OpKind.BeginSeek:
                return (PlaybackCoordinationProtocol.BeginSeek(state, hasSession: true).Next, copy, nextCmd, []);

            case OpKind.PausePlaying:
            case OpKind.PausePaused:
            case OpKind.Unload:
                var trigger = op == OpKind.Unload ? PlaybackTrigger.Unload : PlaybackTrigger.Pause;
                var playbackState = op == OpKind.PausePaused ? InternalPlaybackState.Paused : InternalPlaybackState.Playing;
                var routed = PlaybackCoordinationProtocol.RouteUserTrigger(
                    state,
                    playbackState,
                    trigger,
                    nextCmd,
                    hasSession: true,
                    hasLoadedSource: true,
                    hasQueueStart: false,
                    canBeginReplay: false
                );
                if (routed.Route == UserTriggerRoute.QueueBehindSeek)
                {
                    copy.Add(nextCmd);
                    nextCmd++;
                }
                return (routed.Next, copy, nextCmd, []);

            case OpKind.CompleteActive:
            case OpKind.CancelActive:
            case OpKind.FaultActive:
                var outcome = PlaybackCoordinationProtocol.HandleSeekOutcome(
                    state,
                    state.ActiveSeekOperationId,
                    wasCanceled: op == OpKind.CancelActive,
                    hasError: op == OpKind.FaultActive
                );
                return (outcome.Next, copy, nextCmd, outcome.DrainedCommands);

            case OpKind.CompleteStale:
                var stale = PlaybackCoordinationProtocol.HandleSeekOutcome(
                    state,
                    state.ActiveSeekOperationId + 1,
                    wasCanceled: false,
                    hasError: false
                );
                return (stale.Next, copy, nextCmd, stale.DrainedCommands);

            case OpKind.Malformed:
                var bad = PlaybackCoordinationProtocol.HandleSeekOutcome(
                    state,
                    state.ActiveSeekOperationId,
                    wasCanceled: true,
                    hasError: true
                );
                return (bad.Next, copy, nextCmd, bad.DrainedCommands);

            case OpKind.SelectOff:
            case OpKind.SelectOne:
            case OpKind.SelectAll:
                var target = op switch
                {
                    OpKind.SelectOff => RepeatMode.Off,
                    OpKind.SelectOne => RepeatMode.One,
                    _ => RepeatMode.All,
                };
                return (PlaybackCoordinationProtocol.SelectRepeatMode(state, target).Next, copy, nextCmd, []);

            case OpKind.Dispose:
                var disposed = PlaybackCoordinationProtocol.PrepareDispose(state);
                return (disposed.Next, copy, nextCmd, disposed.DrainedCommands);

            default:
                throw new ArgumentOutOfRangeException(nameof(op));
        }
    }

    private static void AssertInvariants(PlaybackCoordinationState state, HashSet<long> liveDrain)
    {
        if (state.SeekState == SeekState.NotSeeking)
        {
            Assert.Equal(0, state.ActiveSeekOperationId);
            Assert.Empty(state.PendingDrain);
        }
        else
        {
            Assert.True(state.ActiveSeekOperationId > 0);
            Assert.True(state.ActiveSeekOperationId <= state.NextSeekOperationId);
        }

        foreach (var entry in state.PendingDrain)
        {
            Assert.True(entry.Trigger is PlaybackTrigger.Pause or PlaybackTrigger.Unload);
            Assert.Contains(entry.CommandId, liveDrain);
        }
    }
}

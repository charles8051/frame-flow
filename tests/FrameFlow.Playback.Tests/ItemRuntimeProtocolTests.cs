// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Playback.Core;
using Action = FrameFlow.Playback.Core.ItemRuntimeAction;
using Input = FrameFlow.Playback.Core.ItemRuntimeInput;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// <see cref="ItemRuntimeProtocol"/>, the item runtime's core (ADR-0086, decision 2), through named
/// transcripts: the sequences the ADR and #707 and #714 describe, played as the shell would feed
/// them. <c>ItemRuntimeProtocolWalkTests</c> checks the same rules over every reachable state.
/// </summary>
public sealed class ItemRuntimeProtocolTests
{
    private static readonly TimeSpan At1 = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan At3 = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan At6 = TimeSpan.FromSeconds(6);

    private static readonly Exception Boom = new InvalidOperationException("boom");

    private const ItemWork PumpAndGraph = ItemWork.Pump | ItemWork.Graph;

    // ── A seek ──────────────────────────────────────────────────────────────

    [Fact]
    public void ASeek_StopsTheRun_WaitsForItsWork_ThenSeeksTheDemuxer_AndPlaysOnFromTheTarget()
    {
        var t = ItemRuntimeTranscript.Playing();

        var seek = t.Seek(At3);
        Assert.Empty(t.Actions); // the audio first
        Assert.Equal(new Action.PauseAudio(), t.Last.Awaited);

        t.Ok();
        Assert.Equal([new Action.SetGates(ItemGates.Closed), new Action.CancelRun(0)], t.Actions);
        Assert.Null(t.Last.Awaited); // waits for the run's work
        Assert.Equal(ItemRunStatus.Stopping, t.State.Status);
        Assert.Equal(0, t.State.Run);

        t.Ends(ItemWork.Pump);
        Assert.Empty(t.Actions);
        Assert.Null(t.Last.Awaited);
        Assert.Equal(0, t.State.Run); // the graph has not ended

        t.Ends(ItemWork.Graph);
        Assert.Equal(1, t.State.Run);
        Assert.Equal([new Action.FlushPacer()], t.Actions);
        Assert.Equal(new Action.DeactivateAudio(), t.Last.Awaited);

        Assert.Equal(new Action.SeekDemux(At3), t.Ok().Awaited);

        t.Ok();
        Assert.Equal([new Action.ResetDecoders(), new Action.SeatClocks(At3, Shared: true)], t.Actions);
        Assert.Equal(new Action.ActivateAudio(), t.Last.Awaited);

        Assert.Equal(new Action.StartRun(1, PumpAndGraph, ItemGraphPolicy.Rebuild, At3, null, HoldForSettle: true), t.Ok().Awaited);

        t.Ok();
        Assert.Equal([new Action.SetGates(ItemGates.Open)], t.Actions); // over a sink the activation left playing
        Assert.Equal(new Action.ResumeAudio(), t.Last.Awaited);

        Assert.Equal(new Action.Settle(), t.Ok().Awaited);

        t.Ok();
        Assert.Equal([new Action.CompleteCommand(seek, ItemCommandResult.Ok)], t.Actions);
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.Equal(PumpAndGraph, t.State.Pending);
    }

    [Fact]
    public void ASeekWhilePaused_ShowsItsFrame_AndThePlayAfterItGoesOnOverTheSameRun()
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Pause();
        t.OkUntilIdle();

        var seek = t.Seek(At3, clockPaused: true);
        t.OkUntilIdle(); // the audio sink pauses, and the run is stopped
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        Assert.Equal(new Action.DeactivateAudio(), t.Last.Awaited);
        var mark = t.Mark();
        t.OkUntilIdle();

        // Positioned and held: the audio sink is ready, paused. The run that starts shows one frame.
        Assert.Equal(
            [
                new Action.SeekDemux(At3),
                new Action.ResetDecoders(),
                new Action.SeatClocks(At3, Shared: true),
                new Action.ActivateAudio(),
                new Action.PauseAudio(),
                StillRun(1, At3, fromSourceStart: false),
                new Action.CompleteCommand(seek, ItemCommandResult.Ok),
                new Action.SetGates(ItemGates.Still),
                new Action.RequestStillFrame(new StillFrameRequest(1, After: null)),
            ],
            t.Since(mark)
        );

        // The frame starts before the target. Nothing moves the clocks onto it.
        var shown = StillFrameLanding.Shown(At3 - TimeSpan.FromMilliseconds(20));
        t.Answers(shown);
        Assert.Equal([new Action.LandStillFrame(seek, shown)], t.Actions);
        Assert.Null(t.Last.Awaited);

        // The run becomes a paused one, and the play resumes it as it does after a pause.
        mark = t.Mark();
        var play = t.Play(At3, clockPaused: true);
        t.OkUntilIdle();
        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Closed),
                new Action.PlayStillRun(),
                new Action.ResumeAudio(),
                new Action.ResumeClocks(),
                new Action.SetGates(ItemGates.Open),
                new Action.CompleteCommand(play, ItemCommandResult.Ok),
            ],
            t.Since(mark)
        );
        Assert.Equal(1, t.State.Run);
        Assert.Equal(PumpAndGraph, t.State.Pending);
    }

    [Theory]
    [InlineData("still looking")]
    [InlineData("no frame")]
    [InlineData("the sink failed")]
    [InlineData("its audio is gone")]
    public void APlayOverAStillRunThatIsNotComplete_StopsIt_AndPlaysARunFromTheTarget(string how)
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out var seek);
        switch (how)
        {
            case "no frame":
                t.Answers(StillFrameLanding.None);
                break;
            case "the sink failed":
                t.Answers(StillFrameLanding.Failed(Boom));
                break;
            case "its audio is gone":
                t.Send(new Input.AudioBlocks(t.State.Run));
                t.Answers(StillFrameLanding.Shown(At3));
                break;
        }

        var mark = t.Mark();
        var play = t.Play(At3, clockPaused: true);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();

        // As it leaves a seek cut short (#714).
        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Closed),
                new Action.CancelRun(1),
                new Action.PauseAudio(),
                new Action.SetGates(ItemGates.Closed),
                new Action.PauseClocks(),
                new Action.FlushPacer(),
                new Action.DeactivateAudio(),
                new Action.SeekDemux(At3),
                new Action.ResetDecoders(),
                new Action.SeatClocks(At3, Shared: true),
                new Action.ActivateAudio(),
                new Action.PauseAudio(),
                new Action.StartRun(2, PumpAndGraph, ItemGraphPolicy.Rebuild, At3, null, HoldForSettle: false),
                new Action.ResumeAudio(),
                new Action.ResumeClocks(),
                new Action.SetGates(ItemGates.Open),
                new Action.CompleteCommand(play, ItemCommandResult.Ok),
            ],
            t.Since(mark).Where(a => a is not (Action.LandStillFrame or Action.RetireStillFrame))
        );
        Assert.Equal(seek, Assert.Single(t.Landings).Command);
    }

    [Fact]
    public void ASeekThatHoldsAfterTheEnd_PausesTheClocks_AndThePlayAfterItRunsThemFromTheTarget()
    {
        // #739: an item paced by the runtime's own wallclock plays to its end, and the controller
        // freezes the position clock, which leaves the wallclock running. The seek reads the clock
        // paused and holds, pausing the clocks with the gates, so the play resumes both from the
        // target rather than from where the wallclock ran on to.
        var t = ItemRuntimeTranscript.Playing(
            ItemResources.Clock | ItemResources.Demux | ItemResources.VideoDecoder | ItemResources.Pipeline | ItemResources.Pacer
        );
        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);
        Assert.Equal([new Action.RaiseEndOfStream(0)], t.Actions);

        var mark = t.Mark();
        var seek = t.Seek(At3, clockPaused: true);
        t.OkUntilIdle();
        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Closed),
                new Action.PauseClocks(),
                new Action.CancelRun(0),
                new Action.FlushPacer(),
                new Action.SeekDemux(At3),
                new Action.ResetDecoders(),
                new Action.SeatClocks(At3, Shared: true),
                StillRun(1, At3, fromSourceStart: false),
                new Action.CompleteCommand(seek, ItemCommandResult.Ok),
                new Action.SetGates(ItemGates.Still),
                new Action.RequestStillFrame(new StillFrameRequest(1, After: null)),
            ],
            t.Since(mark)
        );
        t.Answers(StillFrameLanding.Shown(At3));

        mark = t.Mark();
        var play = t.Play(At3, clockPaused: true);
        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Closed),
                new Action.PlayStillRun(),
                new Action.ResumeClocks(),
                new Action.SetGates(ItemGates.Open),
                new Action.CompleteCommand(play, ItemCommandResult.Ok),
            ],
            t.Since(mark)
        );
    }

    // ── A still run ─────────────────────────────────────────────────────────

    private static Action.StartRun StillRun(
        int run,
        TimeSpan target,
        bool fromSourceStart,
        TimeSpan? itemStart = null,
        TimeSpan? end = null
    ) =>
        new(
            run,
            PumpAndGraph,
            ItemGraphPolicy.Rebuild,
            target,
            end,
            HoldForSettle: false,
            new StillRunStart(StillFrameBound.Covering(target), itemStart, fromSourceStart)
        );

    [Fact]
    public void AWalkThatBeganTooLate_StopsItsRun_AndStartsOneFurtherBack_WithTheClocksWhereTheyWere()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out var seek);

        var mark = t.Mark();
        t.WalkEnds(StillFrameOutcome.BeganTooLate);
        t.RunEnds();
        t.OkUntilIdle();

        // Neither the clocks nor the audio sink: the aim alone moves.
        Assert.Equal(
            [
                new Action.CancelRun(1),
                new Action.FlushPacer(),
                new Action.SeekDemux(TimeSpan.FromSeconds(2)),
                new Action.ResetDecoders(),
                StillRun(2, At3, fromSourceStart: false),
                new Action.SetGates(ItemGates.Still),
                new Action.RequestStillFrame(new StillFrameRequest(2, After: null)),
            ],
            t.Since(mark)
        );
        Assert.Empty(t.Landings);

        // The pacer's answer to the first walk's request says nothing about this one.
        t.Answers(StillFrameLanding.None, number: 1);
        t.WalkEnds(StillFrameOutcome.None, run: 1);
        Assert.Empty(t.Landings);

        mark = t.Mark();
        t.WalkEnds(StillFrameOutcome.BeganTooLate);
        t.RunEnds();
        t.OkUntilIdle();
        Assert.Contains(new Action.SeekDemux(TimeSpan.Zero), t.Since(mark));
        Assert.Contains(StillRun(3, At3, fromSourceStart: true), t.Since(mark));

        t.Answers(StillFrameLanding.Shown(At1));
        Assert.Equal([(seek, StillFrameLanding.Shown(At1))], t.Landings);
    }

    [Fact]
    public void AWalkOverFramesWithNoTime_LandsWithNone_RatherThanWalkingBackOverMoreOfThem()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out var seek);

        t.WalkEnds(StillFrameOutcome.BeganTooLate, onlyUntimed: true);

        Assert.Equal([new Action.LandStillFrame(seek, StillFrameLanding.None)], t.Actions);
        Assert.Null(t.Last.Awaited);
    }

    [Fact]
    public void AWalkThatEndsBeforeItsStartComesBack_IsActedOnWhenItDoes()
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Pause();
        t.OkUntilIdle();
        var seek = t.Seek(At3, clockPaused: true);
        t.Ok();
        t.RunEnds();
        while (t.Last.Awaited is not Action.StartRun)
            t.Ok();

        t.WalkEnds(StillFrameOutcome.None);
        Assert.Empty(t.Actions);

        t.Ok();
        Assert.Equal(
            [
                new Action.CompleteCommand(seek, ItemCommandResult.Ok),
                new Action.SetGates(ItemGates.Still),
                new Action.LandStillFrame(seek, StillFrameLanding.None),
            ],
            t.Actions
        );
    }

    [Fact]
    public void TheEndOfAStillRun_IsHeld_AndRaisedOnceTheItemPlays()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out _);
        t.Answers(StillFrameLanding.Shown(At3));

        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);
        Assert.Equal(0, t.Count<Action.RaiseEndOfStream>());

        var play = t.Play(At3, clockPaused: true);
        Assert.Equal(0, t.Count<Action.RaiseEndOfStream>());
        t.Ok(); // the audio sink resumes
        Assert.Equal(
            [
                new Action.ResumeClocks(),
                new Action.SetGates(ItemGates.Open),
                new Action.RaiseEndOfStream(1),
                new Action.CompleteCommand(play, ItemCommandResult.Ok),
            ],
            t.Actions
        );

        // An ordinary pause and play afterwards raise nothing more.
        t.Pause();
        t.OkUntilIdle();
        t.Play(At3, clockPaused: true);
        t.OkUntilIdle();
        Assert.Equal(1, t.Count<Action.RaiseEndOfStream>());
    }

    [Fact]
    public void AStillRunThatEndsAfterThePlay_RaisesItsEndAsItComes()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out _);
        t.Answers(StillFrameLanding.Shown(At3));
        t.Play(At3, clockPaused: true);
        t.OkUntilIdle();
        Assert.Equal(0, t.Count<Action.RaiseEndOfStream>());

        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);
        Assert.Equal([new Action.RaiseEndOfStream(1)], t.Actions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AResumeOverAStillRunThatIsCutShort_LeavesAPausedRun_WhichTheNextPlayResumes(bool cancelled)
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out _);
        t.Answers(StillFrameLanding.Shown(At3));

        var play = t.Play(At3, clockPaused: true);

        // The end comes as the audio sink resumes, and the resume then goes no further.
        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);
        if (cancelled)
            t.Cancelled();
        else
            t.Fails(Boom);
        Assert.Equal([cancelled ? ItemCommandResult.Cancelled : ItemCommandResult.Failed(Boom)], t.ResultsOf(play));
        Assert.Equal(ItemGates.Closed, t.State.Gates);
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.Equal(0, t.Count<Action.RaiseEndOfStream>());

        // It is paused as after any pause: the next play resumes the run, and hears of its end.
        var mark = t.Mark();
        var again = t.Play(At3, clockPaused: true);
        t.OkUntilIdle();
        Assert.Equal(
            [
                new Action.ResumeAudio(),
                new Action.ResumeClocks(),
                new Action.SetGates(ItemGates.Open),
                new Action.RaiseEndOfStream(1),
                new Action.CompleteCommand(again, ItemCommandResult.Ok),
            ],
            t.Since(mark)
        );
    }

    [Fact]
    public void ASeekAfterAResumeWasCutShort_StopsTheRunLikeAnyOther_AndItsEndIsForgotten()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out _);
        t.Answers(StillFrameLanding.Shown(At3));
        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);
        t.Play(At3, clockPaused: true);
        t.Cancelled();

        t.Seek(At6, clockPaused: true);
        t.OkUntilIdle();
        t.Answers(StillFrameLanding.Shown(At6));
        t.Play(At6, clockPaused: true);
        t.OkUntilIdle();

        Assert.Equal(2, t.State.Run);
        Assert.Equal(ItemGates.Open, t.State.Gates);
        Assert.Equal(0, t.Count<Action.RaiseEndOfStream>());
    }

    [Fact]
    public void ADisposeAsAPlayResumesOverAStillRun_OpensNoGate()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out _);
        t.Answers(StillFrameLanding.Shown(At3));
        var play = t.Play(At3, clockPaused: true);
        t.Dispose();
        t.Ok();

        // The buffer held at the audio gate would race the cancellation to the sink.
        Assert.Equal([new Action.CompleteCommand(play, ItemCommandResult.Cancelled), new Action.CancelRun(1)], t.Actions);
        Assert.Equal(ItemGates.Closed, t.State.Gates);
        t.RunEnds();
        Assert.Equal(1, t.Count<Action.CompleteDispose>());
    }

    [Fact]
    public void ASeekBeforeTheFirstPlay_ShowsItsFrame_AndTheFirstPlayGoesOnOverTheSameRun()
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();

        var mark = t.Mark();
        var seek = t.Seek(At3);
        t.OkUntilIdle();
        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Closed),
                new Action.FlushPacer(),
                new Action.SeekDemux(At3),
                new Action.ResetDecoders(),
                new Action.SeatClocks(At3, Shared: true),
                StillRun(1, At3, fromSourceStart: false),
                new Action.CompleteCommand(seek, ItemCommandResult.Ok),
                new Action.SetGates(ItemGates.Still),
                new Action.RequestStillFrame(new StillFrameRequest(1, After: null)),
            ],
            t.Since(mark)
        );
        Assert.False(t.State.Played);
        Assert.False(t.State.AudioActive);

        var shown = StillFrameLanding.Shown(At3 - TimeSpan.FromMilliseconds(20));
        t.Answers(shown);
        Assert.Equal([(seek, shown)], t.Landings);

        // The start-up of a first play, over the run that is there: the clocks are seated on the target and
        // the audio sink is activated before the gates open.
        mark = t.Mark();
        var play = t.Play(At3);
        t.OkUntilIdle();
        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Closed),
                new Action.PlayStillRun(),
                new Action.SeatBaseline(At3),
                new Action.ActivateAudio(),
                new Action.StartClocks(At3),
                new Action.SetGates(ItemGates.Open),
                new Action.CompleteCommand(play, ItemCommandResult.Ok),
            ],
            t.Since(mark)
        );
        Assert.True(t.State.Played);
        Assert.Equal(1, t.State.Run);
        Assert.Equal(PumpAndGraph, t.State.Pending);
    }

    [Fact]
    public void AFirstPlayBeforeThePausedSeeksFrameHasLanded_StartsARunFromTheTarget()
    {
        var t = StillBeforeTheFirstPlay(out var seek);

        var mark = t.Mark();
        t.Play(At3);
        t.RunEnds();
        t.OkUntilIdle();
        Assert.Contains(new Action.SeatBaseline(At3), t.Since(mark));
        Assert.Contains(new Action.StartClocks(At3), t.Since(mark));
        Assert.True(t.State.Played);
        Assert.Equal(2, t.State.Run);
        Assert.Equal(ItemGates.Open, t.State.Gates);
        Assert.Equal([(seek, StillFrameLanding.Superseded)], t.Landings);
    }

    [Fact]
    public void TheEndOfAStillRunBeforeTheFirstPlay_IsHeld_AndRaisedByThatPlay()
    {
        var t = StillBeforeTheFirstPlay(out _);
        t.Answers(StillFrameLanding.Shown(At3));
        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);

        var play = t.Play(At3);
        Assert.Equal(0, t.Count<Action.RaiseEndOfStream>());
        t.Ok(); // the audio sink activates
        Assert.Equal(
            [
                new Action.StartClocks(At3),
                new Action.SetGates(ItemGates.Open),
                new Action.RaiseEndOfStream(1),
                new Action.CompleteCommand(play, ItemCommandResult.Ok),
            ],
            t.Actions
        );

        t.Pause();
        t.OkUntilIdle();
        t.Play(At3, clockPaused: true);
        t.OkUntilIdle();
        Assert.Equal(1, t.Count<Action.RaiseEndOfStream>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFirstPlayOverAStillRunThatIsCutShort_LeavesTheRunBehindItsGates_ForTheNextPlay(bool cancelled)
    {
        var t = StillBeforeTheFirstPlay(out _);
        t.Answers(StillFrameLanding.Shown(At3));
        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);

        t.Play(At3);
        if (cancelled)
            t.Cancelled();
        else
            t.Fails(Boom);
        Assert.False(t.State.Played);
        Assert.Equal(ItemGates.Closed, t.State.Gates);
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.Equal(0, t.Count<Action.StartClocks>());
        Assert.Equal(0, t.Count<Action.RaiseEndOfStream>());

        t.Play(At3);
        t.OkUntilIdle();
        Assert.True(t.State.Played);
        Assert.Equal(1, t.State.Run);
        Assert.Equal(1, t.Count<Action.StartClocks>());
        Assert.Equal(1, t.Count<Action.RaiseEndOfStream>());
    }

    // Opened, and sought to 3 s before anything has played: the pacer has been asked for the frame.
    private static ItemRuntimeTranscript StillBeforeTheFirstPlay(out int seek)
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();
        seek = t.Seek(At3);
        t.OkUntilIdle();
        Assert.NotNull(t.State.Still!.Delivery);
        return t;
    }

    [Fact]
    public void ACommandDuringAWalkBack_CutsItsActionShort_AndIsCarriedOutOnceThatEnds()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out var first);
        t.WalkEnds(StillFrameOutcome.BeganTooLate);
        t.RunEnds();
        Assert.Equal(new Action.SeekDemux(TimeSpan.FromSeconds(2)), t.Last.Awaited);

        var second = t.Seek(At6, clockPaused: true);
        Assert.Equal(
            [
                new Action.LandStillFrame(first, StillFrameLanding.Superseded),
                new Action.SetGates(ItemGates.Closed),
                new Action.CutWalkShort(),
            ],
            t.Actions
        );
        Assert.Null(t.Last.Awaited);
        Assert.Empty(t.ResultsOf(second));

        t.Cancelled();
        t.OkUntilIdle();
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(second));
        t.Answers(StillFrameLanding.Shown(At6));
        Assert.Equal([(first, StillFrameLanding.Superseded), (second, StillFrameLanding.Shown(At6))], t.Landings);
    }

    [Fact]
    public void ASeekCancelledWhileItWaitsForAWalkBack_AnswersItsRequest_ThoughItNeverBegan()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out var first);
        t.WalkEnds(StillFrameOutcome.BeganTooLate);
        t.RunEnds();

        var second = t.Seek(At6, clockPaused: true);
        t.CallerCancels(second);

        Assert.Equal([ItemCommandResult.Cancelled], t.ResultsOf(second));
        Assert.Equal([(first, StillFrameLanding.Superseded), (second, StillFrameLanding.Superseded)], t.Landings);
        t.Cancelled();
        Assert.False(t.State.IsBusy);
    }

    [Fact]
    public void ADisposeWhileAWalkBackStartsItsRun_WaitsForTheStart_AndStopsWhatItStarted()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out var seek);
        t.WalkEnds(StillFrameOutcome.BeganTooLate);
        t.RunEnds();
        t.Ok();
        Assert.IsType<Action.StartRun>(t.Last.Awaited);

        t.Dispose();
        Assert.Equal([(seek, StillFrameLanding.Superseded)], t.Landings);
        Assert.Equal(0, t.Count<Action.CompleteDispose>());

        t.Ok();
        Assert.Contains(new Action.CancelRun(2), t.Actions);
        t.RunEnds();
        Assert.Equal(1, t.Count<Action.CompleteDispose>());
        Assert.Single(t.Landings);
    }

    [Fact]
    public void AWalkBackWhoseSeekFails_LandsWithTheFailure_AndAPlayRepositions()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out var seek);
        t.WalkEnds(StillFrameOutcome.BeganTooLate);
        t.RunEnds();

        t.Fails(Boom);
        Assert.Equal([(seek, StillFrameLanding.Failed(Boom))], t.Landings);
        Assert.Equal(ItemGates.Closed, t.State.Gates);

        var mark = t.Mark();
        t.Play(At3, clockPaused: true);
        t.OkUntilIdle();
        Assert.Contains(new Action.SeekDemux(At3), t.Since(mark));
        Assert.Equal(ItemGates.Open, t.State.Gates);
    }

    [Fact]
    public void AFaultInAStillRun_IsReported_AndItsRequestFailsWithIt()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out var seek);

        t.Ends(ItemWork.Graph, ItemWorkEnding.Faulted, Boom);

        Assert.Equal(
            [
                new Action.ReportFault(1, ItemWork.Graph, Boom),
                new Action.LandStillFrame(seek, StillFrameLanding.Failed(Boom)),
                new Action.RetireStillFrame(),
                new Action.SetGates(ItemGates.Closed),
                new Action.CancelRun(1),
            ],
            t.Actions
        );
    }

    [Fact]
    public void ACallerThatCancelsAsTheStillRunStarts_IsCancelled_AndTheFrameIsShownAllTheSame()
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Pause();
        t.OkUntilIdle();
        var seek = t.Seek(At3, clockPaused: true);
        t.Ok();
        t.RunEnds();
        while (t.Last.Awaited is not Action.StartRun)
            t.Ok();

        t.CallerCancels(seek);
        t.Ok();
        Assert.Equal([ItemCommandResult.Cancelled], t.ResultsOf(seek));

        t.Answers(StillFrameLanding.Shown(At3));
        Assert.Equal([(seek, StillFrameLanding.Shown(At3))], t.Landings);
    }

    [Fact]
    public void ARewindWhilePaused_HoldsWithNoRun_AndEndsTheStillRunBeforeIt()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out var seek);

        t.Rewind(At6, clockPaused: true);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();

        Assert.Equal([(seek, StillFrameLanding.Superseded)], t.Landings);
        Assert.Null(t.State.Still);
        Assert.Equal(ItemRunStatus.Idle, t.State.Status);
        Assert.Equal(ItemGates.Closed, t.State.Gates);
    }

    [Fact]
    public void AStillRunInAClip_SelectsWithinIt()
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize(At1, At6);
        t.Opened();
        t.OkUntilIdle();

        var mark = t.Mark();
        t.Seek(At3);
        t.OkUntilIdle();

        Assert.Contains(StillRun(2, At3, fromSourceStart: false, itemStart: At1, end: At6), t.Since(mark));
    }

    [Theory]
    [InlineData(true, false, true)] // an attached picture
    [InlineData(true, true, false)] // no sink for the video
    [InlineData(false, false, false)] // no video
    public void APausedSeekWithNoMovingVideoToShow_HoldsWithNoRun_AndLandsWithNone(bool video, bool movingVideo, bool pacer)
    {
        var resources =
            ItemRuntimeTranscript.AudioAndVideo
            & ~(video ? ItemResources.None : ItemResources.VideoDecoder)
            & ~(pacer ? ItemResources.None : ItemResources.Pacer);
        var t = ItemRuntimeTranscript.Playing(resources, movingVideo: movingVideo);
        t.Pause();
        t.OkUntilIdle();

        var seek = t.Seek(At3, clockPaused: true);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();

        Assert.Equal(ItemRunStatus.Idle, t.State.Status);
        Assert.Equal(ItemGates.Closed, t.State.Gates);
        Assert.Equal([(seek, StillFrameLanding.None)], t.Landings);
    }

    [Fact]
    public void ASeekThatPlaysOn_AsksForNoFrame()
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Seek(At3);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();
        Assert.Empty(t.Landings);
        Assert.Equal(0, t.Count<Action.RequestStillFrame>());
    }

    // ── A pause before the first frame ──────────────────────────────────────

    // The audio sink is the item's clock, so the runtime owns none.
    private const ItemResources AudioMasters = ItemRuntimeTranscript.AudioAndVideo & ~ItemResources.Clock;

    private const ItemResources VideoAlone = ItemRuntimeTranscript.AudioAndVideo & ~ItemResources.AudioDecoder;

    [Fact]
    public void APauseBeforeAPlayingSeeksFirstFrame_ShowsThatFrame_FromTheRunsStart_WhereAWallclockMasters()
    {
        var t = PlayingFrom(At3, ItemRuntimeTranscript.AudioAndVideo);

        var mark = t.Mark();
        var pause = t.Pause(clock: At6, frameShown: false);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();

        // Paused first, then the steps of a paused seek.
        Assert.Equal(
            [
                new Action.PauseAudio(),
                new Action.SetGates(ItemGates.Closed),
                new Action.PauseClocks(),
                new Action.CancelRun(1),
                new Action.FlushPacer(),
                new Action.DeactivateAudio(),
                new Action.SeekDemux(At3),
                new Action.ResetDecoders(),
                new Action.SeatClocks(At3, Shared: true),
                new Action.ActivateAudio(),
                new Action.PauseAudio(),
                StillRun(2, At3, fromSourceStart: false),
                new Action.CompleteCommand(pause, ItemCommandResult.Ok),
                new Action.SetGates(ItemGates.Still),
                new Action.RequestStillFrame(new StillFrameRequest(t.State.LastDelivery, After: null)),
            ],
            t.Since(mark)
        );
    }

    [Fact]
    public void APauseJustAfterTheFirstPlay_ShowsTheItemsFirstFrame()
    {
        var t = ItemRuntimeTranscript.Playing(VideoAlone);

        var pause = t.Pause(clock: TimeSpan.FromMilliseconds(5), frameShown: false);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();

        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(pause));
        Assert.Equal(StillFrameBound.Covering(TimeSpan.Zero), t.State.Still!.Bound);
        Assert.Equal(ItemGates.Still, t.State.Gates);
        t.Answers(StillFrameLanding.Shown(TimeSpan.Zero));
        Assert.Empty(t.Landings); // nobody asked for it by number
    }

    [Fact]
    public void WhereTheAudioMastersTheClock_ThePausesFrameIsTheOneAtThePosition_WhichStays()
    {
        // A gap in the video, or its end: the audio has played for seconds since the seek, and no
        // frame of this run has come. The clock has moved on while the audio sink paused.
        var t = PlayingFrom(At1, AudioMasters);
        t.Pause(clock: At3, frameShown: false);
        Assert.Equal(new Action.PauseAudio(), t.Last.Awaited);

        var mark = t.Mark();
        t.Send(new Input.Performed(ItemActionOutcome.Ok) { Progress = new ItemRunProgress(At6, ShownAt: null) });
        t.RunEnds();
        t.OkUntilIdle();

        Assert.Equal([new Action.SeatClocks(At6, Shared: true)], t.Since(mark).OfType<Action.SeatClocks>());
        Assert.Contains(StillRun(2, At6, fromSourceStart: false), t.Since(mark));

        // The play goes on over the still run, so no sound is played again.
        t.Answers(StillFrameLanding.Shown(At1));
        mark = t.Mark();
        t.Play(At6, clockPaused: true);
        t.OkUntilIdle();
        Assert.Contains(new Action.PlayStillRun(), t.Since(mark));
        Assert.Empty(t.Since(mark).OfType<Action.SeekDemux>());
        Assert.Empty(t.Since(mark).OfType<Action.SeatClocks>());
    }

    [Fact]
    public void WhereTheAudioMastersTheClock_ThePausesFrameIsNeverBeforeTheRunsStart()
    {
        // The clock can read short of the target: it stands wherever the app's clock puts it.
        var t = PlayingFrom(At3, AudioMasters);
        t.Pause(clock: At1, frameShown: false);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();
        Assert.Equal(StillFrameBound.Covering(At3), t.State.Still!.Bound);
    }

    [Fact]
    public void AFrameShownWhileTheAudioPauses_LeavesAnOrdinaryPause()
    {
        var t = PlayingFrom(At3, AudioMasters);
        var pause = t.Pause(clock: At3, frameShown: false);
        t.Send(new Input.Performed(ItemActionOutcome.Ok) { Progress = new ItemRunProgress(At3, ShownAt: At3) });
        AssertPausedOverItsRun(t, pause);
    }

    [Theory]
    [InlineData("a frame shown")]
    [InlineData("a source that cannot seek")]
    [InlineData("no moving video")]
    [InlineData("a run that has ended")]
    [InlineData("past the item's end")]
    public void APauseThatOwesNoFrame_LeavesTheRunItFound(string why)
    {
        var t = PlayingFrom(
            At1,
            AudioMasters,
            movingVideo: why != "no moving video",
            canSeek: why != "a source that cannot seek",
            end: why == "past the item's end" ? At3 : null
        );
        if (why == "a run that has ended")
        {
            t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
            t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);
        }

        var pause = t.Pause(clock: At3, frameShown: why == "a frame shown");
        t.OkUntilIdle();
        AssertPausedOverItsRun(t, pause);
    }

    [Fact]
    public void APauseAfterASeekCutBeforeItsCommit_KeepsTheOldPosition_AndStartsNothing()
    {
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);
        t.Ok(); // the run is stopped, and nothing has been positioned
        t.CallerCancels(seek);

        var mark = t.Mark();
        var pause = t.Pause(clock: At1, frameShown: true);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();

        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(pause));
        Assert.Null(t.State.Still);
        Assert.Empty(t.Since(mark).OfType<Action.SeatClocks>());
        Assert.Empty(t.Since(mark).OfType<Action.StartRun>());
    }

    [Fact]
    public void APauseAfterASeekThatCommittedAndStartedNoRun_ShowsTheTargetsFrame()
    {
        var t = ItemRuntimeTranscript.Playing(VideoAlone);
        t.Seek(At3);
        t.RunEnds();
        Assert.Equal(new Action.SeekDemux(At3), t.Last.Awaited);
        t.Ok(); // committed
        Assert.IsType<Action.StartRun>(t.Last.Awaited);
        t.Fails(Boom);
        Assert.Equal(ItemRunStatus.Idle, t.State.Status);

        t.Pause(clock: At3, frameShown: false);
        t.OkUntilIdle();
        Assert.Equal(StillFrameBound.Covering(At3), t.State.Still!.Bound);
        Assert.Equal(ItemGates.Still, t.State.Gates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASecondPause_StartsNoOtherStillRun(bool landed)
    {
        var t = PlayingFrom(At3, ItemRuntimeTranscript.AudioAndVideo);
        t.Pause(clock: At3, frameShown: false);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();
        if (landed)
            t.Answers(StillFrameLanding.Shown(At3));

        var before = t.State;
        var second = t.Pause(clock: At3, frameShown: false);
        Assert.Equal([new Action.CompleteCommand(second, ItemCommandResult.Ok)], t.Actions);
        Assert.Null(t.Last.Awaited);
        Assert.Equal(before, t.State);
    }

    [Fact]
    public void APausesFrameThatCannotBeReached_IsReported_AndThePauseCompletes()
    {
        var t = PlayingFrom(At3, VideoAlone);
        var pause = t.Pause(clock: At3, frameShown: false);
        t.RunEnds();
        Assert.Equal(new Action.SeekDemux(At3), t.Last.Awaited);

        t.Fails(Boom);
        Assert.Equal(
            [new Action.ReportStillFailed(Boom), new Action.CompleteCommand(pause, ItemCommandResult.Ok)],
            t.Actions
        );
        Assert.Null(t.State.Still);
        Assert.False(t.State.Faulted);
        Assert.Equal(ItemGates.Closed, t.State.Gates);

        // The next play positions the item again.
        var mark = t.Mark();
        t.Play(At3, clockPaused: true);
        t.OkUntilIdle();
        Assert.Contains(new Action.SeekDemux(At3), t.Since(mark));
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APauseCutShortOnItsWayToTheFrame_LeavesTheItemPaused_AndStartsNoRun(bool dispose)
    {
        var t = PlayingFrom(At3, VideoAlone);
        var pause = t.Pause(clock: At3, frameShown: false);
        var mark = t.Mark();
        if (dispose)
            t.Dispose();
        else
            t.CallerCancels(pause);
        t.RunEnds();
        t.OkUntilIdle();

        Assert.Equal(ItemCommandOutcome.Cancelled, Assert.Single(t.ResultsOf(pause)).Outcome);
        Assert.Empty(t.Since(mark).OfType<Action.StartRun>());
        Assert.Empty(t.Since(mark).OfType<Action.ReportStillFailed>());
        Assert.Equal(ItemGates.Closed, t.State.Gates);
        Assert.Equal(dispose ? ItemRuntimePhase.Disposed : ItemRuntimePhase.Open, t.State.Phase);
    }

    private static ItemRuntimeTranscript PlayingFrom(
        TimeSpan target,
        ItemResources resources,
        bool movingVideo = true,
        bool canSeek = true,
        TimeSpan? end = null
    )
    {
        var t = ItemRuntimeTranscript.Playing(resources, movingVideo: movingVideo, canSeek: canSeek, end: end);
        t.Seek(target);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.Equal(1, t.State.Run);
        return t;
    }

    private static void AssertPausedOverItsRun(ItemRuntimeTranscript t, int pause)
    {
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(pause));
        Assert.Null(t.State.Still);
        Assert.Equal(1, t.State.Run);
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.Equal(ItemGates.Closed, t.State.Gates);
        Assert.IsType<Action.PauseClocks>(t.Actions[^2]);
    }

    // ── A seek whose caller waits for its frame ─────────────────────────────

    [Fact]
    public void ASeekThatPlaysOn_IsAnsweredByItsRunsFirstFrame_AskedForBeforeTheGatesOpen()
    {
        var t = ItemRuntimeTranscript.AwaitingFirstFrame(At3, out var seek);
        var asked = Assert.Single(t.All.OfType<Action.RequestFirstFrame>());
        var all = t.All.ToList();
        var at = all.IndexOf(asked);
        Assert.Equal(new Action.SetGates(ItemGates.Open), all[at + 1]);
        Assert.IsType<Action.StartRun>(all[at - 1]);
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(seek));
        Assert.Empty(t.Landings); // the seek does not wait for the frame

        t.Answers(StillFrameLanding.Shown(At3));

        Assert.Equal([(seek, StillFrameLanding.Shown(At3))], t.Landings);
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.Null(t.State.OpenRequest);
        Assert.Null(t.State.FirstFrame);
    }

    [Fact]
    public void ASeekThatPlaysOn_ForACallerThatDoesNotWait_AsksForNothing()
    {
        var t = PlayingFrom(At3, ItemRuntimeTranscript.AudioAndVideo);
        Assert.Empty(t.All.OfType<Action.RequestFirstFrame>());
        Assert.Empty(t.Landings);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASeekThatPlaysOn_WithNoVideoToShow_IsAnsweredWithNoneAsItEnds(bool picture)
    {
        var t = picture
            ? ItemRuntimeTranscript.Playing(movingVideo: false)
            : ItemRuntimeTranscript.Playing(ItemResources.Demux | ItemResources.AudioDecoder | ItemResources.Pipeline);
        var seek = t.Seek(At3, wantsFrame: true);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();

        Assert.Equal([(seek, StillFrameLanding.None)], t.Landings);
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(seek));
        Assert.Empty(t.All.OfType<Action.RequestFirstFrame>());
    }

    [Fact]
    public void APauseBeforeTheFirstFrame_TakesTheRequestToItsStillRun()
    {
        var t = ItemRuntimeTranscript.AwaitingFirstFrame(At3, out var seek);
        var ofTheRun = t.State.FirstFrame!.Value;
        var pause = t.Pause(clock: At3, frameShown: false);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(pause));
        Assert.Equal(1, t.Count<Action.RetireStillFrame>());

        t.Answers(StillFrameLanding.Shown(At3), ofTheRun); // on its way as it was retired
        Assert.Empty(t.Landings);

        t.Answers(StillFrameLanding.Shown(At3));
        Assert.Equal([(seek, StillFrameLanding.Shown(At3))], t.Landings);
    }

    [Fact]
    public void APauseAsTheSinkTakesTheFirstFrame_LeavesTheAnswerToIt()
    {
        var t = ItemRuntimeTranscript.AwaitingFirstFrame(At3, out var seek);
        t.Pause(clock: At3, frameShown: true);
        t.OkUntilIdle();
        Assert.Empty(t.Landings);
        Assert.Equal(0, t.Count<Action.RetireStillFrame>());

        t.Answers(StillFrameLanding.Shown(At3));
        Assert.Equal([(seek, StillFrameLanding.Shown(At3))], t.Landings);
    }

    [Fact]
    public void APauseThatCannotShowTheFrame_SupersedesTheRequest()
    {
        // No still run can start on a source that cannot seek, and the run that plays is held.
        var t = ItemRuntimeTranscript.Playing(canSeek: false);
        var seek = t.Seek(At3, wantsFrame: true);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();
        Assert.NotNull(t.State.FirstFrame);

        t.Pause(clock: At3, frameShown: false);
        t.OkUntilIdle();

        Assert.Equal([(seek, StillFrameLanding.Superseded)], t.Landings);
        Assert.Null(t.State.Still);
    }

    [Fact]
    public void ASeekCutShortByAPauseOnceItHasCommitted_IsAnsweredByThePausesFrame()
    {
        // The controller cancels the seek, then sends the pause once it has ended.
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3, wantsFrame: true);
        t.OkUntilIdle();
        t.RunEnds();
        while (t.Last.Awaited is not Action.ActivateAudio)
            t.Ok();
        t.CallerCancels(seek); // the position has moved, and the run has yet to start
        t.Ok();
        Assert.Equal([ItemCommandResult.Cancelled], t.ResultsOf(seek));
        Assert.Empty(t.Landings);

        t.Pause(clock: At3, frameShown: false);
        t.OkUntilIdle();
        t.Answers(StillFrameLanding.Shown(At3));

        Assert.Equal([(seek, StillFrameLanding.Shown(At3))], t.Landings);
    }

    [Fact]
    public void ASeekCutShortBeforeItHasCommitted_IsSuperseded()
    {
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3, wantsFrame: true);
        t.Ok(); // the audio has paused, and the run is stopping
        t.CallerCancels(seek);

        Assert.Equal([(seek, StillFrameLanding.Superseded)], t.Landings);
    }

    [Theory]
    [InlineData("play")]
    [InlineData("seek")]
    [InlineData("rewind")]
    [InlineData("dispose")]
    public void WhateverMovesOnBeforeTheFirstFrame_SupersedesTheRequest(string next)
    {
        var t = ItemRuntimeTranscript.AwaitingFirstFrame(At3, out var seek);
        switch (next)
        {
            case "play":
                t.Play(At3);
                break;
            case "seek":
                t.Seek(At6);
                break;
            case "rewind":
                t.Rewind();
                break;
            default:
                t.Dispose();
                break;
        }

        Assert.Equal([(seek, StillFrameLanding.Superseded)], t.Landings);
        Assert.Equal(1, t.Count<Action.RetireStillFrame>());
    }

    [Fact]
    public void AFaultBeforeTheFirstFrame_FailsTheRequest()
    {
        var t = ItemRuntimeTranscript.AwaitingFirstFrame(At3, out var seek);
        var error = new InvalidOperationException("The graph broke.");
        t.Ends(ItemWork.Graph, ItemWorkEnding.Faulted, error);

        Assert.Equal([(seek, StillFrameLanding.Failed(error))], t.Landings);
    }

    [Fact]
    public void ASeekThatIsRefused_IsAnswered_AndLeavesTheRequestThatIsOpen()
    {
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3, wantsFrame: true); // its audio pause is under way
        var refused = t.Seek(At6, wantsFrame: true);
        Assert.Equal([ItemCommandResult.Refused(ItemRefusal.Busy)], t.ResultsOf(refused));
        Assert.Equal([(refused, StillFrameLanding.Failed(null))], t.Landings);
        Assert.Equal(seek, t.State.OpenRequest);

        t.Dispose();
        var late = t.Seek(At6, wantsFrame: true);
        Assert.Contains((late, StillFrameLanding.Superseded), t.Landings);
    }

    // ── Superseding seeks coalesce ──────────────────────────────────────────

    [Fact]
    public void ASeekSupersedingOneDuringTheUnwind_WaitsForTheSameStop_AndTheFirstCompletesCancelled()
    {
        var t = ItemRuntimeTranscript.Playing();
        var first = t.Seek(At3);
        t.Ok(); // the audio sink paused; the run is stopping

        var second = t.Seek(At6);
        Assert.Equal([new Action.CompleteCommand(first, ItemCommandResult.Cancelled)], t.Actions);
        t.Ok();
        Assert.Equal([new Action.SetGates(ItemGates.Closed)], t.Actions); // the run is stopping already: nothing more to cancel
        Assert.Null(t.Last.Awaited);

        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        t.OkUntilIdle();

        Assert.Equal(1, t.Count<Action.CancelRun>());
        Assert.Equal([new Action.SeekDemux(At6)], t.All.OfType<Action.SeekDemux>());
        Assert.Equal([ItemCommandResult.Cancelled], t.ResultsOf(first));
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(second));
        Assert.Equal(1, t.State.Run);
    }

    [Fact]
    public void ASeekAfterItsPredecessorsCallerCancelledIt_WaitsForTheSameStop()
    {
        // The controller cancels a superseded seek before it sends the next one, so the runtime
        // sees the cancellation first.
        var t = ItemRuntimeTranscript.Playing();
        var first = t.Seek(At3);
        t.Ok();

        t.CallerCancels(first);
        Assert.Equal([new Action.CompleteCommand(first, ItemCommandResult.Cancelled)], t.Actions);
        Assert.Null(t.State.Command);
        Assert.Equal(ItemRunStatus.Stopping, t.State.Status); // the stop goes on

        var second = t.Seek(At6);
        t.Ok();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        t.OkUntilIdle();

        Assert.Equal(1, t.Count<Action.CancelRun>());
        Assert.Equal([new Action.SeekDemux(At6)], t.All.OfType<Action.SeekDemux>());
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(second));
    }

    [Fact]
    public void AScrubOfManySeeks_EndsAtTheLastTarget_WithOneUnwindAndOneSeek()
    {
        var t = ItemRuntimeTranscript.Playing();
        var startsBefore = t.Count<Action.StartRun>();
        var superseded = new List<int>();

        for (var i = 1; i <= 12; i++)
        {
            var seek = t.Seek(TimeSpan.FromMilliseconds(500 * i));
            superseded.Add(seek);
            if (i % 3 == 0)
            {
                // Cancelled while its audio pause is under way: it ends when the pause does.
                t.CallerCancels(seek);
                Assert.Empty(t.Actions);
                t.Ok();
            }
            else if (i % 3 == 1)
            {
                // Cancelled while it waits for the stop.
                t.Ok();
                t.CallerCancels(seek);
            }
            else
            {
                // Superseded by the next seek while it waits for the stop.
                t.Ok();
                continue;
            }
        }

        var last = t.Seek(TimeSpan.FromSeconds(9));
        t.Ok();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        t.OkUntilIdle();

        Assert.Equal(1, t.Count<Action.CancelRun>());
        Assert.Equal([new Action.SeekDemux(TimeSpan.FromSeconds(9))], t.All.OfType<Action.SeekDemux>());
        Assert.Equal(1, t.Count<Action.ResetDecoders>());
        Assert.Equal(startsBefore + 1, t.Count<Action.StartRun>());
        Assert.Equal(1, t.State.Run);
        Assert.All(superseded, s => Assert.Equal([ItemCommandResult.Cancelled], t.ResultsOf(s)));
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(last));
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
    }

    // ── A rewind ────────────────────────────────────────────────────────────

    [Fact]
    public void ARewindAtTheEnd_FindsTheRunEnded_SeeksWithoutWaiting_AndRunsTheGraphAgain()
    {
        // The runtime's AwaitClean path before ADR-0086: the run ended by itself, so nothing is
        // waited for.
        var t = ItemRuntimeTranscript.Playing();
        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);
        Assert.Equal([new Action.RaiseEndOfStream(0)], t.Actions);

        var rewind = t.Rewind();
        t.Ok(); // the audio sink paused
        Assert.Equal([new Action.SetGates(ItemGates.Closed), new Action.CancelRun(0), new Action.FlushPacer()], t.Actions); // its token retires
        Assert.Equal(new Action.DeactivateAudio(), t.Last.Awaited);
        Assert.Equal(1, t.State.Run);

        var mark = t.Mark();
        t.OkUntilIdle();
        Assert.Equal(
            [
                new Action.SeekDemux(TimeSpan.Zero),
                new Action.ResetDecoders(),
                new Action.SeatClocks(TimeSpan.Zero, Shared: true),
                new Action.ActivateAudio(),
                new Action.StartRun(1, PumpAndGraph, ItemGraphPolicy.Reuse, TimeSpan.Zero, null, HoldForSettle: true),
                new Action.SetGates(ItemGates.Open),
                new Action.ResumeAudio(),
                new Action.Settle(),
                new Action.CompleteCommand(rewind, ItemCommandResult.Ok),
            ],
            t.Since(mark)
        );
    }

    [Fact]
    public void ARewindAtTheEnd_WithALatenessRecoveryWalk_StopsTheWalk_AndWaitsForItBeforeItSeeks()
    {
        // The walk ends only when it is cancelled, so a run that played to its end is not over.
        var t = ItemRuntimeTranscript.Playing(latenessRecovery: true);
        Assert.Equal(PumpAndGraph | ItemWork.Recovery, t.State.Pending);
        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);

        t.Rewind();
        t.Ok();
        Assert.Equal([new Action.SetGates(ItemGates.Closed), new Action.CancelRun(0)], t.Actions);
        Assert.Null(t.Last.Awaited);
        Assert.Equal(ItemRunStatus.Stopping, t.State.Status);

        t.Ends(ItemWork.Recovery);
        Assert.Equal([new Action.FlushPacer()], t.Actions);
        Assert.Equal(1, t.State.Run);
    }

    [Fact]
    public void ARewindBeforeAnyGraphWasBuilt_BuildsOne()
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();

        t.Rewind();
        t.OkUntilIdle();
        var start = t.Play();
        t.OkUntilIdle();

        Assert.Equal(ItemGraphPolicy.Rebuild, Assert.Single(t.All.OfType<Action.StartRun>()).Graph);
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(start));
    }

    [Fact]
    public void ARewindPastTheEnd_IsRefused_AndTheRunsStillStopAtTheNewEnd()
    {
        var t = ItemRuntimeTranscript.Playing();
        var end = TimeSpan.FromSeconds(12);

        var rewind = t.Rewind(TimeSpan.FromSeconds(11), end);

        Assert.Equal([ItemCommandResult.Refused(ItemRefusal.PastTheEnd)], t.ResultsOf(rewind));
        Assert.Equal([new Action.CompleteCommand(rewind, ItemCommandResult.Refused(ItemRefusal.PastTheEnd))], t.Actions);
        Assert.Equal(end, t.State.ItemEnd);
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
    }

    // ── A seek cut short, then a dispose or a play ──────────────────────────

    [Fact]
    public void ADisposeAfterACutShortSeek_FreesNothingUntilTheRunHasEnded()
    {
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);
        t.Ok();
        t.CallerCancels(seek);

        t.Dispose();
        Assert.Empty(t.Actions); // the run is cancelled already
        Assert.Equal(ItemRuntimePhase.Disposing, t.State.Phase);

        t.Ends(ItemWork.Pump);
        Assert.Empty(t.Actions);

        t.Ends(ItemWork.Graph);
        Assert.Equal(
            [
                new Action.Free(ItemResources.Pacer),
                new Action.DeactivateAudio(),
                new Action.StopClock(),
                new Action.ReleaseShared(),
                new Action.Free(ItemResources.Pipeline),
                new Action.Free(ItemResources.AudioDecoder),
                new Action.Free(ItemResources.VideoDecoder),
                new Action.Free(ItemResources.Demux),
                new Action.Free(ItemResources.Clock),
                new Action.CompleteDispose(),
            ],
            t.Actions
        );
        Assert.Equal(ItemRuntimePhase.Disposed, t.State.Phase);
        Assert.Empty(t.All.OfType<Action.SeekDemux>());
    }

    [Fact]
    public void AFirstPlayAfterACutShortSeek_RepositionsAtTheClock_AndStartsARun()
    {
        // #714: the warmed run was stopped by a seek that was then cancelled, and the first play
        // used to open the gates on nothing.
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();
        t.WarmUp();
        t.OkUntilIdle();
        t.FirstFrame();

        var seek = t.Seek(At3);
        Assert.Equal([new Action.SetGates(ItemGates.Closed), new Action.CancelRun(0)], t.Actions); // nothing played: no audio
        t.CallerCancels(seek);
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        Assert.Empty(t.Actions);
        Assert.Equal(ItemRunStatus.Stopped, t.State.Status);
        Assert.Equal(0, t.State.Run);

        var mark = t.Mark();
        var play = t.Play(At1);
        t.OkUntilIdle();

        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Closed),
                new Action.FlushPacer(),
                new Action.SeekDemux(At1),
                new Action.ResetDecoders(),
                new Action.SeatClocks(At1, Shared: true),
                new Action.SeatBaseline(At1),
                new Action.ActivateAudio(),
                new Action.StartRun(1, PumpAndGraph, ItemGraphPolicy.Rebuild, At1, null, HoldForSettle: false),
                new Action.StartClocks(At1),
                new Action.SetGates(ItemGates.Open),
                new Action.CompleteCommand(play, ItemCommandResult.Ok),
            ],
            t.Since(mark)
        );
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.True(t.State.Played);
    }

    [Fact]
    public void AResumeAfterASeekCutShortByAPause_RepositionsWhereItPaused_AndStartsARun()
    {
        // #714: the controller cancels a seek when a pause arrives, then pauses.
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);
        t.Ok();
        t.CallerCancels(seek);
        t.Pause();
        t.OkUntilIdle();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        Assert.Equal(ItemRunStatus.Stopped, t.State.Status);

        var mark = t.Mark();
        var play = t.Play(At1, clockPaused: true);
        t.OkUntilIdle();

        // The reposition holds, so the clocks the pause stopped stay stopped until the run starts.
        Assert.Equal(
            [
                new Action.PauseAudio(),
                new Action.SetGates(ItemGates.Closed),
                new Action.PauseClocks(),
                new Action.FlushPacer(),
                new Action.DeactivateAudio(),
                new Action.SeekDemux(At1),
                new Action.ResetDecoders(),
                new Action.SeatClocks(At1, Shared: true),
                new Action.ActivateAudio(),
                new Action.PauseAudio(),
                new Action.StartRun(1, PumpAndGraph, ItemGraphPolicy.Rebuild, At1, null, HoldForSettle: false),
                new Action.ResumeAudio(),
                new Action.ResumeClocks(),
                new Action.SetGates(ItemGates.Open),
                new Action.CompleteCommand(play, ItemCommandResult.Ok),
            ],
            t.Since(mark)
        );
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
    }

    [Fact]
    public void APlayAfterASeekCutShortWhilePlaying_RepositionsAndPlaysOn_ThenResumes()
    {
        // As the runtime did after #715: the reposition relaunches, and the resume finds the run
        // going.
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);
        t.Ok();
        t.CallerCancels(seek);
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);

        var mark = t.Mark();
        var play = t.Play(At1);
        t.OkUntilIdle();

        var actions = t.Since(mark);
        Assert.Equal(
            new Action.StartRun(1, PumpAndGraph, ItemGraphPolicy.Rebuild, At1, null, HoldForSettle: true),
            Assert.Single(actions.OfType<Action.StartRun>())
        );
        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Open),
                new Action.ResumeAudio(),
                new Action.Settle(),
                new Action.ResumeAudio(),
                new Action.ResumeClocks(),
                new Action.SetGates(ItemGates.Open),
                new Action.CompleteCommand(play, ItemCommandResult.Ok),
            ],
            actions.SkipWhile(a => a is not Action.StartRun).Skip(1)
        );
    }

    [Fact]
    public void AWarmUpAfterACutShortSeek_RepositionsBeforeItStartsARun()
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();
        t.WarmUp();
        t.OkUntilIdle();
        var seek = t.Seek(At3);
        t.CallerCancels(seek);
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);

        var mark = t.Mark();
        var warm = t.WarmUp(At1);
        t.OkUntilIdle();
        t.FirstFrame();

        var actions = t.Since(mark);
        Assert.True(
            actions.ToList().FindIndex(a => a is Action.ResetDecoders) < actions.ToList().FindIndex(a => a is Action.StartRun),
            "The warm-up started a run before the decoders were reset."
        );
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(warm));
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
    }

    [Fact]
    public void ASeekCancelledWhileTheDemuxerSeeks_EndsWithTheSeek_AndLeavesTheRunToReposition()
    {
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);
        t.Ok();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        t.Ok(); // deactivated
        Assert.Equal(new Action.SeekDemux(At3), t.Last.Awaited);

        t.CallerCancels(seek);
        Assert.Empty(t.Actions); // the caller has its answer when the seek returns
        Assert.Empty(t.ResultsOf(seek));

        t.Cancelled();
        Assert.Equal([new Action.CompleteCommand(seek, ItemCommandResult.Cancelled)], t.Actions);
        Assert.Equal(ItemRunStatus.Stopped, t.State.Status);

        // Even had the demuxer's seek gone through, the command goes no further once cancelled.
        var other = ItemRuntimeTranscript.Playing();
        var again = other.Seek(At3);
        other.Ok();
        other.Ends(ItemWork.Pump);
        other.Ends(ItemWork.Graph);
        other.Ok();
        other.CallerCancels(again);
        other.Ok();
        Assert.Equal([new Action.CompleteCommand(again, ItemCommandResult.Cancelled)], other.Actions);
        Assert.Equal(ItemRunStatus.Stopped, other.State.Status);
        Assert.Empty(other.All.OfType<Action.ResetDecoders>());
    }

    // ── End of stream and faults during a seek ──────────────────────────────

    [Fact]
    public void AnEndOfStreamDuringASeek_IsNotRaised_AndTheSeekGoesOn()
    {
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);
        t.Ok();

        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);
        Assert.Equal([new Action.FlushPacer()], t.Actions); // the stop is replacing that run
        t.OkUntilIdle();

        Assert.Empty(t.All.OfType<Action.RaiseEndOfStream>());
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(seek));
    }

    [Fact]
    public void AnEndOfStreamJustBeforeASeek_IsRaisedWithItsOwnRun()
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);
        Assert.Equal([new Action.RaiseEndOfStream(0)], t.Actions);
        Assert.Equal(0, t.State.Run); // what the end of stream is read against

        t.Seek(At3);
        t.Ok();
        t.Ends(ItemWork.Pump);
        Assert.Equal(1, t.State.Run);
    }

    [Fact]
    public void AFaultDuringASeek_IsReportedOnce_AndTheSeekHoldsWithoutARun()
    {
        var t = ItemRuntimeTranscript.Playing();
        var starts = t.Count<Action.StartRun>();
        var seek = t.Seek(At3);
        t.Ok();

        t.Ends(ItemWork.Pump, ItemWorkEnding.Faulted, Boom);
        Assert.Equal([new Action.ReportFault(0, ItemWork.Pump, Boom)], t.Actions);

        // The seek goes on to its end, but a faulted item starts no run to play on from it.
        t.Ends(ItemWork.Graph);
        t.OkUntilIdle();

        Assert.Single(t.All.OfType<Action.ReportFault>());
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(seek));
        Assert.Equal(starts, t.Count<Action.StartRun>());
        Assert.Equal(ItemRunStatus.Idle, t.State.Status);
    }

    // ── The item's fault (#824) ──────────────────────────────────────────────

    [Fact]
    public void APumpsFault_StopsTheRun_AndNoEndOfStreamFollowsIt()
    {
        var t = ItemRuntimeTranscript.Playing();

        t.Ends(ItemWork.Pump, ItemWorkEnding.Faulted, Boom);
        Assert.Equal([new Action.ReportFault(0, ItemWork.Pump, Boom), new Action.CancelRun(0)], t.Actions);
        Assert.Equal(ItemRunStatus.Stopping, t.State.Status);

        // The graph had everything it needed: it completes, and the owner hears no end after the fault.
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);
        Assert.Empty(t.Actions);
        Assert.Equal(ItemRunStatus.Stopped, t.State.Status);
    }

    [Fact]
    public void AFaultFromOutsideTheRun_StopsTheRun_AndIsReportedOnce()
    {
        var t = ItemRuntimeTranscript.Playing();

        t.Send(new Input.Faulted(Boom));
        Assert.Equal([new Action.ReportFault(0, ItemWork.None, Boom), new Action.CancelRun(0)], t.Actions);

        t.Send(new Input.Faulted(Boom));
        t.Ends(ItemWork.Pump, ItemWorkEnding.Faulted, Boom);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);
        Assert.Single(t.All.OfType<Action.ReportFault>());
        Assert.Empty(t.All.OfType<Action.RaiseEndOfStream>());
        Assert.Equal(ItemRunStatus.Stopped, t.State.Status);
    }

    [Fact]
    public void AFaultWhileAnActionIsUnderWay_StopsTheRunOnceTheCommandRests()
    {
        var t = ItemRuntimeTranscript.Playing();
        var pause = t.Pause();
        Assert.Equal(new Action.PauseAudio(), t.Last.Awaited);

        t.Send(new Input.Faulted(Boom));
        Assert.Equal([new Action.ReportFault(0, ItemWork.None, Boom)], t.Actions);
        Assert.Equal(ItemRunStatus.Running, t.State.Status); // the pause's audio call is still out

        // The pause goes on as it would have, and its caller hears how it went.
        t.Ok();
        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Closed),
                new Action.PauseClocks(),
                new Action.CompleteCommand(pause, ItemCommandResult.Ok),
                new Action.CancelRun(0),
            ],
            t.Actions
        );
        Assert.Equal(ItemRunStatus.Stopping, t.State.Status);
        Assert.False(t.State.StopOwed);
    }

    [Fact]
    public void AnEndOfStreamWhileTheStopIsOwed_IsNotRaised()
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Pause();
        t.Send(new Input.Faulted(Boom));

        // The run is still going while the pause's audio call is out, and its graph completes.
        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);

        Assert.Empty(t.All.OfType<Action.RaiseEndOfStream>());
    }

    [Fact]
    public void AnEndOfStreamQueuedAfterTheFault_IsNotRaised()
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);

        t.Send(new Input.Faulted(Boom));
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);

        Assert.Empty(t.All.OfType<Action.RaiseEndOfStream>());
        Assert.Single(t.All.OfType<Action.ReportFault>());
    }

    [Fact]
    public void AFaultOfTheRecoveryWalk_IsReported_AndThePlaybackGoesOn()
    {
        var t = ItemRuntimeTranscript.Playing(latenessRecovery: true);

        t.Ends(ItemWork.Recovery, ItemWorkEnding.Faulted, Boom);

        Assert.Equal([new Action.ReportFault(0, ItemWork.Recovery, Boom)], t.Actions);
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.Equal(PumpAndGraph, t.State.Pending);
    }

    // ── Work that ends before its start's outcome ───────────────────────────

    [Fact]
    public void APumpThatEndsBeforeItsStartsOutcome_IsTakenOffTheRun_SoTheDisposeEnds()
    {
        // The audit's sequence: a pump over a tiny source ends before the warm-up's start returns.
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();
        t.WarmUp();

        t.Send(new Input.WorkEnded(0, ItemWork.Pump, ItemWorkEnding.Completed));
        Assert.Empty(t.Actions);
        Assert.Equal(ItemWork.Pump, t.State.EndedBeforeStart);

        t.Ok();
        Assert.Equal(ItemWork.Graph, t.State.Pending);
        Assert.Equal(ItemWork.None, t.State.EndedBeforeStart);
        t.FirstFrame();

        t.Dispose();
        t.Send(new Input.WorkEnded(0, ItemWork.Graph, ItemWorkEnding.Cancelled));

        Assert.Equal(ItemRuntimePhase.Disposed, t.State.Phase);
        Assert.IsType<Action.CompleteDispose>(t.Actions[^1]);
    }

    [Fact]
    public void AnEmptyItemsEndThatCompletesBeforeItsStartsOutcome_IsRaisedThen_AndTheRunHasNothingPending()
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened(ItemResources.Clock | ItemResources.Demux | ItemResources.Pipeline);
        var play = t.Play();
        Assert.Equal(new Action.StartRun(0, ItemWork.EmptyEnd, ItemGraphPolicy.Rebuild, TimeSpan.Zero, null, false), t.Last.Awaited);

        t.Ends(ItemWork.EmptyEnd, ItemWorkEnding.Completed);
        Assert.Equal([new Action.RaiseEndOfStream(0)], t.Actions);

        t.Ok();
        Assert.Equal(
            [new Action.StartClocks(TimeSpan.Zero), new Action.SetGates(ItemGates.Open), new Action.CompleteCommand(play, ItemCommandResult.Ok)],
            t.Actions
        );
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.Equal(ItemWork.None, t.State.Pending);

        // A seek finds nothing to wait for.
        t.Seek(At3);
        Assert.Equal([new Action.SetGates(ItemGates.Closed), new Action.CancelRun(0)], t.Actions); // no pacer to flush
        Assert.Equal(new Action.SeekDemux(At3), t.Last.Awaited);
        Assert.Single(t.All.OfType<Action.RaiseEndOfStream>());
    }

    [Fact]
    public void AFaultBeforeItsStartsOutcome_IsReportedOnce_AndThePieceIsNotPending()
    {
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);
        t.Ok();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        t.Ok(); // deactivated
        t.Ok(); // sought
        t.Ok(); // activated
        Assert.IsType<Action.StartRun>(t.Last.Awaited);

        t.Send(new Input.WorkEnded(1, ItemWork.Pump, ItemWorkEnding.Faulted, Boom));
        Assert.Equal([new Action.ReportFault(1, ItemWork.Pump, Boom)], t.Actions);
        t.Send(new Input.WorkEnded(1, ItemWork.Pump, ItemWorkEnding.Faulted, Boom)); // once only
        Assert.Empty(t.Actions);

        // The start went through, and the seek goes on to its end; the run is stopped then.
        t.Ok();
        Assert.Equal(ItemWork.Graph, t.State.Pending);
        Assert.True(t.State.StopOwed);
        t.OkUntilIdle();
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(seek));
        Assert.Equal(1, t.Count<Action.CancelRun>() - 1); // the seek's own stop, and this one
        Assert.Contains(new Action.CancelRun(1), t.All);
        Assert.Equal(ItemRunStatus.Stopping, t.State.Status);
        Assert.Single(t.All.OfType<Action.ReportFault>());
    }

    // ── A relaunch that ends before its settle ──────────────────────────────

    [Fact]
    public void ARelaunchThatEndsBeforeItsSettle_ReleasesTheHoldItsRunTook()
    {
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);
        t.Ok();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        t.Ok(); // deactivated
        t.Ok(); // sought
        t.Ok(); // activated
        Assert.Equal(new Action.StartRun(1, PumpAndGraph, ItemGraphPolicy.Rebuild, At3, null, HoldForSettle: true), t.Last.Awaited);
        t.Ok();
        Assert.True(t.State.Command!.SettleHeld);
        Assert.Equal(new Action.ResumeAudio(), t.Last.Awaited);

        t.Cancelled();

        Assert.Equal(
            [new Action.ReleaseSettle(), new Action.CompleteCommand(seek, ItemCommandResult.Cancelled)],
            t.Actions
        );
    }

    [Fact]
    public void ARelaunchCancelledByItsCallerAsItsRunStarts_ReleasesTheHold()
    {
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);
        t.Ok();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        t.Ok();
        t.Ok();
        t.Ok();
        t.CallerCancels(seek);

        t.Ok(); // the run started

        // The run started to play on, over the sink the relaunch activated: the gates open over it.
        Assert.Equal(
            [new Action.SetGates(ItemGates.Open), new Action.ReleaseSettle(), new Action.CompleteCommand(seek, ItemCommandResult.Cancelled)],
            t.Actions
        );
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
    }

    [Fact]
    public void ARelaunchThatSettles_ReleasesNothingMore()
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Seek(At3);
        t.Ok();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        t.OkUntilIdle();

        Assert.Single(t.All.OfType<Action.Settle>());
        Assert.Empty(t.All.OfType<Action.ReleaseSettle>());

        // Cancelled during the settle: the settle releases the hold itself.
        var u = ItemRuntimeTranscript.Playing();
        u.Seek(At3);
        u.Ok();
        u.Ends(ItemWork.Pump);
        u.Ends(ItemWork.Graph);
        while (u.Last.Awaited is not Action.Settle)
            u.Ok();
        u.Cancelled();
        Assert.Empty(u.All.OfType<Action.ReleaseSettle>());
    }

    // ── A seek at or past the item's end ────────────────────────────────────

    [Theory]
    [InlineData(5)] // at the end
    [InlineData(7)] // past it
    public void ASeekAtOrPastTheItemsEnd_StartsARunThatPlaysToTheEndOfTheSource(int seconds)
    {
        var end = TimeSpan.FromSeconds(5);
        var target = TimeSpan.FromSeconds(seconds);
        var t = new ItemRuntimeTranscript();
        t.Initialize(TimeSpan.Zero, end);
        t.Opened();
        t.WarmUp();
        Assert.Equal(new Action.StartRun(0, PumpAndGraph, ItemGraphPolicy.Rebuild, TimeSpan.Zero, end, false), t.Last.Awaited);
        t.Ok();
        t.FirstFrame();
        t.Play();
        t.OkUntilIdle();

        t.Seek(target);
        t.Ok();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        while (t.Last.Awaited is not Action.StartRun)
            t.Ok();

        Assert.Equal(new Action.StartRun(1, PumpAndGraph, ItemGraphPolicy.Rebuild, target, null, HoldForSettle: true), t.Last.Awaited);
    }

    [Fact]
    public void ASeekBeforeTheItemsEnd_StopsTheRunThere()
    {
        var end = TimeSpan.FromSeconds(5);
        var t = new ItemRuntimeTranscript();
        t.Initialize(TimeSpan.Zero, end);
        t.Opened();

        t.Seek(At3, clockPaused: true);
        t.OkUntilIdle();
        t.WarmUp(At3);
        t.RunEnds(); // the still run's
        t.Ok();

        Assert.Equal(new Action.StartRun(2, PumpAndGraph, ItemGraphPolicy.Rebuild, At3, end, false), t.Last.Awaited);
    }

    // ── Warm-up ─────────────────────────────────────────────────────────────

    [Fact]
    public void AWarmUpThenAPlay_StartsOneRun_AndThePlayOpensTheGatesOnIt()
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();

        var warm = t.WarmUp();
        Assert.Equal(new Action.StartRun(0, PumpAndGraph, ItemGraphPolicy.Rebuild, TimeSpan.Zero, null, false), t.Last.Awaited);
        t.Ok();
        Assert.Empty(t.Actions); // waits for the first frame
        Assert.Empty(t.ResultsOf(warm));
        t.FirstFrame();
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(warm));

        // A warm-up again starts nothing beside the run.
        var again = t.WarmUp();
        Assert.Equal([new Action.CompleteCommand(again, ItemCommandResult.Ok)], t.Actions);

        var mark = t.Mark();
        var play = t.Play();
        t.OkUntilIdle();
        Assert.Equal(
            [
                new Action.SeatBaseline(TimeSpan.Zero),
                new Action.ActivateAudio(),
                new Action.StartClocks(TimeSpan.Zero),
                new Action.SetGates(ItemGates.Open),
                new Action.CompleteCommand(play, ItemCommandResult.Ok),
            ],
            t.Since(mark)
        );
        Assert.Equal(1, t.Count<Action.StartRun>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // while the run's start is still under way
    public void AWarmUpThatTheHeldAudioBlocks_EndsWithoutAFrame_AndThePlayGoesOnFromItsRun(bool beforeTheWait)
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();
        var warm = t.WarmUp();
        if (!beforeTheWait)
            t.Ok();

        t.Send(new Input.AudioBlocks(0));
        if (beforeTheWait)
        {
            Assert.Empty(t.ResultsOf(warm));
            t.Ok();
        }

        // Nothing was stopped, and the gates have stayed shut over all of the audio.
        Assert.Equal([new Action.CompleteCommand(warm, ItemCommandResult.Ok)], t.Actions);
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.Equal(ItemGates.Closed, t.State.Gates);
        Assert.False(t.State.FirstFrameSeen);

        // Another does not wait for the frame either.
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(t.WarmUp()));

        var mark = t.Mark();
        var play = t.Play();
        t.OkUntilIdle();
        Assert.Equal(
            [
                new Action.SeatBaseline(TimeSpan.Zero),
                new Action.ActivateAudio(),
                new Action.StartClocks(TimeSpan.Zero),
                new Action.SetGates(ItemGates.Open),
                new Action.CompleteCommand(play, ItemCommandResult.Ok),
            ],
            t.Since(mark)
        );
        Assert.Equal(1, t.Count<Action.StartRun>());
    }

    [Fact]
    public void AudioThatBlockedARunSinceReplaced_DoesNotEndTheWarmUpOfTheNext()
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();
        t.WarmUp();
        t.Ok();
        t.Send(new Input.AudioBlocks(0));
        t.Rewind();
        t.RunEnds();
        t.OkUntilIdle();
        var warm = t.WarmUp();
        t.OkUntilIdle();

        t.Send(new Input.AudioBlocks(0));
        Assert.Empty(t.ResultsOf(warm));

        t.Send(new Input.AudioBlocks(t.State.Run));
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(warm));
    }

    [Fact]
    public void APauseAfterAWarmUpThatEndedOnTheHeldAudio_LeavesTheRunForThePlay()
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();
        t.WarmUp();
        t.Ok();
        t.Send(new Input.AudioBlocks(0));

        var pause = t.Pause(frameShown: false);
        t.OkUntilIdle();
        var play = t.Play();
        t.OkUntilIdle();

        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(pause));
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(play));
        Assert.Equal(1, t.Count<Action.StartRun>());
        Assert.Equal(0, t.Count<Action.CancelRun>());
        Assert.Equal(ItemGates.Open, t.State.Gates);
    }

    [Theory]
    [InlineData("a seek")]
    [InlineData("a step")]
    [InlineData("a dispose")]
    public void AfterAWarmUpThatEndedOnTheHeldAudio_TheRunIsStoppedAsAnyOther(string by)
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();
        t.WarmUp();
        t.Ok();
        t.Send(new Input.AudioBlocks(0));

        switch (by)
        {
            case "a seek":
                t.Seek(At3);
                break;
            case "a step":
                t.Step(StepDirection.Forward, clock: TimeSpan.Zero, clockPaused: false);
                break;
            default:
                t.Dispose();
                break;
        }
        t.OkUntilIdle();
        Assert.Contains(new Action.CancelRun(0), t.All);
        t.RunEnds();
        t.OkUntilIdle();

        if (by == "a dispose")
        {
            Assert.Equal(ItemRuntimePhase.Disposed, t.State.Phase);
            return;
        }

        // What the audio of the run before blocked is not carried over.
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.False(t.State.AudioBlocks);
        Assert.NotNull(t.State.Still);
    }

    [Fact]
    public void AWarmUpWhoseRunFaultsBeforeAFrame_EndsWithThePump()
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();
        var warm = t.WarmUp();
        t.Ok();

        t.Ends(ItemWork.Pump, ItemWorkEnding.Faulted, Boom);

        Assert.Equal(
            [
                new Action.ReportFault(0, ItemWork.Pump, Boom),
                new Action.CompleteCommand(warm, ItemCommandResult.Ok),
                new Action.CancelRun(0),
            ],
            t.Actions
        );
    }

    [Fact]
    public void AnOpenAtAStart_PositionsThereAndHolds()
    {
        var t = new ItemRuntimeTranscript();
        var start = TimeSpan.FromSeconds(2);
        var open = t.Initialize(start, TimeSpan.FromSeconds(5));
        t.Opened();

        Assert.Equal([new Action.SetGates(ItemGates.Closed), new Action.FlushPacer()], t.Actions);
        Assert.Equal(new Action.SeekDemux(start), t.Last.Awaited);
        t.Ok();
        Assert.Equal(
            [
                new Action.ResetDecoders(),
                new Action.SeatClocks(start, Shared: true),
                new Action.CompleteCommand(open, ItemCommandResult.Ok),
            ],
            t.Actions
        );
        Assert.Equal(1, t.State.Run);

        t.WarmUp(start);
        Assert.Equal(
            new Action.StartRun(1, PumpAndGraph, ItemGraphPolicy.Rebuild, start, TimeSpan.FromSeconds(5), false),
            t.Last.Awaited
        );
    }

    [Fact]
    public void AnOpenAtOrPastTheEnd_IsRefused()
    {
        var t = new ItemRuntimeTranscript();
        var open = t.Initialize(ItemRuntimeTranscript.Duration);
        t.Opened();

        Assert.Equal([ItemCommandResult.Refused(ItemRefusal.PastTheEnd)], t.ResultsOf(open));
        Assert.Empty(t.All.OfType<Action.SeekDemux>());
        Assert.Equal(ItemRuntimePhase.Open, t.State.Phase); // the playlist disposes it
    }

    [Fact]
    public void AnOpenThatFails_LeavesTheRuntimeNew()
    {
        var t = new ItemRuntimeTranscript();
        var open = t.Initialize();
        t.Fails(Boom);

        Assert.Equal([ItemCommandResult.Failed(Boom)], t.ResultsOf(open));
        Assert.Equal(ItemRuntimePhase.New, t.State.Phase);
        Assert.Equal(ItemResources.Clock, t.State.Resources);

        t.Dispose();
        Assert.Equal(
            [
                new Action.StopClock(),
                new Action.ReleaseShared(),
                new Action.Free(ItemResources.Clock),
                new Action.CompleteDispose(),
            ],
            t.Actions
        );
    }

    // ── A runtime prepared ahead ────────────────────────────────────────────

    [Fact]
    public void APreparedRuntime_SeatsOnlyItsOwnClock_UntilItIsAttached()
    {
        var t = new ItemRuntimeTranscript(ItemRuntimeState.Initial(attached: false));
        var start = TimeSpan.FromSeconds(2);
        t.Initialize(start);
        t.Opened();
        t.OkUntilIdle();
        t.WarmUp(start);
        t.OkUntilIdle();

        Assert.Contains(new Action.SeatClocks(start, Shared: false), t.All);

        t.Attach();
        Assert.Equal([new Action.AttachClocks(start)], t.Actions);
        t.Attach();
        Assert.Empty(t.Actions);
    }

    [Fact]
    public void APreparedRuntimeDisposedDetached_LeavesTheGatesTheAudioSinkAndThePositionClockAlone()
    {
        var t = new ItemRuntimeTranscript(ItemRuntimeState.Initial(attached: false));
        t.Initialize();
        t.Opened();
        t.WarmUp();
        t.Ok();
        t.FirstFrame();

        t.Dispose();
        Assert.Equal([new Action.CancelRun(0)], t.Actions);
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);

        Assert.DoesNotContain(t.Actions, a => a is Action.SetGates { Gates: ItemGates.Open } or Action.DeactivateAudio or Action.StopClock);
        Assert.IsType<Action.CompleteDispose>(t.Actions[^1]);
    }

    [Fact]
    public void APreparedRuntime_RefusesAPlayAndAPause_UntilItIsAttached()
    {
        // Either would act on the position clock and the audio sink of the item that is playing.
        var t = new ItemRuntimeTranscript(ItemRuntimeState.Initial(attached: false));
        t.Initialize();
        t.Opened();
        t.WarmUp();
        t.Ok();
        t.FirstFrame();
        var prepared = t.State;

        var pause = t.Pause();
        Assert.Equal([new Action.CompleteCommand(pause, ItemCommandResult.Refused(ItemRefusal.Detached))], t.Actions);
        var play = t.Play();
        Assert.Equal([new Action.CompleteCommand(play, ItemCommandResult.Refused(ItemRefusal.Detached))], t.Actions);
        Assert.Equal(prepared, t.State);

        t.Attach();
        t.Play();
        t.OkUntilIdle();
        Assert.True(t.State.Played);
    }

    // ── The audio comes first ───────────────────────────────────────────────

    [Fact]
    public void AResumeWhoseAudioFails_LeavesTheClocksStillAndTheGatesShut()
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Pause();
        t.OkUntilIdle();

        var play = t.Play(clockPaused: true);
        Assert.Empty(t.Actions);
        Assert.Equal(new Action.ResumeAudio(), t.Last.Awaited);

        t.Fails(Boom);

        Assert.Equal(
            [new Action.PauseClocks(), new Action.CompleteCommand(play, ItemCommandResult.Failed(Boom))],
            t.Actions
        );
        Assert.Equal(ItemGates.Closed, t.State.Gates);
    }

    [Fact]
    public void ARelaunchWhoseAudioResumeFails_HasItsSinkPlayingFromTheActivation()
    {
        // The relaunch activates the sink before its run starts, and an activated sink plays, so the
        // gates it opens before the resume open over sound.
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);
        t.Ok();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        while (t.Last.Awaited is not Action.ResumeAudio)
            t.Ok();
        var relaunch = t.All.SkipWhile(a => a is not Action.SeekDemux).ToList();
        Assert.True(
            relaunch.FindIndex(a => a is Action.ActivateAudio) < relaunch.FindIndex(a => a is Action.SetGates { Gates: ItemGates.Open }),
            "The gates opened before the sink was activated."
        );

        t.Fails(Boom);

        Assert.Equal(
            [new Action.ReleaseSettle(), new Action.CompleteCommand(seek, ItemCommandResult.Failed(Boom))],
            t.Actions
        );
        Assert.True(t.State.AudioActive);
    }

    [Fact]
    public void AResumeCutShortOnceItsAudioHasResumed_StillRunsTheClocksAndOpensTheGates()
    {
        // The sink plays what it held at the pause, so the picture has to go with it.
        var t = ItemRuntimeTranscript.Playing();
        t.Pause();
        t.OkUntilIdle();
        var play = t.Play(clockPaused: true);
        t.CallerCancels(play);

        t.Ok(); // the audio resumed anyway

        Assert.Equal(
            [
                new Action.ResumeClocks(),
                new Action.SetGates(ItemGates.Open),
                new Action.CompleteCommand(play, ItemCommandResult.Cancelled),
            ],
            t.Actions
        );
    }

    [Fact]
    public void ASeekWhoseAudioPauseFails_LeavesTheItemPlayingAsItWas()
    {
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);
        Assert.Empty(t.Actions);

        t.Fails(Boom);

        Assert.Equal([new Action.CompleteCommand(seek, ItemCommandResult.Failed(Boom))], t.Actions);
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
    }

    [Fact]
    public void ASeekCutShortOnceItsAudioHasPaused_StopsItsRun_AndThePlayAfterItRepositionsAtTheClock()
    {
        // Left going, the run would sit behind shut gates while the clock ran on.
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);
        t.CallerCancels(seek);

        t.Ok(); // the audio paused anyway

        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Closed),
                new Action.CancelRun(0),
                new Action.CompleteCommand(seek, ItemCommandResult.Cancelled),
            ],
            t.Actions
        );
        Assert.Equal(ItemRunStatus.Stopping, t.State.Status);

        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        var mark = t.Mark();
        t.Play(At1);
        t.OkUntilIdle();
        Assert.Contains(new Action.SeekDemux(At1), t.Since(mark));
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
    }

    [Fact]
    public void APlayCutShortOnceItsRunHasStarted_HoldsTheRunWithTheClocks()
    {
        // A rewind while paused held the item; the play starts the run, and its caller cancels it.
        var t = ItemRuntimeTranscript.Playing();
        t.Pause();
        t.OkUntilIdle();
        t.Rewind(At3, clockPaused: true);
        t.Ok();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        t.OkUntilIdle();
        var play = t.Play(At3, clockPaused: true);
        Assert.IsType<Action.StartRun>(t.Last.Awaited);
        t.CallerCancels(play);

        t.Ok(); // the run started anyway

        Assert.Equal(
            [new Action.PauseClocks(), new Action.CompleteCommand(play, ItemCommandResult.Cancelled)],
            t.Actions
        );
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.Equal(ItemGates.Closed, t.State.Gates);
    }

    [Fact]
    public void APauseCutShortOnceItsAudioHasPaused_StillShutsTheGatesAndStopsTheClocks()
    {
        var t = ItemRuntimeTranscript.Playing();
        var pause = t.Pause();
        t.CallerCancels(pause);

        t.Ok(); // the audio paused anyway

        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Closed),
                new Action.PauseClocks(),
                new Action.CompleteCommand(pause, ItemCommandResult.Cancelled),
            ],
            t.Actions
        );
    }

    // ── Commands the runtime refuses, and inputs it ignores ─────────────────

    public enum Command
    {
        Initialize,
        WarmUp,
        Play,
        Pause,
        Seek,
        Rewind,
    }

    public static TheoryData<Command> EveryCommand
    {
        get
        {
            var commands = new TheoryData<Command>();
            foreach (var command in Enum.GetValues<Command>())
                commands.Add(command);
            return commands;
        }
    }

    private static Input Numbered99(Command command) =>
        command switch
        {
            Command.Initialize => new Input.Initialize(99, TimeSpan.Zero, null),
            Command.WarmUp => new Input.WarmUp(99, TimeSpan.Zero),
            Command.Play => new Input.Play(99, TimeSpan.Zero, false),
            Command.Pause => new Input.Pause(99, default),
            Command.Seek => new Input.Seek(99, At3, false),
            _ => new Input.Rewind(99, TimeSpan.Zero, null, false),
        };

    [Theory]
    [MemberData(nameof(EveryCommand))]
    public void ADisposedRuntime_RefusesEveryCommand(Command command)
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Dispose();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        var disposed = t.State;

        t.Send(Numbered99(command));

        Assert.Equal([new Action.CompleteCommand(99, ItemCommandResult.Refused(ItemRefusal.Disposed))], t.Actions);
        Assert.Null(t.Last.Awaited);
        Assert.Equal(disposed, t.State);
    }

    [Theory]
    [MemberData(nameof(EveryCommand))]
    public void ADisposingRuntime_RefusesEveryCommand(Command command)
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Dispose();
        var disposing = t.State;

        t.Send(Numbered99(command));

        Assert.Equal([new Action.CompleteCommand(99, ItemCommandResult.Refused(ItemRefusal.Disposed))], t.Actions);
        Assert.Equal(disposing, t.State);
    }

    [Fact]
    public void ACommandWhileAnActionIsUnderWay_IsRefusedAsBusy()
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Seek(At3); // the audio sink is pausing
        var before = t.State;

        var pause = t.Pause();

        Assert.Equal([ItemCommandResult.Refused(ItemRefusal.Busy)], t.ResultsOf(pause));
        Assert.Equal(before, t.State);
    }

    [Fact]
    public void ADisposeWhileAnActionIsUnderWay_WaitsForIt_ThenEndsTheCommandAndDisposes()
    {
        var t = ItemRuntimeTranscript.Playing();
        var seek = t.Seek(At3);

        t.Dispose();
        Assert.Equal([new Action.CutShort(seek)], t.Actions);
        Assert.True(t.State.DisposeRequested);

        t.Ok(); // the audio pause ends, and the gates and the stop follow it
        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Closed),
                new Action.CancelRun(0),
                new Action.CompleteCommand(seek, ItemCommandResult.Cancelled),
            ],
            t.Actions
        );
        Assert.Equal(ItemRuntimePhase.Disposing, t.State.Phase);
    }

    [Fact]
    public void AStrayCompletionOrOutcome_ChangesNothing()
    {
        var t = ItemRuntimeTranscript.Playing();
        var before = t.State;

        foreach (var stray in new Input[]
                 {
                     new Input.WorkEnded(1, ItemWork.Pump, ItemWorkEnding.Faulted, Boom), // another run
                     new Input.WorkEnded(0, ItemWork.Recovery, ItemWorkEnding.Completed), // not pending
                     new Input.WorkEnded(0, PumpAndGraph, ItemWorkEnding.Completed), // not one piece
                     new Input.Performed(ItemActionOutcome.Ok), // nothing awaited
                     new Input.Opened(ItemResources.None, TimeSpan.Zero, HasMovingVideo: false, CanSeek: false),
                     new Input.CallerCancelled(42),
                 })
        {
            t.Send(stray);
            Assert.Empty(t.Actions);
            Assert.Null(t.Last.Awaited);
            Assert.Equal(before, t.State);
        }
    }

    [Fact]
    public void AnOkThatIsNotOpened_IsNotAnOpensSuccess()
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        var opening = t.State;

        t.Ok();

        Assert.Empty(t.Actions);
        Assert.Null(t.Last.Awaited);
        Assert.Equal(opening, t.State);
        Assert.Equal(ItemRuntimePhase.Opening, t.State.Phase);

        // An Opened while something else is awaited is not one either.
        var u = ItemRuntimeTranscript.Playing();
        u.Seek(At3);
        var pausing = u.State;
        u.Opened();
        Assert.Empty(u.Actions);
        Assert.Equal(pausing, u.State);
    }

    // ── Behaviour that differs from the runtime before ADR-0086 ─────────────

    [Fact]
    public void AResumeWhoseAudioSinkWasLeftInactive_ActivatesIt()
    {
        // A seek while paused that committed, and then failed to activate the sink again.
        var t = ItemRuntimeTranscript.Playing();
        t.Pause();
        t.OkUntilIdle();
        var seek = t.Seek(At3, clockPaused: true);
        t.Ok(); // paused
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        t.Ok(); // deactivated
        t.Ok(); // sought
        Assert.Equal(new Action.ActivateAudio(), t.Last.Awaited);
        t.Fails(Boom);
        Assert.Equal([ItemCommandResult.Failed(Boom)], t.ResultsOf(seek));
        Assert.False(t.State.AudioActive);
        Assert.Equal(ItemRunStatus.Idle, t.State.Status);

        var mark = t.Mark();
        t.Play(At3, clockPaused: true);
        t.OkUntilIdle();

        Assert.Contains(new Action.ActivateAudio(), t.Since(mark));
        Assert.DoesNotContain(new Action.ResumeAudio(), t.Since(mark));
        Assert.True(t.State.AudioActive);
    }
}

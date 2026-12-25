// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Playback.Core;
using Action = FrameFlow.Playback.Core.ItemRuntimeAction;
using Input = FrameFlow.Playback.Core.ItemRuntimeInput;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// A step in <see cref="ItemRuntimeProtocol"/> (frame-step decision 9), through named transcripts, and
/// any sequence of steps over a source as a property. <c>ItemRuntimeProtocolWalkTests</c> checks the
/// rules over every reachable state.
/// </summary>
public sealed class ItemRuntimeProtocolStepTests
{
    private static readonly TimeSpan At1 = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan At2 = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan At3 = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan At4 = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan At5 = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan At6 = TimeSpan.FromSeconds(6);

    private static readonly Exception Boom = new InvalidOperationException("boom");

    private const ItemWork PumpAndGraph = ItemWork.Pump | ItemWork.Graph;

    private const ItemResources VideoAlone =
        ItemResources.Clock | ItemResources.Demux | ItemResources.VideoDecoder | ItemResources.Pipeline | ItemResources.Pacer;

    private const ItemResources AudioMasters =
        ItemResources.Demux
        | ItemResources.VideoDecoder
        | ItemResources.AudioDecoder
        | ItemResources.Pipeline
        | ItemResources.Pacer;

    // ── From a run that played ──────────────────────────────────────────────

    [Fact]
    public void AStepBackAfterPlaying_WalksToTheFrameBeforeTheOneShown_AndMovesTheClocksOnlyAsItLands()
    {
        var t = Paused();

        // The clock ran past the frame on screen, which the step counts from.
        var mark = t.Mark();
        var step = t.Step(StepDirection.Backward, clock: At6);
        t.RunEnds(shown: At3);
        Assert.Equal(
            [
                new Action.PauseAudio(),
                new Action.SetGates(ItemGates.Closed),
                new Action.PauseClocks(),
                new Action.CancelRun(0),
                new Action.FlushPacer(),
                new Action.ReadShownFrame(),
                new Action.DeactivateAudio(),
                new Action.SeekDemux(At3 - TimeSpan.FromTicks(1)),
                new Action.ResetDecoders(),
                new Action.ActivateAudio(),
                new Action.PauseAudio(),
                Run(1, StillFrameBound.Before(At3)),
                new Action.CompleteCommand(step, ItemCommandResult.Ok),
                new Action.SetGates(ItemGates.Still),
                new Action.SetGates(ItemGates.StillWithoutAudio),
                new Action.RequestStillFrame(new StillFrameRequest(1, After: null)),
            ],
            t.Since(mark)
        );

        t.Answers(StillFrameLanding.Shown(At2));
        Assert.Equal(
            [new Action.SeatClocks(At2, Shared: true), new Action.LandStillFrame(step, StillFrameLanding.Shown(At2))],
            t.Actions
        );
        Assert.Null(t.Last.Awaited);
    }

    [Fact]
    public void AStepForwardAfterPlaying_WalksFromTheFrameShown_AndTheNextOneAsksTheSameRunForOneMore()
    {
        var t = Paused();
        var mark = t.Mark();
        t.Step(StepDirection.Forward, clock: At3);
        t.RunEnds(shown: At3);
        Assert.Contains(new Action.SeekDemux(At3), t.Since(mark));
        Assert.Contains(Run(1, StillFrameBound.After(At3)), t.Since(mark));
        t.Answers(StillFrameLanding.Shown(At4));

        var next = t.Step(StepDirection.Forward, clock: At4);
        Assert.Equal(
            [
                new Action.CompleteCommand(next, ItemCommandResult.Ok),
                new Action.RequestStillFrame(new StillFrameRequest(2, After: At4)),
            ],
            t.Actions
        );
        Assert.Null(t.Last.Awaited);

        t.Answers(StillFrameLanding.Shown(At5));
        Assert.Equal(
            [new Action.SeatClocks(At5, Shared: true), new Action.LandStillFrame(next, StillFrameLanding.Shown(At5))],
            t.Actions
        );
        Assert.Equal(1, t.State.Run);
    }

    [Fact]
    public void AStepFromTheEndOfTheStream_IsTakenLikeAnyOther()
    {
        var t = ItemRuntimeTranscript.Playing();
        t.Ends(ItemWork.Pump, ItemWorkEnding.Completed);
        t.Ends(ItemWork.Graph, ItemWorkEnding.Completed);

        var mark = t.Mark();
        t.Step(StepDirection.Backward, clock: At6);
        t.OkUntilIdle(shown: At5);

        Assert.Contains(Run(1, StillFrameBound.Before(At5)), t.Since(mark));
        Assert.Contains(new Action.PauseClocks(), t.Since(mark)); // the wallclock, which the controller's freeze leaves running
    }

    // ── From a still run ────────────────────────────────────────────────────

    [Fact]
    public void AStepForwardAfterAPausedSeek_GoesOnInItsRun_AndLetsItsAudioGo()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out _);
        t.Answers(StillFrameLanding.Shown(At2)); // the frame on screen at the target

        var step = t.Step(StepDirection.Forward, clock: At3);

        Assert.Equal(
            [
                new Action.CompleteCommand(step, ItemCommandResult.Ok),
                new Action.SetGates(ItemGates.StillWithoutAudio),
                new Action.RequestStillFrame(new StillFrameRequest(2, After: At2)),
            ],
            t.Actions
        );
    }

    [Fact]
    public void AStepBackAfterAPausedSeek_CountsFromItsFrame_NotFromItsTarget()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out _);
        t.Answers(StillFrameLanding.Shown(At2));

        var mark = t.Mark();
        t.Step(StepDirection.Backward, clock: At3);
        t.RunEnds(shown: null); // a still run has none of its own to report

        Assert.Contains(Run(2, StillFrameBound.Before(At2)), t.Since(mark));
        Assert.DoesNotContain(t.Since(mark), a => a is Action.SeatClocks);
    }

    [Fact]
    public void AStepOverAStillRunWhoseFrameTheSinkRefused_ShowsTheFrameAtThePosition()
    {
        var t = ItemRuntimeTranscript.StillAt(At3, out _);
        t.Answers(StillFrameLanding.Failed(Boom));

        var mark = t.Mark();
        t.Step(StepDirection.Forward, clock: At3);
        t.RunEnds(shown: null);

        Assert.Contains(Run(2, StillFrameBound.Covering(At3)), t.Since(mark));
    }

    // ── With no frame shown ─────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStepBeforeAnyFrame_ShowsTheOneAtThePosition_AndMovesThereWithIt(bool forward)
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize();
        t.Opened();
        t.WarmUp();
        t.OkUntilIdle();

        var mark = t.Mark();
        var step = t.Step(forward ? StepDirection.Forward : StepDirection.Backward, clock: At3, clockPaused: false); // the clock has not started
        Assert.Equal(ItemCommandResult.Cancelled, t.ResultsOf(step - 1).Single()); // the warm-up's, which waited
        t.RunEnds(shown: null);
        Assert.Contains(new Action.SeekDemux(At3), t.Since(mark));
        Assert.Contains(Run(1, StillFrameBound.Covering(At3)), t.Since(mark));

        t.Answers(StillFrameLanding.Shown(At2));
        Assert.Equal(
            [new Action.SeatClocks(At2, Shared: true), new Action.LandStillFrame(step, StillFrameLanding.Shown(At2))],
            t.Actions
        );
    }

    [Fact]
    public void AfterAReposition_NoFrameFromBeforeItCounts()
    {
        // A rewind to another clip of the same source holds with no run, so there is nothing to read.
        var t = ItemRuntimeTranscript.StillAt(At3, out _);
        t.Answers(StillFrameLanding.Shown(At3));
        t.Rewind(At6, clockPaused: true);
        t.OkUntilIdle();
        t.RunEnds(shown: null);

        var mark = t.Mark();
        t.Step(StepDirection.Backward, clock: At6);
        t.OkUntilIdle();

        Assert.DoesNotContain(new Action.ReadShownFrame(), t.Since(mark));
        Assert.Contains(Run(3, StillFrameBound.Covering(At6), itemStart: At6), t.Since(mark));
    }

    // ── Nothing to show ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("the walk")]
    [InlineData("the pacer")]
    public void AStepThatFindsNothing_EndsItsRun_AndTheNextOneCountsFromTheSameFrame(string whoSays)
    {
        var t = Paused();
        t.Step(StepDirection.Forward, clock: At6);
        t.RunEnds(shown: At5);
        if (whoSays == "the pacer")
        {
            t.Answers(StillFrameLanding.Shown(At6));
            t.Step(StepDirection.Forward, clock: At6);
        }
        var from = t.State.ShownFrame!.Value;

        var mark = t.Mark();
        var landed =
            whoSays == "the pacer" ? t.Answers(StillFrameLanding.None) : t.WalkEnds(StillFrameOutcome.None);
        Assert.Equal(StillFrameLanding.None, t.Landings[^1].Landing);
        Assert.DoesNotContain(landed.Actions, a => a is Action.SeatClocks);
        Assert.Contains(new Action.CancelRun(1), landed.Actions);
        Assert.Null(t.State.Still);

        t.Step(StepDirection.Backward, clock: At6);
        t.RunEnds(shown: null);
        Assert.Contains(Run(2, StillFrameBound.Before(from)), t.Since(mark));
        Assert.DoesNotContain(t.Since(mark), a => a is Action.SeatClocks or Action.RaiseEndOfStream);
    }

    [Fact]
    public void AStepBackOnTheFirstFrameOfTheSource_WalksFromItsStart_AndNoFurther()
    {
        var t = Paused();
        var mark = t.Mark();
        var step = t.Step(StepDirection.Backward);
        t.RunEnds(shown: TimeSpan.Zero);
        Assert.Contains(new Action.SeekDemux(TimeSpan.Zero), t.Since(mark));

        t.WalkEnds(StillFrameOutcome.BeganTooLate); // not from a source that keeps its word, but no walk follows
        Assert.Equal((step, StillFrameLanding.None), t.Landings[^1]);
    }

    // ── One at a time, and refusals ─────────────────────────────────────────

    [Theory]
    [InlineData("a paused seek's frame")]
    [InlineData("a step's frame")]
    [InlineData("a pause's frame, which nobody asked for")]
    [InlineData("a walk further back")]
    [InlineData("a paused seek that waits for its run to stop")]
    [InlineData("a pause that gives up its run")]
    public void AStepWhileAFrameHasNotLanded_IsBusy_AndLeavesEverythingAsItWas(string what)
    {
        ItemRuntimeTranscript t;
        switch (what)
        {
            case "a step's frame":
                t = Paused();
                t.Step(StepDirection.Forward);
                t.RunEnds(shown: At3);
                break;
            case "a pause's frame, which nobody asked for":
                t = ItemRuntimeTranscript.Playing(VideoAlone);
                t.Pause(frameShown: false);
                t.RunEnds(shown: null);
                Assert.Null(t.State.OpenRequest);
                break;
            case "a walk further back":
                t = ItemRuntimeTranscript.StillAt(At3, out _);
                t.WalkEnds(StillFrameOutcome.BeganTooLate);
                t.RunEnds();
                Assert.Equal(ItemWalkAction.SeekingDemux, t.State.WalkAction);
                break;
            case "a paused seek that waits for its run to stop":
                t = Paused();
                t.Seek(At3, clockPaused: true);
                t.OkUntilIdle();
                Assert.Equal(ItemCommandStage.Stopping, t.State.Command?.Stage);
                break;
            case "a pause that gives up its run":
                t = ItemRuntimeTranscript.Playing(VideoAlone);
                t.Pause(frameShown: false);
                Assert.Equal(ItemCommandStage.Stopping, t.State.Command?.Stage);
                break;
            default:
                t = ItemRuntimeTranscript.StillAt(At3, out _);
                break;
        }

        var before = t.State;
        var step = t.Step(StepDirection.Forward, clock: At3);

        Assert.Equal(before, t.State);
        Assert.Null(t.Last.Awaited);
        Assert.Equal(
            [new Action.CompleteCommand(step, ItemCommandResult.Ok), new Action.LandStillFrame(step, StillFrameLanding.Busy)],
            t.Actions
        );
    }

    [Theory]
    [InlineData("it plays")]
    [InlineData("a cover image")]
    [InlineData("no video")]
    [InlineData("not open")]
    [InlineData("prepared ahead")]
    [InlineData("faulted")]
    [InlineData("it cannot seek")]
    public void AStepThatCannotBeDone_IsAnsweredWithTheReason_BeforeAnythingIsStopped(string why)
    {
        var expected = why == "it cannot seek" ? ItemRefusal.CannotSeek : ItemRefusal.CannotStep;
        ItemRuntimeTranscript t;
        switch (why)
        {
            case "it plays":
                t = ItemRuntimeTranscript.Playing();
                break;
            case "a cover image":
                t = Paused(movingVideo: false);
                break;
            case "no video":
                t = Paused(ItemRuntimeTranscript.AudioAndVideo & ~(ItemResources.VideoDecoder | ItemResources.Pacer));
                break;
            case "not open":
                t = new ItemRuntimeTranscript();
                break;
            case "prepared ahead":
                t = new ItemRuntimeTranscript(ItemRuntimeState.Initial(attached: false));
                t.Initialize();
                t.Opened();
                break;
            case "faulted":
                t = Paused();
                t.Send(new Input.Faulted(Boom));
                break;
            default:
                t = Paused(canSeek: false);
                break;
        }

        var before = t.State;
        var step = t.Step(StepDirection.Backward, clock: At3, clockPaused: why != "it plays");

        Assert.Equal(before, t.State);
        Assert.Null(t.Last.Awaited);
        Assert.Equal(
            [
                new Action.CompleteCommand(step, ItemCommandResult.Ok),
                new Action.LandStillFrame(step, StillFrameLanding.Refused(expected)),
            ],
            t.Actions
        );
    }

    // ── What follows a step ─────────────────────────────────────────────────

    [Fact]
    public void APlayAfterAStep_OnAnItemWithAudio_StartsARunAtTheFrameShown()
    {
        var t = Paused();
        t.Step(StepDirection.Forward);
        t.RunEnds(shown: At3);
        t.Answers(StillFrameLanding.Shown(At4));

        var mark = t.Mark();
        var play = t.Play(At4, clockPaused: true);
        t.RunEnds(shown: null);

        Assert.Contains(new Action.StartRun(2, PumpAndGraph, ItemGraphPolicy.Rebuild, At4, null, HoldForSettle: false), t.Since(mark));
        Assert.Contains(new Action.SeatClocks(At4, Shared: true), t.Since(mark)); // with the audio sink's
        Assert.DoesNotContain(new Action.PlayStillRun(), t.Since(mark));
        Assert.Equal([ItemCommandResult.Ok], t.ResultsOf(play));
    }

    [Fact]
    public void APlayAfterAStep_OnAnItemWithoutAudio_GoesOnOverItsRun()
    {
        var t = Paused(VideoAlone);
        t.Step(StepDirection.Forward);
        t.RunEnds(shown: At3);
        t.Answers(StillFrameLanding.Shown(At4));

        var play = t.Play(At4, clockPaused: true);

        Assert.Equal(
            [
                new Action.SetGates(ItemGates.Closed),
                new Action.PlayStillRun(),
                new Action.DropKeptFrames(),
                new Action.ResumeClocks(),
                new Action.SetGates(ItemGates.Open),
                new Action.CompleteCommand(play, ItemCommandResult.Ok),
            ],
            t.Actions
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACommandBeforeAStepLands_TakesItsPlace_WithTheClocksWhereTheyWere(bool seeks)
    {
        var t = Paused();
        var step = t.Step(StepDirection.Backward, clock: At6);
        t.RunEnds(shown: At5);

        var mark = t.Mark();
        var target = seeks ? At1 : At6;
        if (seeks)
            t.Seek(target, clockPaused: true);
        else
            t.Play(target, clockPaused: true);
        t.RunEnds(shown: null);

        Assert.Equal((step, StillFrameLanding.Superseded), t.Landings[0]);
        Assert.Contains(new Action.SeekDemux(target), t.Since(mark));
        Assert.Equal([new Action.SeatClocks(target, Shared: true)], t.All.OfType<Action.SeatClocks>());
    }

    [Theory]
    [InlineData("as the audio sink activates", false)]
    [InlineData("as its run starts", false)]
    [InlineData("as a walk further back starts its run", true)]
    public void AStepCutShortPastItsSeek_LeavesNoPlaceToPlayFrom_SoThePlayRepositions(string when, bool walkedBack)
    {
        // The decoders are at the step's aim by then, and the clocks are not.
        var t = Paused();
        t.Step(StepDirection.Backward, clock: At6);
        t.OkUntilIdle();
        t.Ends(ItemWork.Pump);
        t.Ends(ItemWork.Graph);
        t.Send(new Input.Performed(ItemActionOutcome.Ok) { Progress = new ItemRunProgress(At6, At5) });
        if (walkedBack)
        {
            t.OkUntilIdle();
            t.WalkEnds(StillFrameOutcome.BeganTooLate);
            t.RunEnds();
            t.Ok();
            Assert.Equal(ItemWalkAction.StartingRun, t.State.WalkAction);
            t.Play(At6, clockPaused: true);
        }
        else
        {
            while (t.Last.Awaited is not (Action.ActivateAudio or Action.StartRun) || (when == "as its run starts" && t.Last.Awaited is Action.ActivateAudio))
                t.Ok();
        }
        var mark = t.Mark();
        t.Fails(Boom);
        Assert.NotEqual(ItemRunStatus.Idle, t.State.Status);
        if (!walkedBack)
            t.Play(At6, clockPaused: true);
        t.OkUntilIdle(shown: null);

        Assert.Contains(new Action.SeekDemux(At6), t.Since(mark));
        Assert.Contains(t.Since(mark), a => a is Action.StartRun { Floor: var floor, Still: null } && floor == At6);
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
    }

    // ── A clip ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false, 3, 5)] // inside it
    [InlineData(true, 3, 5)]
    [InlineData(true, 6, null)] // past its end, after a seek: the source's own end stops it
    [InlineData(false, 6, null)]
    public void ARunOfAStep_StopsAtTheClipsEnd_WhenTheFrameItCountsFromIsBeforeIt(bool forward, int from, int? end)
    {
        var t = new ItemRuntimeTranscript();
        t.Initialize(At1, At5);
        t.Opened();
        t.OkUntilIdle();
        t.Seek(TimeSpan.FromSeconds(from));
        t.RunEnds(shown: null);
        t.Answers(StillFrameLanding.Shown(TimeSpan.FromSeconds(from)));
        if (forward)
        {
            // A forward step goes on in the seek's run, which has the same end, so take the run away.
            t.Step(StepDirection.Forward);
            t.Answers(StillFrameLanding.None);
        }

        var mark = t.Mark();
        t.Step(forward ? StepDirection.Forward : StepDirection.Backward);
        t.RunEnds(shown: null);

        var start = Assert.Single(t.Since(mark).OfType<Action.StartRun>());
        Assert.Equal(end is { } e ? TimeSpan.FromSeconds(e) : null, start.End);
        Assert.Equal(At1, start.Still?.ItemStart);
    }

    [Fact]
    public void AFrameInsideTheClip_ShownByASeekPastItsEnd_IsNotSteppedPastThatEnd()
    {
        // The video has a gap, so the frame on screen past the end is one from before it. The seek's run
        // reads to the end of the source, and a step that went on in it would leave the clip.
        var t = new ItemRuntimeTranscript();
        t.Initialize(end: At5);
        t.Opened();
        t.Seek(At6);
        t.OkUntilIdle();
        t.Answers(StillFrameLanding.Shown(At4));

        var mark = t.Mark();
        t.Step(StepDirection.Forward, clock: At6);
        t.RunEnds(shown: null);

        var start = Assert.Single(t.Since(mark).OfType<Action.StartRun>());
        Assert.Equal(At5, start.End);
        Assert.Equal(StillFrameBound.After(At4), start.Still?.Bound);
    }

    [Fact]
    public void AStepBackIntoTheClip_LeavesARunThatWouldPlayPastIt_SoThePlayStartsAnother()
    {
        var t = ItemRuntimeTranscript.Playing(VideoAlone, end: At5);
        t.Pause();
        t.Seek(At6, clockPaused: true);
        t.RunEnds(shown: null);
        t.Answers(StillFrameLanding.Shown(At6));
        t.Step(StepDirection.Backward, clock: At6);
        t.RunEnds(shown: null);
        t.Answers(StillFrameLanding.Shown(At4));

        var mark = t.Mark();
        t.Play(At4, clockPaused: true);
        t.RunEnds(shown: null);

        Assert.Equal(At5, Assert.Single(t.Since(mark).OfType<Action.StartRun>()).End);
    }

    // ── Any steps over any source ───────────────────────────────────────────

    [Theory]
    [InlineData("audio and video")]
    [InlineData("audio masters the video")]
    [InlineData("video only")]
    public void Steps_MoveOneFrameAtATime_AndStopAtBothEnds_WithThePositionOnTheFrameShown(string item)
    {
        var resources = item switch
        {
            "audio and video" => ItemRuntimeTranscript.AudioAndVideo,
            "audio masters the video" => AudioMasters,
            _ => VideoAlone,
        };

        // Distinct times at uneven gaps, the frame shown when the item paused, and the steps.
        var source =
            from gaps in Gen.Int[1, 900].Array[1, 12]
            from shown in Gen.Int[0, gaps.Length - 1]
            from forward in Gen.Bool.Array[1, 24]
            select (Times: gaps.Select((_, i) => TimeSpan.FromMilliseconds(gaps.Take(i + 1).Sum())).ToArray(), Shown: shown, Forward: forward);

        source.Sample(
            (times, at, forward) =>
            {
                var t = Paused(resources);
                var clock = times[at] + TimeSpan.FromMicroseconds(1); // it ran on a little
                TimeSpan? shownByRun = times[at];
                foreach (var goesForward in forward)
                {
                    var mark = t.Mark();
                    var step = t.Step(goesForward ? StepDirection.Forward : StepDirection.Backward, clock);
                    t.RunEnds(shownByRun);
                    shownByRun = null; // from here on the runs are still ones

                    var wanted = Wanted(t.Since(mark));
                    var index = Array.FindLastIndex(times, x => wanted.Kind == StillFrameBoundKind.Before && x < wanted.Time);
                    if (wanted.Kind == StillFrameBoundKind.After)
                        index = Array.FindIndex(times, x => x > wanted.Time);
                    var next = goesForward ? at + 1 : at - 1;
                    if (next < 0 || next == times.Length)
                    {
                        Assert.Equal(-1, index);
                        t.Answers(StillFrameLanding.None);
                        Assert.Equal((step, StillFrameLanding.None), t.Landings[^1]);
                    }
                    else
                    {
                        Assert.Equal(next, index);
                        at = next;
                        t.Answers(StillFrameLanding.Shown(times[at]));
                        Assert.Equal((step, StillFrameLanding.Shown(times[at])), t.Landings[^1]);
                    }
                    if (t.All.OfType<Action.SeatClocks>().LastOrDefault() is { } seat)
                        clock = seat.Target;
                    Assert.InRange(clock, times[at], times[at] + TimeSpan.FromMicroseconds(1));
                }
                Assert.Equal(forward.Length, t.Landings.Count);
                Assert.Equal(0, t.Count<Action.RaiseEndOfStream>());
            },
            iter: 2_000
        );

        // The frame asked for: by a run that selects it, or by the run that has shown the one before.
        static StillFrameBound Wanted(IReadOnlyList<Action> actions) =>
            actions.OfType<Action.StartRun>().SingleOrDefault() is { } run
                ? run.Still!.Value.Bound
                : StillFrameBound.After(actions.OfType<Action.RequestStillFrame>().Single().Request.After!.Value);
    }

    // ── Over kept frames ────────────────────────────────────────────────────

    [Fact]
    public void AStepToAKeptFrame_StartsARunOfItsGraphAlone_AndPositionsNothing()
    {
        var t = Paused();
        t.Window = Kept(At1, At2, At3, At4);

        var mark = t.Mark();
        var step = t.Step(StepDirection.Backward, clock: At3);
        t.RunEnds(shown: At3);

        var run = Assert.Single(t.Since(mark).OfType<Action.StartRun>());
        Assert.Equal(ItemWork.Graph, run.Work);
        Assert.Equal(1, run.Still!.Value.Kept); // the frame at 2 s
        Assert.False(run.Still.Value.Fills);
        Assert.DoesNotContain(t.Since(mark), a => a is Action.SeekDemux or Action.ResetDecoders or Action.DeactivateAudio);

        t.Answers(StillFrameLanding.Shown(At2));
        Assert.Equal((step, StillFrameLanding.Shown(At2)), t.Landings[^1]);
        Assert.Equal(new PausedFrameCounts(1, 0, 0), t.State.FrameCounts);
    }

    [Fact]
    public void AStepTheKeptFramesCannotAnswer_Walks_AndFillsThemAgain()
    {
        var t = Paused();
        t.Window = Kept(At3, At4); // whether another frame lies before 3 s is not known

        var mark = t.Mark();
        t.Step(StepDirection.Backward, clock: At3);
        t.RunEnds(shown: At3);

        Assert.Contains(Run(1, StillFrameBound.Before(At3)), t.Since(mark));
        Assert.Equal(new PausedFrameCounts(0, 1, 0), t.State.FrameCounts);
    }

    [Fact]
    public void AStepWithNothingKept_CountsAsAMissWithoutAWindow()
    {
        var t = Paused();
        t.Step(StepDirection.Backward, clock: At3);
        t.RunEnds(shown: At3);

        Assert.Equal(new PausedFrameCounts(0, 0, 1), t.State.FrameCounts);
    }

    [Fact]
    public void AStepBackFromTheFirstFrameOfTheSource_IsAnsweredWithoutARun()
    {
        var t = Paused();
        t.Window = Kept(fromStart: true, At1, At2);

        var mark = t.Mark();
        var step = t.Step(StepDirection.Backward, clock: At1);
        t.RunEnds(shown: At1);

        Assert.Equal((step, StillFrameLanding.None), t.Landings[^1]);
        Assert.Empty(t.Since(mark).OfType<Action.StartRun>());
        Assert.Equal(new PausedFrameCounts(1, 0, 0), t.State.FrameCounts);
    }

    [Fact]
    public void AForwardStepOverKeptFrames_GoesOnInItsRun_UntilTheyRunOut_AndThenWalks()
    {
        var t = Paused();
        t.Window = Kept(At1, At2, At3);
        t.Step(StepDirection.Backward, clock: At3);
        t.RunEnds(shown: At3);
        t.Answers(StillFrameLanding.Shown(At2));

        var mark = t.Mark();
        t.Step(StepDirection.Forward, clock: At2);
        Assert.Contains(t.Since(mark).OfType<Action.RequestStillFrame>(), r => r.Request.After == At2);
        Assert.Empty(t.Since(mark).OfType<Action.StartRun>());
        t.Answers(StillFrameLanding.Shown(At3));

        mark = t.Mark();
        t.Step(StepDirection.Forward, clock: At3);
        t.RunEnds(shown: At3);
        Assert.Contains(Run(2, StillFrameBound.After(At3)), t.Since(mark));
        Assert.Equal(new PausedFrameCounts(2, 1, 0), t.State.FrameCounts);
    }

    [Fact]
    public void AForwardStepPastTheLastFrameOfTheSource_IsAnsweredOverTheRunThatShowedIt()
    {
        var t = Paused();
        t.Window = Kept(At1, At2, At3).End(runEnd: null);
        t.Step(StepDirection.Forward, clock: At2);
        t.RunEnds(shown: At2);
        t.Answers(StillFrameLanding.Shown(At3));

        var mark = t.Mark();
        var step = t.Step(StepDirection.Forward, clock: At3);

        Assert.Equal((step, StillFrameLanding.None), t.Landings[^1]);
        Assert.DoesNotContain(t.Since(mark), a => a is Action.CancelRun or Action.StartRun or Action.RequestStillFrame);
        Assert.Equal(At3, t.State.ShownFrame);
    }

    [Fact]
    public void APlayAfterAStepToAKeptFrame_DropsThem_AndRepositionsToTheFrameShown()
    {
        var t = Paused(VideoAlone);
        t.Step(StepDirection.Backward, clock: At4);
        t.RunEnds(shown: At4);
        t.Answers(StillFrameLanding.Shown(At3)); // which decoded the frames that are kept
        t.Window = Kept(At1, At2, At3);
        t.Step(StepDirection.Backward, clock: At3);
        t.RunEnds(shown: At3);
        t.Answers(StillFrameLanding.Shown(At2));

        var mark = t.Mark();
        t.Play(At2, clockPaused: true);
        t.RunEnds(shown: At2);

        Assert.Single(t.Since(mark).OfType<Action.DropKeptFrames>());
        Assert.DoesNotContain(new Action.PlayStillRun(), t.Since(mark));
        Assert.Contains(new Action.SeekDemux(At2), t.Since(mark));
    }

    [Fact]
    public void ASeekThatWaits_ToAKeptFrame_StartsARunOfItsGraphAlone_OnceTheClocksAreOnItsTarget()
    {
        var t = SteppedBack();
        t.Window = Kept(At1, At2, At3);
        var target = At1 + (At2 - At1) / 2;

        var mark = t.Mark();
        var seek = t.Seek(target, clockPaused: true, wantsFrame: true);
        t.RunEnds(shown: At3);

        var run = Assert.Single(t.Since(mark).OfType<Action.StartRun>());
        Assert.Equal((ItemWork.Graph, (int?)0), (run.Work, run.Still!.Value.Kept)); // the frame at 1 s
        Assert.DoesNotContain(t.Since(mark), a => a is Action.SeekDemux or Action.ResetDecoders or Action.DeactivateAudio);
        Assert.Equal(new Action.SeatClocks(target, true), Assert.Single(t.Since(mark).OfType<Action.SeatClocks>()));

        // The position stays on the target, whatever the time of the frame.
        t.Answers(StillFrameLanding.Shown(At1));
        Assert.Equal((seek, StillFrameLanding.Shown(At1)), t.Landings[^1]);
        Assert.Single(t.Since(mark).OfType<Action.SeatClocks>());
        Assert.Equal(1, t.State.FrameCounts.Hits);

        // A step counts from the frame, and goes on in the run.
        mark = t.Mark();
        t.Step(StepDirection.Forward, clock: target);
        Assert.Contains(t.Since(mark).OfType<Action.RequestStillFrame>(), r => r.Request.After == At1);
        Assert.Empty(t.Since(mark).OfType<Action.StartRun>());
    }

    [Theory]
    [InlineData(true)] // to a time the kept frames do not cover
    [InlineData(false)] // to one they do, with no caller that waits
    public void AnyOtherPausedSeek_Decodes_AndLeavesTheKeptFrames(bool wantsFrame)
    {
        var t = SteppedBack();
        t.Window = Kept(At1, At2, At3);
        var target = wantsFrame ? At4 : At2;

        var mark = t.Mark();
        t.Seek(target, clockPaused: true, wantsFrame);
        t.RunEnds(shown: At3);

        Assert.Contains(new Action.SeekDemux(target), t.Since(mark));
        var run = Assert.Single(t.Since(mark).OfType<Action.StartRun>());
        Assert.Equal((null, wantsFrame), (run.Still!.Value.Kept, run.Still.Value.Fills));
        Assert.Empty(t.Since(mark).OfType<Action.DropKeptFrames>());
        Assert.Equal((0, wantsFrame ? 1 : 0), (t.State.FrameCounts.Hits, t.State.FrameCounts.MissesInWindow));
    }

    [Fact]
    public void APlayAfterASeekToAKeptFrame_RepositionsToTheTarget()
    {
        var t = SteppedBack();
        t.Window = Kept(At1, At2, At3);
        t.Seek(At2, clockPaused: true, wantsFrame: true);
        t.RunEnds(shown: At3);
        t.Answers(StillFrameLanding.Shown(At2));

        var mark = t.Mark();
        t.Play(At2, clockPaused: true);
        t.RunEnds(shown: At2);

        Assert.Single(t.Since(mark).OfType<Action.DropKeptFrames>());
        Assert.DoesNotContain(new Action.PlayStillRun(), t.Since(mark));
        Assert.Contains(new Action.SeekDemux(At2), t.Since(mark));
    }

    // The item was moved to a clip that starts past the last frame of the source, which the kept ones show.
    [Fact]
    public void ASeekThatWaits_WhereTheKeptFramesShowThereIsNone_IsAnsweredWithoutARun_AtItsTarget()
    {
        var t = SteppedBack();
        t.Window = Kept(At1, At2, At3).End(runEnd: null);
        t.Rewind(At4, clockPaused: true);
        t.RunEnds(shown: At3);

        var mark = t.Mark();
        var seek = t.Seek(At4, clockPaused: true, wantsFrame: true);
        t.OkUntilIdle(shown: null);

        Assert.Equal((seek, StillFrameLanding.None), t.Landings[^1]);
        Assert.Contains(new Action.SeatClocks(At4, true), t.Since(mark));
        Assert.DoesNotContain(t.Since(mark), a => a is Action.StartRun or Action.SeekDemux);
        Assert.Null(t.State.Command);
    }

    // ── Scenes ──────────────────────────────────────────────────────────────

    // Paused on the frame at 3 s by a step, whose walk kept its frames.
    private static ItemRuntimeTranscript SteppedBack()
    {
        var t = Paused();
        t.Step(StepDirection.Backward, clock: At4);
        t.RunEnds(shown: At4);
        t.Answers(StillFrameLanding.Shown(At3));
        return t;
    }

    // Frames of one walk, a byte each.
    private static PausedFrameWindow Kept(params TimeSpan[] times) => Kept(fromStart: false, times);

    private static PausedFrameWindow Kept(bool fromStart, params TimeSpan[] times) =>
        times.Aggregate(PausedFrameWindow.Empty.BeginWalk(fromStart), static (w, t) => w.Offer(t, 1, 1000).Next);

    private static ItemRuntimeTranscript Paused(
        ItemResources resources = ItemRuntimeTranscript.AudioAndVideo,
        bool movingVideo = true,
        bool canSeek = true
    )
    {
        var t = ItemRuntimeTranscript.Playing(resources, movingVideo: movingVideo, canSeek: canSeek);
        t.Pause(At3);
        t.OkUntilIdle();
        return t;
    }

    private static Action.StartRun Run(int run, StillFrameBound bound, TimeSpan? itemStart = null) =>
        new(
            run,
            PumpAndGraph,
            ItemGraphPolicy.Rebuild,
            bound.Time,
            null,
            HoldForSettle: false,
            new StillRunStart(bound, itemStart, FromSourceStart: StillFrameWalk.Toward(bound).FromSourceStart) { Fills = true }
        );
}

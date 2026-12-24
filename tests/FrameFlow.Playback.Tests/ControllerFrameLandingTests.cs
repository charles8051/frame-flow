// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Playback.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// The rows of the frame-step spec's semantics table, asked of the real
/// controller over the real playlist session and item runtime, with <see cref="FakeItemMedia"/> under
/// them. The media stands in for the pacer: a test answers for it.
/// </summary>
public sealed class ControllerFrameLandingTests
{
    private static readonly TimeSpan Bound = ItemRuntimeRig.Bound;
    private static readonly TimeSpan At3 = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan At6 = TimeSpan.FromSeconds(6);

    // ── The frame is shown ──────────────────────────────────────────────────

    [Fact]
    public async Task ASeekThatPlaysOn_CompletesWithItsFrame_AndHoldsNoCommandMeanwhile()
    {
        await using var rig = await Rig.PlayingAsync();
        var landing = rig.Controller.SeekToFrameAsync(At3);
        var answer = await rig.Media.FirstFrameAsked().WaitAsync(Bound);

        // The command queue goes on while the call waits.
        Assert.True((await rig.Controller.SetRepeatModeAsync(RepeatMode.One).WaitAsync(Bound)).IsSuccess);
        Assert.False(landing.IsCompleted);
        answer(StillFrameLanding.Shown(At3));

        AssertShown(await landing.WaitAsync(Bound), At3, rig.Media.RunTimelines[^1]);
        Assert.Equal(PlaybackState.Playing, rig.Controller.State);
    }

    [Fact]
    public async Task ASeekWhilePaused_CompletesWithItsFrame_AndStaysPaused()
    {
        await using var rig = await Rig.PausedAsync();
        var landing = rig.Controller.SeekToFrameAsync(At3);
        var answer = await rig.Media.StillFrameAsked().WaitAsync(Bound);
        Assert.False(landing.IsCompleted);

        // Past the last frame it is the last frame, whose time is not the target.
        answer(StillFrameLanding.Shown(TimeSpan.FromSeconds(2)));

        AssertShown(await landing.WaitAsync(Bound), TimeSpan.FromSeconds(2), rig.Media.RunTimelines[^1]);
        Assert.Equal(PlaybackState.Paused, rig.Controller.State);
    }

    [Fact]
    public async Task APauseBeforeAPlayingSeeksFrame_CompletesTheCallWithTheStillFrame()
    {
        await using var rig = await Rig.PlayingAsync();
        var landing = rig.Controller.SeekToFrameAsync(At3);
        await rig.Media.FirstFrameAsked().WaitAsync(Bound);
        rig.Media.HasShownFrame = false;

        Assert.True((await rig.Controller.PauseAsync().WaitAsync(Bound)).IsSuccess);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At3));

        AssertShown(await landing.WaitAsync(Bound), At3, rig.Media.RunTimelines[^1]);
        Assert.Equal(PlaybackState.Paused, rig.Controller.State);
    }

    [Fact]
    public async Task APauseWhilePaused_WithASeekUnderWay_ChangesNothing_AndTheFrameStillComes()
    {
        await using var rig = await Rig.PausedAsync();
        rig.Media.HoldSeeks();
        var seeking = rig.Next(SubstrateSession.Step.SeekingDemux);
        var landing = rig.Controller.SeekToFrameAsync(At3);
        await seeking.WaitAsync(Bound);
        Assert.Equal(SeekState.SeekInProgress, rig.Controller.SeekingState);

        var pause = await rig.Controller.PauseAsync().WaitAsync(Bound); // refused, and not after the seek
        Assert.Equal(ErrorCategory.InvalidOperation, pause.Error?.Category);
        Assert.False(landing.IsCompleted);

        rig.Media.ReleaseSeek();
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At3));
        AssertShown(await landing.WaitAsync(Bound), At3, rig.Media.RunTimelines[^1]);
    }

    [Fact]
    public async Task ASkipBeforeTheFirstPlay_SupersedesNothing()
    {
        await using var rig = await Rig.LoadedAsync(sources: 2);
        var landing = rig.Controller.SeekToFrameAsync(At3);
        var answer = await rig.Media.StillFrameAsked().WaitAsync(Bound);

        rig.Coordinator.RequestSkip();
        await rig.Session.WhenIdleAsync().WaitAsync(Bound);
        answer(StillFrameLanding.Shown(At3));

        AssertShown(await landing.WaitAsync(Bound), At3, rig.Media.RunTimelines[^1]);
    }

    [Fact]
    public async Task ASeekFromEnded_CompletesWithItsFrame_AndLeavesThePlayerPaused()
    {
        await using var rig = await Rig.EndedAsync();

        var landing = rig.Controller.SeekToFrameAsync(At3);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At3));

        AssertShown(await landing.WaitAsync(Bound), At3, rig.Media.RunTimelines[^1]);
        Assert.Equal(PlaybackState.Paused, rig.Controller.State);
    }

    // ── There is none ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASeekWithNoVideoToShow_IsCarriedOut_WithNoFrame(bool playing)
    {
        await using var rig = playing
            ? await Rig.PlayingAsync(MediaShape.AudioOnly)
            : await Rig.PausedAsync(MediaShape.AudioAndVideo with { Picture = true });

        var landing = await rig.Controller.SeekToFrameAsync(At3).WaitAsync(Bound);

        Assert.Equal(new FrameLanding(FrameLandingOutcome.NoFrame, TimeSpan.Zero, TimelineId.None), landing.Value);
        Assert.Contains("Seek(3)", rig.Log.Calls);
    }

    [Fact]
    public async Task ASeekThatPlaysPastTheLastFrame_IsCarriedOut_WithNoFrame()
    {
        await using var rig = await Rig.PlayingAsync();
        var landing = rig.Controller.SeekToFrameAsync(At6);
        (await rig.Media.FirstFrameAsked().WaitAsync(Bound))(StillFrameLanding.None);

        Assert.Equal(FrameLandingOutcome.NoFrame, (await landing.WaitAsync(Bound)).Value.Outcome);
    }

    // ── A newer command takes its place ─────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewerSeek_SupersedesTheOlderCall_AndEachGetsItsOwnAnswer(bool playing)
    {
        await using var rig = playing ? await Rig.PlayingAsync() : await Rig.PausedAsync();
        Task<Action<StillFrameLanding>> Asked(int count) =>
            playing ? rig.Media.FirstFrameAsked(count) : rig.Media.StillFrameAsked(count);

        var older = rig.Controller.SeekToFrameAsync(At3);
        var olderAnswer = await Asked(1).WaitAsync(Bound);
        var newer = rig.Controller.SeekToFrameAsync(At6);
        AssertSuperseded(await older.WaitAsync(Bound));

        // The older frame's answer was on its way.
        var newerAnswer = await Asked(2).WaitAsync(Bound);
        olderAnswer(StillFrameLanding.Shown(At3));
        newerAnswer(StillFrameLanding.Shown(At6));

        AssertShown(await newer.WaitAsync(Bound), At6, rig.Media.RunTimelines[^1]);
    }

    [Fact]
    public async Task ManySeeksAtOnce_EachGetOneAnswer_AndOnlyTheLastIsShown()
    {
        await using var rig = await Rig.PausedAsync();
        rig.Media.HoldSeeks();
        var seeking = rig.Next(SubstrateSession.Step.SeekingDemux);
        var calls = new List<Task<Result<FrameLanding>>> { rig.Controller.SeekToFrameAsync(TimeSpan.FromSeconds(1)) };
        await seeking.WaitAsync(Bound);

        // While the first holds the runtime, the ones behind it are cancelled before it takes them.
        for (var i = 2; i <= 6; i++)
            calls.Add(rig.Controller.SeekToFrameAsync(TimeSpan.FromSeconds(i)));
        await rig.Controller.SetRepeatModeAsync(RepeatMode.One).WaitAsync(Bound); // behind them in the queue
        rig.Media.ReleaseSeek();
        foreach (var older in calls.SkipLast(1))
            AssertSuperseded(await older.WaitAsync(Bound));

        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At6));
        AssertShown(await calls[^1].WaitAsync(Bound), At6, rig.Media.RunTimelines[^1]);
    }

    [Fact]
    public async Task AnOrdinarySeek_SupersedesACallThatWaits()
    {
        await using var rig = await Rig.PlayingAsync();
        var landing = rig.Controller.SeekToFrameAsync(At3);
        await rig.Media.FirstFrameAsked().WaitAsync(Bound);

        await rig.Controller.SeekAsync(At6).WaitAsync(Bound);

        AssertSuperseded(await landing.WaitAsync(Bound));
    }

    [Fact]
    public async Task APlayBeforeThePausedSeeksFrame_SupersedesTheCall()
    {
        await using var rig = await Rig.PausedAsync();
        var landing = rig.Controller.SeekToFrameAsync(At3);
        await rig.Media.StillFrameAsked().WaitAsync(Bound);

        Assert.True((await rig.Controller.PlayAsync().WaitAsync(Bound)).IsSuccess);

        AssertSuperseded(await landing.WaitAsync(Bound));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASkipThatTakesEffect_SupersedesTheCall(bool playing)
    {
        await using var rig = playing ? await Rig.PlayingAsync(sources: 2) : await Rig.PausedAsync(sources: 2);
        var landing = rig.Controller.SeekToFrameAsync(At3);
        await (playing ? rig.Media.FirstFrameAsked() : rig.Media.StillFrameAsked()).WaitAsync(Bound);

        rig.Coordinator.RequestSkip();

        AssertSuperseded(await landing.WaitAsync(Bound));
    }

    [Fact]
    public async Task ASkipThatEndsTheQueue_SupersedesTheCall_AndTheItemStillShowsItsFrame()
    {
        await using var rig = await Rig.PlayingAsync();
        var landing = rig.Controller.SeekToFrameAsync(At3);
        await rig.Media.FirstFrameAsked().WaitAsync(Bound);
        rig.Media.HasShownFrame = false;
        var ended = rig.WhenState(PlaybackState.Ended);

        rig.Coordinator.RequestSkip();

        AssertSuperseded(await landing.WaitAsync(Bound));
        await rig.Media.StillFrameAsked().WaitAsync(Bound);
        await ended.WaitAsync(Bound);
    }

    [Fact]
    public async Task AnUnload_SupersedesTheCall()
    {
        await using var rig = await Rig.PlayingAsync();
        var landing = rig.Controller.SeekToFrameAsync(At3);
        await rig.Media.FirstFrameAsked().WaitAsync(Bound);

        Assert.True((await rig.Controller.UnloadAsync().WaitAsync(Bound)).IsSuccess);

        AssertSuperseded(await landing.WaitAsync(Bound));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADispose_SupersedesTheCall_WhetherItsSeekHasStartedOrNot(bool started)
    {
        var rig = await Rig.PausedAsync();
        Task<Result<FrameLanding>> landing;
        if (started)
        {
            landing = rig.Controller.SeekToFrameAsync(At3);
            await rig.Media.StillFrameAsked().WaitAsync(Bound);
            await rig.DisposeAsync();
        }
        else
        {
            // The dispatch loop is inside a play that its media holds, so the seek waits behind it.
            var holding = rig.Audio.HoldResume();
            var play = rig.Controller.PlayAsync();
            await holding.WaitAsync(Bound);
            landing = rig.Controller.SeekToFrameAsync(At3);
            await rig.DisposeAsync();
            await play.WaitAsync(Bound);
        }

        AssertSuperseded(await landing.WaitAsync(Bound));
    }

    // ── It fails ────────────────────────────────────────────────────────────

    [Fact]
    public async Task ASeekWithNothingLoaded_FailsAsAnySeekDoes()
    {
        await using var rig = new Rig(MediaShape.AudioAndVideo, sources: 1);

        var landing = await rig.Controller.SeekToFrameAsync(At3).WaitAsync(Bound);

        Assert.Equal(ErrorCategory.InvalidOperation, landing.Error?.Category);
    }

    [Fact]
    public async Task AFaultBeforeTheFrame_FailsTheCall_WithTheFault()
    {
        await using var rig = await Rig.PlayingAsync();
        var landing = rig.Controller.SeekToFrameAsync(At3);
        await rig.Media.FirstFrameAsked().WaitAsync(Bound);
        var fault = new InvalidOperationException("The graph broke.");

        (await rig.Media.Started(ItemWork.Graph, 2).WaitAsync(Bound)).Fault(fault);

        Assert.Same(fault, (await landing.WaitAsync(Bound)).Error?.Inner);
    }

    [Fact]
    public async Task ASinkThatThrowsOnTheFrame_FailsTheCall_AsTheSinks()
    {
        await using var rig = await Rig.PlayingAsync();
        var landing = rig.Controller.SeekToFrameAsync(At3);
        var thrown = new InvalidOperationException("The device is gone.");
        (await rig.Media.FirstFrameAsked().WaitAsync(Bound))(
            StillFrameLanding.Failed(new SinkFailedException("The video sink threw on the frame.", thrown))
        );

        var error = (await landing.WaitAsync(Bound)).Error;
        Assert.Equal(ErrorCategory.Sink, error?.Category);
        Assert.Same(thrown, error?.Inner);
        Assert.Equal(PlaybackState.Playing, rig.Controller.State);
    }

    // ── The caller stops waiting ────────────────────────────────────────────

    [Fact]
    public async Task ATokenCancelledBeforeTheCommandStarts_CancelsTheTask_AndNothingIsSought()
    {
        await using var rig = await Rig.PausedAsync();
        using var cancel = new CancellationTokenSource();

        // Behind a play that its media holds, so it is in the queue when it is cancelled.
        var holding = rig.Audio.HoldResume();
        var play = rig.Controller.PlayAsync();
        await holding.WaitAsync(Bound);
        var landing = rig.Controller.SeekToFrameAsync(At3, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => landing.WaitAsync(Bound));
        Assert.True(landing.IsCanceled);

        rig.Audio.ReleaseResume();
        await play.WaitAsync(Bound);
        await rig.Controller.SetRepeatModeAsync(RepeatMode.One).WaitAsync(Bound); // behind the seek in the queue
        Assert.Empty(rig.Log.Of("Seek("));
    }

    [Fact]
    public async Task ATokenCancelledOnceTheSeekHasStarted_CancelsTheTask_AndTheSeekGoesOn()
    {
        await using var rig = await Rig.PausedAsync();
        using var cancel = new CancellationTokenSource();
        var landing = rig.Controller.SeekToFrameAsync(At3, cancel.Token);
        var answer = await rig.Media.StillFrameAsked().WaitAsync(Bound);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => landing.WaitAsync(Bound));
        Assert.True(landing.IsCanceled);
        answer(StillFrameLanding.Shown(At3)); // nobody waits, and nothing breaks

        // The still run is there, and a play goes on over it.
        Assert.True((await rig.Controller.PlayAsync().WaitAsync(Bound)).IsSuccess);
        Assert.Equal(1, rig.Log.Count("PlayStillRun"));
    }

    [Fact]
    public async Task ACallersContinuation_DoesNotRunOnTheRuntimesStepLoop()
    {
        await using var rig = await Rig.PlayingAsync();
        var landing = rig.Controller.SeekToFrameAsync(At3);
        var answer = await rig.Media.FirstFrameAsked().WaitAsync(Bound);

        // A pause needs the step loop, so one waited for on that loop would never end.
        var paused = landing.ContinueWith(
            _ => rig.Controller.PauseAsync().Wait(Bound),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
        answer(StillFrameLanding.Shown(At3));

        Assert.True(await paused.WaitAsync(Bound * 2), "The pause waited for the loop it ran on.");
    }

    // ── A step ──────────────────────────────────────────────────────────────

    private static readonly TimeSpan At2 = TimeSpan.FromSeconds(2);
    private static readonly FrameLanding NoFrame = new(FrameLandingOutcome.NoFrame, TimeSpan.Zero, TimelineId.None);

    [Fact]
    public async Task AStep_CompletesWithItsFrame_WithThePositionOnIt_AndHoldsNoCommandMeanwhile()
    {
        await using var rig = await Rig.PausedAsync();
        rig.Media.ShownAt = At3;
        var step = rig.Controller.StepAsync(StepDirection.Backward);
        var answer = await rig.Media.StillFrameAsked().WaitAsync(Bound);

        Assert.True((await rig.Controller.SetRepeatModeAsync(RepeatMode.One).WaitAsync(Bound)).IsSuccess);
        Assert.False(step.IsCompleted);
        Assert.Equal(SeekState.NotSeeking, rig.Controller.SeekingState);
        answer(StillFrameLanding.Shown(At2));

        AssertShown(await step.WaitAsync(Bound), At2, rig.Media.RunTimelines[^1]);
        Assert.Equal(At2, rig.Controller.Position);
        Assert.Equal(PlaybackState.Paused, rig.Controller.State);
        Assert.Contains(rig.Log.Calls, c => c.Contains("still Before 3 from", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ForwardSteps_OneAfterTheOther_StayInOneRun_OnItsTimeline()
    {
        await using var rig = await Rig.PausedAsync();
        var timelines = new HashSet<TimelineId>();
        for (var n = 1; n <= 3; n++)
        {
            var step = rig.Controller.StepAsync(StepDirection.Forward);
            (await rig.Media.StillFrameAsked(n).WaitAsync(Bound))(StillFrameLanding.Shown(TimeSpan.FromSeconds(1 + n)));
            timelines.Add((await step.WaitAsync(Bound)).Value.Timeline);
            Assert.Equal(TimeSpan.FromSeconds(1 + n), rig.Controller.Position);
        }

        Assert.Single(timelines);
        Assert.Single(rig.Log.Of("Seek("));
    }

    [Fact]
    public async Task AStepOfAnItemThatHasNotPlayed_ShowsTheFrameAtThePosition()
    {
        await using var rig = await Rig.LoadedAsync();
        var step = rig.Controller.StepAsync(StepDirection.Forward);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(TimeSpan.Zero));

        AssertShown(await step.WaitAsync(Bound), TimeSpan.Zero, rig.Media.RunTimelines[^1]);
        Assert.Equal(PlaybackState.Paused, rig.Controller.State);
    }

    [Theory]
    [InlineData("nothing is loaded")]
    [InlineData("it is unloaded")]
    [InlineData("it plays")]
    [InlineData("it has no video")]
    [InlineData("its video is a cover image")]
    [InlineData("it has ended and has no video")]
    public async Task AStepThatCannotBeTaken_IsAnInvalidOperation_AndChangesNothing(string because)
    {
        await using var rig = because switch
        {
            "nothing is loaded" => new Rig(MediaShape.AudioAndVideo, sources: 1),
            "it is unloaded" => await Rig.LoadedAsync(),
            "it plays" => await Rig.PlayingAsync(),
            "it has no video" => await Rig.PausedAsync(MediaShape.AudioOnly),
            "it has ended and has no video" => await Rig.EndedAsync(MediaShape.AudioOnly),
            _ => await Rig.PausedAsync(MediaShape.AudioAndVideo with { Picture = true }),
        };
        if (because == "it is unloaded")
            await rig.Controller.UnloadAsync().WaitAsync(Bound);
        var state = rig.Controller.State;
        var calls = rig.Log.Calls.Length;

        foreach (var direction in Enum.GetValues<StepDirection>())
        {
            var step = await rig.Controller.StepAsync(direction).WaitAsync(Bound);
            Assert.Equal(ErrorCategory.InvalidOperation, step.Error?.Category);
        }

        Assert.Equal(state, rig.Controller.State);
        Assert.Equal(calls, rig.Log.Calls.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStepOfASourceThatCannotSeek_FailsAsTheSources_BeforeAnythingIsStopped(bool ended)
    {
        await using var rig = ended ? await Rig.EndedAsync(canSeek: false) : await Rig.PausedAsync(canSeek: false);
        var state = rig.Controller.State;
        var calls = rig.Log.Calls.Length;

        foreach (var direction in Enum.GetValues<StepDirection>())
            Assert.Equal(ErrorCategory.Source, (await rig.Controller.StepAsync(direction).WaitAsync(Bound)).Error?.Category);

        Assert.Equal(state, rig.Controller.State);
        Assert.Equal(calls, rig.Log.Calls.Length);
        if (!ended)
            Assert.True((await rig.Controller.PlayAsync().WaitAsync(Bound)).IsSuccess);
    }

    [Fact]
    public async Task AStepWithNoFrameThatWay_HasNoFrame_AndMovesNothing()
    {
        await using var rig = await Rig.PausedAsync();
        var position = rig.Controller.Position;
        var step = rig.Controller.StepAsync(StepDirection.Backward);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.None);

        Assert.Equal(NoFrame, (await step.WaitAsync(Bound)).Value);
        Assert.Equal(position, rig.Controller.Position);
        Assert.Equal(PlaybackState.Paused, rig.Controller.State);
    }

    [Fact]
    public async Task AForwardStepFromEnded_HasNoFrame_AndThePlayerStaysAtItsEnd()
    {
        await using var rig = await Rig.EndedAsync();
        var calls = rig.Log.Calls.Length;

        Assert.Equal(NoFrame, (await rig.Controller.StepAsync(StepDirection.Forward).WaitAsync(Bound)).Value);

        Assert.Equal(PlaybackState.Ended, rig.Controller.State);
        Assert.Equal(calls, rig.Log.Calls.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABackwardStepFromEnded_LeavesThePlayerPaused_AlsoWhenThereIsNoEarlierFrame(bool found)
    {
        await using var rig = await Rig.EndedAsync();
        rig.Media.ShownAt = At3;
        var step = rig.Controller.StepAsync(StepDirection.Backward);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(found ? StillFrameLanding.Shown(At2) : StillFrameLanding.None);

        var landing = await step.WaitAsync(Bound);
        Assert.Equal(found ? FrameLandingOutcome.Shown : FrameLandingOutcome.NoFrame, landing.Value.Outcome);
        Assert.Equal(PlaybackState.Paused, rig.Controller.State);
        Assert.Contains(rig.Log.Calls, c => c.Contains("still Before 3 from", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ABackwardStepFromEnded_CountsFromTheLastFrameShown_AndLeavingEndedStartsNoRun()
    {
        // The sound went on to 8 s, long after the last frame.
        await using var rig = await Rig.EndedAsync(playFor: TimeSpan.FromSeconds(8));
        rig.Media.ShownAt = At3;
        Assert.True(rig.Controller.Position > At6, rig.Controller.Position.ToString());
        var runs = rig.Media.Runs;
        var calls = rig.Log.Calls.Length;

        var step = rig.Controller.StepAsync(StepDirection.Backward);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At2));
        await step.WaitAsync(Bound);

        Assert.Equal(runs + 1, rig.Media.Runs); // the step's own
        var seek = Assert.Single(rig.Log.Calls[calls..], c => c.StartsWith("Seek(", StringComparison.Ordinal));
        Assert.Equal("Seek(3)", seek); // one tick below 3 s, as the log rounds it
        Assert.Contains(rig.Log.Calls, c => c.Contains("still Before 3 from", StringComparison.Ordinal));
        Assert.Equal(At2, rig.Controller.Position);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStepBeforeTheLastFrameHasLanded_IsBusy_AndTheFrameStillComes(bool behindASeek)
    {
        await using var rig = await Rig.PausedAsync();
        var first = behindASeek ? rig.Controller.SeekToFrameAsync(At3) : rig.Controller.StepAsync(StepDirection.Forward);
        var answer = await rig.Media.StillFrameAsked().WaitAsync(Bound);

        var second = await rig.Controller.StepAsync(StepDirection.Forward).WaitAsync(Bound);
        Assert.Equal(new FrameLanding(FrameLandingOutcome.Busy, TimeSpan.Zero, TimelineId.None), second.Value);
        Assert.False(first.IsCompleted);
        answer(StillFrameLanding.Shown(At3));

        AssertShown(await first.WaitAsync(Bound), At3, rig.Media.RunTimelines[^1]);
    }

    [Theory]
    [InlineData("a play")]
    [InlineData("a seek")]
    [InlineData("a skip")]
    [InlineData("a skip that ends the queue")]
    [InlineData("an unload")]
    [InlineData("a dispose")]
    public async Task ANewerCommand_SupersedesAStepWhoseFrameHasNotLanded(string newer)
    {
        await using var rig = await Rig.PausedAsync(sources: newer == "a skip" ? 2 : 1);
        var step = rig.Controller.StepAsync(StepDirection.Forward);
        await rig.Media.StillFrameAsked().WaitAsync(Bound);

        switch (newer)
        {
            case "a play":
                Assert.True((await rig.Controller.PlayAsync().WaitAsync(Bound)).IsSuccess);
                break;
            case "a seek":
                Assert.True((await rig.Controller.SeekAsync(At6).WaitAsync(Bound)).IsSuccess);
                break;
            case "an unload":
                Assert.True((await rig.Controller.UnloadAsync().WaitAsync(Bound)).IsSuccess);
                break;
            case "a dispose":
                await rig.DisposeAsync();
                break;
            default:
                rig.Coordinator.RequestSkip();
                break;
        }

        AssertSuperseded(await step.WaitAsync(Bound));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACommandThatFindsAStepStillSeeking_CancelsIt_SoItAsksForNoFrame(bool disposes)
    {
        await using var rig = await Rig.PausedAsync();
        rig.Media.HoldSeeks();
        var seeking = rig.Next(SubstrateSession.Step.SeekingDemux);
        var step = rig.Controller.StepAsync(StepDirection.Forward);
        await seeking.WaitAsync(Bound);

        if (disposes)
        {
            var disposing = rig.Controller.DisposeAsync().AsTask();
            rig.Media.ReleaseSeek();
            AssertSuperseded(await step.WaitAsync(Bound));
            await disposing.WaitAsync(Bound);
            return;
        }

        var newer = rig.Controller.SeekToFrameAsync(At6);
        await rig.Controller.SetRepeatModeAsync(RepeatMode.One).WaitAsync(Bound); // behind it in the queue
        rig.Media.ReleaseSeek();
        AssertSuperseded(await step.WaitAsync(Bound));

        // The first frame asked for is the seek's.
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At6));
        AssertShown(await newer.WaitAsync(Bound), At6, rig.Media.RunTimelines[^1]);
        Assert.Single(rig.Log.Of("RequestStillFrame("));
    }

    [Fact]
    public async Task AStepWhoseSourceFailsToSeek_FailsItsCall_AndThePlayer_AsASeekDoes()
    {
        await using var rig = await Rig.PausedAsync();
        var failed = rig.WhenState(PlaybackState.Error);
        var fault = new IOException("The source is gone.");
        rig.Media.FailSeek = fault;

        var step = await rig.Controller.StepAsync(StepDirection.Backward).WaitAsync(Bound);

        Assert.Same(fault, step.Error?.Inner);
        await failed.WaitAsync(Bound);
    }

    [Fact]
    public async Task AStepWhoseFrameTheSinkThrowsOn_FailsAsTheSinks_AndThePlayerStaysPaused()
    {
        await using var rig = await Rig.PausedAsync();
        var step = rig.Controller.StepAsync(StepDirection.Forward);
        var thrown = new InvalidOperationException("The device is gone.");
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(
            StillFrameLanding.Failed(new SinkFailedException("The video sink threw on the frame.", thrown))
        );

        var error = (await step.WaitAsync(Bound)).Error;
        Assert.Equal(ErrorCategory.Sink, error?.Category);
        Assert.Same(thrown, error?.Inner);
        Assert.Equal(PlaybackState.Paused, rig.Controller.State);
    }

    [Fact]
    public async Task ATokenCancelledOnceAStepHasStarted_CancelsTheTask_AndTheStepGoesOn()
    {
        await using var rig = await Rig.PausedAsync();
        using var cancel = new CancellationTokenSource();
        var step = rig.Controller.StepAsync(StepDirection.Forward, cancel.Token);
        var answer = await rig.Media.StillFrameAsked().WaitAsync(Bound);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => step.WaitAsync(Bound));
        Assert.True(step.IsCanceled);

        // Its frame has not landed, so the next step finds it still on its way.
        Assert.Equal(FrameLandingOutcome.Busy, (await rig.Controller.StepAsync(StepDirection.Forward).WaitAsync(Bound)).Value.Outcome);
        answer(StillFrameLanding.Shown(At2));
        var next = rig.Controller.StepAsync(StepDirection.Forward);
        (await rig.Media.StillFrameAsked(2).WaitAsync(Bound))(StillFrameLanding.Shown(At3));

        AssertShown(await next.WaitAsync(Bound), At3, rig.Media.RunTimelines[^1]);
        Assert.Contains("RequestStillFrame(2, after 2)", rig.Log.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APlayAfterAStep_StartsTheSoundAtItsFrame_AndGoesOnOverItsRunWhenThereIsNone(bool audio)
    {
        await using var rig = await Rig.PausedAsync(audio ? MediaShape.AudioAndVideo : MediaShape.VideoOnly);
        var step = rig.Controller.StepAsync(StepDirection.Forward);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At3));
        await step.WaitAsync(Bound);
        var seeks = rig.Log.Of("Seek(").Length;

        Assert.True((await rig.Controller.PlayAsync().WaitAsync(Bound)).IsSuccess);

        Assert.Equal(audio ? ["Seek(3)"] : [], rig.Log.Of("Seek(")[seeks..]);
        Assert.Equal(audio ? 0 : 1, rig.Log.Count("PlayStillRun"));
        Assert.Equal(At3, rig.Controller.Position);
    }

    private static void AssertShown(Result<FrameLanding> landing, TimeSpan time, TimelineId timeline) =>
        Assert.Equal(new FrameLanding(FrameLandingOutcome.Shown, time, timeline), landing.Value);

    private static void AssertSuperseded(Result<FrameLanding> landing) =>
        Assert.Equal(new FrameLanding(FrameLandingOutcome.Superseded, TimeSpan.Zero, TimelineId.None), landing.Value);

    /// <summary>
    /// The real controller, playlist session and item runtimes. Each item has media of its own, and all
    /// share the audio sink and the log. <see cref="Media"/> is the first item's.
    /// </summary>
    private sealed class Rig : IAsyncDisposable, IPlaybackSessionFactory, IPlaylistItemRuntimeFactory
    {
        private readonly MediaShape _shape;
        private readonly Lock _gate = new();
        private readonly List<FakeItemMedia> _media = [];
        private readonly List<(SubstrateSession.Step Step, TaskCompletionSource Taken)> _awaitedSteps = [];

        private readonly bool _canSeek;

        public Rig(MediaShape shape, int sources, bool canSeek = true)
        {
            _shape = shape;
            _canSeek = canSeek;
            Audio = new RecordingAudioSink(Log);
            Coordinator = new PlaylistCoordinator(Enumerable.Range(0, sources).Select(_ => new FakeSource()), RepeatMode.Off);
            Controller = new PlaybackControllerCore(
                NullLogger<PlaybackControllerCore>.Instance,
                this,
                new PlaybackClock(Time),
                timeProvider: Time
            );
        }

        public FakeTimeProvider Time { get; } = new();

        public PlaybackControllerCore Controller { get; }

        public PlaylistCoordinator Coordinator { get; }

        public PlaylistSession Session { get; private set; } = null!;

        public RigLog Log { get; } = new();

        public RecordingAudioSink Audio { get; }

        public FakeItemMedia Media
        {
            get
            {
                lock (_gate)
                    return _media[0];
            }
        }

        public static async Task<Rig> LoadedAsync(MediaShape? shape = null, int sources = 1, bool canSeek = true)
        {
            var rig = new Rig(shape ?? MediaShape.AudioAndVideo, sources, canSeek);
            var source = rig.Coordinator.Snapshot().Playlist[0].Source;
            Assert.True((await rig.Controller.LoadAsync(source).WaitAsync(Bound)).IsSuccess);
            return rig;
        }

        public static async Task<Rig> PlayingAsync(MediaShape? shape = null, int sources = 1, bool canSeek = true)
        {
            var rig = await LoadedAsync(shape, sources, canSeek);
            Assert.True((await rig.Controller.PlayAsync().WaitAsync(Bound)).IsSuccess);
            return rig;
        }

        public static async Task<Rig> PausedAsync(MediaShape? shape = null, int sources = 1, bool canSeek = true)
        {
            var rig = await PlayingAsync(shape, sources, canSeek);
            Assert.True((await rig.Controller.PauseAsync().WaitAsync(Bound)).IsSuccess);
            return rig;
        }

        /// <summary>One whose only item has played to its end, <paramref name="playFor"/> after its start.</summary>
        public static async Task<Rig> EndedAsync(MediaShape? shape = null, bool canSeek = true, TimeSpan playFor = default)
        {
            var rig = await PlayingAsync(shape, canSeek: canSeek);
            rig.Time.Advance(playFor);
            var ended = rig.WhenState(PlaybackState.Ended);
            foreach (var work in new[] { ItemWork.Pump, ItemWork.Graph })
                (await rig.Media.Started(work).WaitAsync(Bound)).Complete();
            await ended.WaitAsync(Bound);
            return rig;
        }

        /// <summary>Completes the next time an item runtime takes <paramref name="step"/>.</summary>
        public Task Next(SubstrateSession.Step step)
        {
            var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
                _awaitedSteps.Add((step, taken));
            return taken.Task;
        }

        /// <summary>Completes when the player next enters <paramref name="state"/>.</summary>
        public Task WhenState(PlaybackState state)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Controller.PlaybackStateChanged.Subscribe(change =>
            {
                if (change.Current == state)
                    entered.TrySetResult();
            });
            return entered.Task;
        }

        public IPlaybackSession CreateSession(IPlaybackClock clock, SessionCallbacks callbacks) =>
            Session = new PlaylistSession(Coordinator, clock, callbacks, this);

        public IPlaylistItemRuntime CreatePreparedItem(IPlaybackClock clock, SessionCallbacks callbacks) =>
            throw new NotSupportedException("Nothing here is prepared ahead.");

        public IPlaylistItemRuntime CreateItem(IPlaybackClock clock, SessionCallbacks callbacks)
        {
            var media = new FakeItemMedia(_shape, Log) { CanSeek = _canSeek };
            lock (_gate)
                _media.Add(media);
            return new SubstrateSession(
                videoSink: null,
                audioSink: _shape.Audio ? Audio : null,
                clock,
                callbacks,
                HardwareDecodeMode.Disabled
            )
            {
                MediaOpener = new FakeMediaOpener(media, Log),
                OnStep = OnStep,
            };
        }

        private void OnStep(SubstrateSession.Step step)
        {
            TaskCompletionSource[] taken;
            lock (_gate)
            {
                taken = [.. _awaitedSteps.Where(a => a.Step == step).Select(a => a.Taken)];
                _awaitedSteps.RemoveAll(a => a.Step == step);
            }
            foreach (var t in taken)
                t.TrySetResult();
        }

        public async ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                foreach (var media in _media)
                    media.ReleaseAll();
            }
            await Controller.DisposeAsync().AsTask().WaitAsync(Bound);
            Coordinator.Dispose();
        }

        private sealed record FakeSource : IMediaSource
        {
            public string DisplayName => "fake";
            public Uri? Uri => null;
            public string? FilePath => null;
            public bool IsSeekable => true;
        }
    }
}

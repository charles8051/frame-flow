// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Playback.Core;
using Step = FrameFlow.Playback.SubstrateSession.Step;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// A paused seek and a step on the rig: what the session does with the core's still run. The core's own rules
/// are in <c>ItemRuntimeProtocolTests</c>. Here is that each reaches the media, with the token of
/// its own that a walk back needs and the timeline its frame carries, and that the answers come back.
/// </summary>
public sealed class SubstrateSessionStillTests
{
    private static readonly TimeSpan Bound = ItemRuntimeRig.Bound;
    private static readonly TimeSpan At3 = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan At6 = TimeSpan.FromSeconds(6);

    // A warm-up of an item that has played does nothing, and is stepped behind all that was queued before it.
    private static Task SteppedSoFarAsync(ItemRuntimeRig rig) => rig.Session.WarmUpAsync().AsTask().WaitAsync(Bound);

    [Fact]
    public async Task APausedSeek_LandsOnItsFrame_WithTheClockOnTheTargetAndTheAudioSilent()
    {
        await using var rig = await PausedAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        var answer = await rig.Media.StillFrameAsked().WaitAsync(Bound);
        Assert.Empty(rig.Landings); // the seek does not wait for the frame

        var shown = StillFrameLanding.Shown(At3 - TimeSpan.FromMilliseconds(30));
        answer(shown);

        Assert.Equal((shown, rig.Media.RunTimelines[^1]), await rig.Landed().WaitAsync(Bound));
        Assert.True(rig.Clock.IsPaused);
        Assert.Equal(At3, rig.Clock.Position);
        Assert.Contains("BeginRun(Rebuild, floor 3, end none, hold False, still from the target or before)", rig.Log.Calls);
        Assert.Equal("SetGates(Still)", rig.Log.Of("SetGates(")[^1]);
        Assert.Equal("Audio.Pause", rig.Log.Of("Audio.")[^1]);
        Assert.Equal(0, rig.Log.Count("Audio.Resume"));
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task AWalkThatBeganTooLate_SeeksFurtherBack_AndTheFirstWalksAnswerChangesNothing()
    {
        await using var rig = await PausedAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        var first = await rig.Media.StillFrameAsked().WaitAsync(Bound);

        rig.Media.StillRuns[0].OnNothing(StillFrameOutcome.BeganTooLate, false);
        var second = await rig.Media.StillFrameAsked(2).WaitAsync(Bound);

        // Queued in this order, so the first has been stepped by the time the second lands.
        first(StillFrameLanding.None);
        second(StillFrameLanding.Shown(At3));

        var (landing, timeline) = await rig.Landed().WaitAsync(Bound);
        Assert.Equal(StillFrameLanding.Shown(At3), landing);
        Assert.Equal(rig.Media.RunTimelines[^1], timeline);
        Assert.Single(rig.Landings);
        Assert.Equal(["Seek(3)", "Seek(2)"], rig.Log.Of("Seek("));
        Assert.Equal(At3, rig.Clock.Position);
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task ASeekDuringAWalkBack_CutsTheWalksSeekShort_WaitsForIt_AndIsNotRefused()
    {
        await using var rig = await PausedAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        await rig.Media.StillFrameAsked().WaitAsync(Bound);
        rig.Media.HoldSeeks();
        var seeking = rig.Next(Step.SeekingDemux);
        rig.Media.StillRuns[0].OnNothing(StillFrameOutcome.BeganTooLate, false);
        await seeking.WaitAsync(Bound);

        var seek = rig.Session.SeekAsync(At6).AsTask();
        Assert.Equal(StillFrameLanding.Superseded, (await rig.Landed().WaitAsync(Bound)).Landing);
        Assert.False(seek.IsCompleted); // the demuxer's seek is held
        rig.Media.ReleaseSeek();
        await seek.WaitAsync(Bound);

        (await rig.Media.StillFrameAsked(2).WaitAsync(Bound))(StillFrameLanding.Shown(At6));
        Assert.Equal(StillFrameLanding.Shown(At6), (await rig.Landed(2).WaitAsync(Bound)).Landing);
        Assert.Equal(["Seek(3)", "Seek(2)", "Seek(6)"], rig.Log.Of("Seek("));
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task ADisposeDuringAWalkBack_WaitsForItsSeek_AndAnswersTheRequest()
    {
        await using var rig = await PausedAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        await rig.Media.StillFrameAsked().WaitAsync(Bound);
        rig.Media.HoldSeeks();
        var seeking = rig.Next(Step.SeekingDemux);
        rig.Media.StillRuns[0].OnNothing(StillFrameOutcome.BeganTooLate, false);
        await seeking.WaitAsync(Bound);

        var dispose = rig.Session.DisposeAsync().AsTask();
        Assert.Equal(StillFrameLanding.Superseded, (await rig.Landed().WaitAsync(Bound)).Landing);
        Assert.Equal(0, rig.Log.Count("Free("));
        rig.Media.ReleaseSeek();
        await dispose.WaitAsync(Bound);

        Assert.Single(rig.Landings);
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task AudioThatBlocksTheFrame_IsReleased_AndThatOfTheRunBeforeIsNot()
    {
        await using var rig = await PausedAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        await rig.Media.StillFrameAsked().WaitAsync(Bound);
        rig.Media.StillRuns[0].OnNothing(StillFrameOutcome.BeganTooLate, false);
        var answer = await rig.Media.StillFrameAsked(2).WaitAsync(Bound);

        // Queued ahead of the landing, so it has been stepped once that is out.
        rig.Media.BlockOnTheAudio(rig.Media.Runs - 1);
        answer(StillFrameLanding.Shown(At3));
        await rig.Landed().WaitAsync(Bound);
        Assert.Equal(0, rig.Log.Count("SetGates(StillWithoutAudio)"));

        await rig.Session.SeekAsync(At6).AsTask().WaitAsync(Bound);
        answer = await rig.Media.StillFrameAsked(3).WaitAsync(Bound);
        rig.Media.BlockOnTheAudio(rig.Media.Runs);
        answer(StillFrameLanding.Shown(At6));
        await rig.Landed(2).WaitAsync(Bound);

        Assert.Equal("SetGates(StillWithoutAudio)", rig.Log.Of("SetGates(")[^1]);
        Assert.Equal(0, rig.Log.Count("Audio.Resume"));
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task APlayAfterAPausedSeek_GoesOnOverTheStillRun_OnItsTimeline()
    {
        await using var rig = await PausedAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At3));
        var (_, timeline) = await rig.Landed().WaitAsync(Bound);
        var before = rig.Log.Calls.Length;

        await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);

        Assert.True(rig.Clock.IsRunning);
        Assert.Equal(
            ["SetGates(Closed)", "PlayStillRun", "Audio.Resume", "SetGates(Open)"],
            rig.Log.Calls.Skip(before)
        );
        Assert.Equal(2, rig.Media.Runs);
        Assert.Equal(timeline, rig.Media.RunTimelines[^1]);
        await SteppedSoFarAsync(rig);
        Assert.Empty(rig.EndsOfStream);
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task AFirstPlayAfterAPausedSeek_GoesOnOverTheStillRun_WithTheClocksOnTheTarget()
    {
        await using var rig = await ItemRuntimeRig.Create().OpenAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At3));
        var (_, timeline) = await rig.Landed().WaitAsync(Bound);
        var before = rig.Log.Calls.Length;

        await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);

        Assert.True(rig.Clock.IsRunning);
        Assert.True(rig.Clock.Position >= At3);
        Assert.Equal(
            ["SetGates(Closed)", "PlayStillRun", "Audio.Activate", "SetGates(Open)"],
            rig.Log.Calls.Skip(before)
        );
        Assert.Equal(1, rig.Media.Runs);
        Assert.Equal(timeline, rig.Media.RunTimelines[^1]);
        await SteppedSoFarAsync(rig);
        Assert.Empty(rig.EndsOfStream);
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task APlayBeforeThePausedSeeksFrameHasLanded_StopsTheStillRun_AndPlaysFromTheTarget()
    {
        await using var rig = await PausedAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        await rig.Media.StillFrameAsked().WaitAsync(Bound);

        await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);

        Assert.Equal(StillFrameLanding.Superseded, (await rig.Landed().WaitAsync(Bound)).Landing);
        Assert.True(rig.Clock.IsRunning);
        Assert.Equal("BeginRun(Rebuild, floor 3, end none, hold False)", rig.Log.Of("BeginRun(")[^1]);
        Assert.Equal("SetGates(Open)", rig.Log.Of("SetGates(")[^1]);
        Assert.Equal("Audio.Resume", rig.Log.Of("Audio.")[^1]);
        await SteppedSoFarAsync(rig);
        Assert.Empty(rig.EndsOfStream);
        Assert.Empty(rig.Log.Violations);
    }

    // ── A pause before the first frame ──────────────────────────────────────

    [Fact]
    public async Task APauseBeforeTheFirstFrame_WhereTheAudioMastersTheClock_ShowsTheFrameAtThePosition_WhichStays()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        await using var rig = await ItemRuntimeRig
            .Create(MediaShape.AudioAndVideo with { AudioMasters = true }, clockTime: time)
            .PlayingAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        rig.Media.HasShownFrame = false;

        // The audio plays over a gap in the video, and on while its sink pauses.
        time.Advance(TimeSpan.FromSeconds(2));
        rig.Audio.WhilePausing = () => time.Advance(TimeSpan.FromSeconds(1));
        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);

        Assert.Equal(At6, rig.Clock.Position);
        Assert.True(rig.Clock.IsPaused);
        Assert.Equal(
            "BeginRun(Rebuild, floor 6, end none, hold False, still from the target or before)",
            rig.Log.Of("BeginRun(")[^1]
        );

        // The play goes on over the still run: no sound is played again.
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At3));
        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound); // steps the landing, and changes nothing
        var runs = rig.Media.Runs;
        await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(runs, rig.Media.Runs);
        Assert.Equal(1, rig.Log.Count("PlayStillRun"));
        Assert.Equal(At6, rig.Clock.Position);
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task APauseBeforeTheFirstFrame_WhereTheWallclockMasters_ShowsTheRunsFirstFrame()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        await using var rig = await ItemRuntimeRig.Create(clockTime: time).PlayingAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        rig.Media.HasShownFrame = false;

        time.Advance(TimeSpan.FromMilliseconds(80));
        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);

        Assert.Equal(At3, rig.Clock.Position);
        Assert.Equal(
            "BeginRun(Rebuild, floor 3, end none, hold False, still from the target or before)",
            rig.Log.Of("BeginRun(")[^1]
        );
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task APausesFrameThatCannotBeReached_IsARecoverableError_AndThePauseSucceeds()
    {
        await using var rig = await ItemRuntimeRig.Create().PlayingAsync();
        rig.Media.HasShownFrame = false;
        var failure = new InvalidOperationException("The graph cannot be built.");
        rig.Media.FailBeginRun = failure;

        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);

        Assert.Same(failure, Assert.Single(rig.RecoverableErrors).Inner);
        Assert.Empty(rig.WorkerFaults);
        Assert.True(rig.Clock.IsPaused);
        Assert.Equal("SetGates(Closed)", rig.Log.Of("SetGates(")[^1]);

        await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
        Assert.True(rig.Clock.IsRunning);
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task APausedSeekOverAnAttachedPicture_StartsNoRun()
    {
        await using var rig = await PausedAsync(MediaShape.AudioAndVideo with { Picture = true });
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);

        Assert.Equal(StillFrameLanding.None, (await rig.Landed().WaitAsync(Bound)).Landing);
        Assert.Equal(1, rig.Media.Runs);
        Assert.Equal("SetGates(Closed)", rig.Log.Of("SetGates(")[^1]);
    }

    // ── A caller that waits for the frame ───────────────────────────────────

    [Fact]
    public async Task ASeekThatPlaysOn_AnswersItsCaller_WithTheRunsFirstFrameAndTimeline()
    {
        await using var rig = await ItemRuntimeRig.Create().PlayingAsync();
        await rig.Session.SeekToFrameAsync(At3, request: 7, default).AsTask().WaitAsync(Bound);
        var answer = await rig.Media.FirstFrameAsked().WaitAsync(Bound);
        Assert.Empty(rig.Landings); // the seek does not wait for the frame
        Assert.True(rig.Clock.IsRunning);

        // Before the gates open, so no frame can be shown ahead of the request for it.
        var calls = rig.Log.Calls.ToList();
        Assert.True(calls.LastIndexOf("RequestFirstFrame") < calls.LastIndexOf("SetGates(Open)"));
        Assert.True(calls.LastIndexOf("RequestFirstFrame") > calls.FindLastIndex(c => c.StartsWith("BeginRun(", StringComparison.Ordinal)));

        answer(StillFrameLanding.Shown(At3));

        Assert.Equal((StillFrameLanding.Shown(At3), rig.Media.RunTimelines[^1]), await rig.Landed().WaitAsync(Bound));
        Assert.Equal([7L], rig.LandedRequests);
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task AnOrdinarySeekThatPlaysOn_AsksForNothing()
    {
        await using var rig = await ItemRuntimeRig.Create().PlayingAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        await rig.Session.SeekToFrameAsync(At6, request: 1, default).AsTask().WaitAsync(Bound);

        Assert.Equal(1, rig.Log.Count("RequestFirstFrame")); // the second seek's
        Assert.Empty(rig.Landings);
    }

    [Fact]
    public async Task APausedSeek_AnswersTheCallerThatWaits_AndTellsAnOrdinaryOneApart()
    {
        await using var rig = await PausedAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At3));
        await rig.Landed().WaitAsync(Bound);
        await rig.Session.SeekToFrameAsync(At6, request: 7, default).AsTask().WaitAsync(Bound);
        (await rig.Media.StillFrameAsked(2).WaitAsync(Bound))(StillFrameLanding.Shown(At6));
        await rig.Landed(2).WaitAsync(Bound);

        Assert.Equal([null, 7L], rig.LandedRequests);
        Assert.Equal(0, rig.Log.Count("RequestFirstFrame"));
    }

    [Fact]
    public async Task APauseBeforeTheFirstFrame_AnswersTheSeekWithItsStillFrame()
    {
        await using var rig = await ItemRuntimeRig.Create().PlayingAsync();
        await rig.Session.SeekToFrameAsync(At3, request: 7, default).AsTask().WaitAsync(Bound);
        var ofTheRun = await rig.Media.FirstFrameAsked().WaitAsync(Bound);
        rig.Media.HasShownFrame = false;

        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);
        var ofTheStill = await rig.Media.StillFrameAsked().WaitAsync(Bound);
        Assert.Empty(rig.Landings);
        Assert.Equal(1, rig.Log.Count("RetireStillFrame"));

        // Queued in this order: an answer the pacer had on its way changes nothing.
        ofTheRun(StillFrameLanding.None);
        ofTheStill(StillFrameLanding.Shown(At3));

        Assert.Equal((StillFrameLanding.Shown(At3), rig.Media.RunTimelines[^1]), await rig.Landed().WaitAsync(Bound));
        Assert.Equal([7L], rig.LandedRequests);
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task ASeekTheRuntimeNeverTakes_IsAnswered()
    {
        var rig = await ItemRuntimeRig.Create().PlayingAsync();
        await using (rig)
        {
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => rig.Session.SeekToFrameAsync(At3, request: 1, cancelled.Token).AsTask().WaitAsync(Bound)
            );
        }
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => rig.Session.SeekToFrameAsync(At3, request: 2, default).AsTask().WaitAsync(Bound)
        );

        Assert.Equal([1L, 2L], rig.LandedRequests);
        Assert.All(rig.Landings, l => Assert.Equal(StillFrameLanding.Superseded, l.Landing));
    }

    [Fact]
    public async Task AStep_CountsFromTheLastFrameItsRunShowed_AndTakesTheClockToItsOwn()
    {
        // The graph is inside the sink with a frame while the step stops the run. That frame is on screen
        // by the time the run has ended, and it is the one the step counts from.
        await using var rig = ItemRuntimeRig.Create();
        rig.Media.IgnoresCancellation = ItemWork.Graph;
        await rig.PlayingAsync();
        rig.Media.IgnoresCancellation = ItemWork.None;
        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);
        var clock = rig.Clock.Position;
        var held = rig.Media.HeldThroughCancellation();
        var step = rig.Session.StepAsync(StepDirection.Backward, request: 7, default).AsTask();
        await held.WaitAsync(Bound);
        rig.Media.ShownAt = At3;
        rig.Media.Latest(ItemWork.Graph).Release();
        await step.WaitAsync(Bound);

        var answer = await rig.Media.StillFrameAsked().WaitAsync(Bound);
        Assert.Equal(clock, rig.Clock.Position); // not before the frame lands
        var shown = StillFrameLanding.Shown(At3 - TimeSpan.FromMilliseconds(40));
        answer(shown);

        Assert.Equal((shown, rig.Media.RunTimelines[^1]), await rig.Landed().WaitAsync(Bound));
        Assert.Equal([7L], rig.LandedRequests);
        Assert.Equal(shown.Time, rig.Clock.Position);
        Assert.True(rig.Clock.IsPaused);
        Assert.Contains(rig.Log.Of("BeginRun("), run => run.Contains("still Before 3 from", StringComparison.Ordinal));
        Assert.Equal("SetGates(StillWithoutAudio)", rig.Log.Of("SetGates(")[^1]);
        Assert.Equal(0, rig.Log.Count("Audio.Resume"));
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task AStepToAKeptFrame_ReadsIt_WithoutASeek_AndTheDiagnosticsCountIt()
    {
        await using var rig = await PausedAsync();
        rig.Media.ShownAt = At6;
        rig.Media.KeptFrames = new[] { At3, At6 }.Aggregate(
            PausedFrameWindow.Empty.BeginWalk(fromSourceStart: false),
            static (w, t) => w.Offer(t, bytes: 10, limit: 1000).Next
        );
        var seeks = rig.Log.Count("Seek(");

        await rig.Session.StepAsync(StepDirection.Backward, request: 7, default).AsTask().WaitAsync(Bound);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At3));

        Assert.Equal((StillFrameLanding.Shown(At3), rig.Media.RunTimelines[^1]), await rig.Landed().WaitAsync(Bound));
        Assert.Equal(seeks, rig.Log.Count("Seek("));
        Assert.EndsWith(", kept 0)", rig.Log.Of("BeginRun(")[^1], StringComparison.Ordinal);
        Assert.Equal(At3, rig.Clock.Position);

        var cache = rig.Session.GetPipelineDiagnostics().PausedFrameCache;
        Assert.Equal((2, 20L, At6 - At3), (cache.Frames, cache.Bytes, cache.Covered));
        Assert.Equal((1L, 0L, 0L), (cache.Hits, cache.MissesInWindow, cache.MissesWithoutWindow));
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task ASeekThatWaits_ToAFrameKeptByTheOneBefore_ReadsIt_WithoutASeek_AndLeavesTheClockOnItsTarget()
    {
        await using var rig = await PausedAsync();
        await rig.Session.SeekToFrameAsync(At6, request: 7, default).AsTask().WaitAsync(Bound);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At6));
        await rig.Landed().WaitAsync(Bound);
        rig.Media.KeptFrames = new[] { At3, At6 }.Aggregate(
            PausedFrameWindow.Empty.BeginWalk(fromSourceStart: false),
            static (w, t) => w.Offer(t, bytes: 10, limit: 1000).Next
        );
        var seeks = rig.Log.Count("Seek(");
        var target = At3 + TimeSpan.FromMilliseconds(10);

        await rig.Session.SeekToFrameAsync(target, request: 8, default).AsTask().WaitAsync(Bound);
        (await rig.Media.StillFrameAsked(2).WaitAsync(Bound))(StillFrameLanding.Shown(At3));

        Assert.Equal((StillFrameLanding.Shown(At3), rig.Media.RunTimelines[^1]), await rig.Landed(2).WaitAsync(Bound));
        Assert.Equal([7L, 8L], rig.LandedRequests);
        Assert.Equal(seeks, rig.Log.Count("Seek("));
        Assert.EndsWith(", kept 0)", rig.Log.Of("BeginRun(")[^1], StringComparison.Ordinal);
        Assert.Equal(target, rig.Clock.Position);
        Assert.True(rig.Clock.IsPaused);
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task AForwardStepOverAStillRun_AsksThatRunForOneMore_OnItsTimeline()
    {
        await using var rig = await PausedAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(StillFrameLanding.Shown(At3));
        var (_, timeline) = await rig.Landed().WaitAsync(Bound);
        var seeks = rig.Log.Count("Seek(");
        var runs = rig.Media.Runs;

        await rig.Session.StepAsync(StepDirection.Forward, request: 7, default).AsTask().WaitAsync(Bound);
        (await rig.Media.StillFrameAsked(2).WaitAsync(Bound))(StillFrameLanding.Shown(At6));

        Assert.Equal((StillFrameLanding.Shown(At6), timeline), await rig.Landed(2).WaitAsync(Bound));
        Assert.Contains("RequestStillFrame(2, after 3)", rig.Log.Calls);
        Assert.Equal(At6, rig.Clock.Position);
        Assert.Equal((seeks, runs), (rig.Log.Count("Seek("), rig.Media.Runs));
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task AStepWhoseFrameTheSinkThrowsOn_FailsWithItsError_AndLeavesTheClock()
    {
        await using var rig = await PausedAsync();
        var clock = rig.Clock.Position;
        await rig.Session.StepAsync(StepDirection.Forward, request: 7, default).AsTask().WaitAsync(Bound);
        var thrown = StillFrameLanding.Failed(new InvalidOperationException("The sink failed."));
        (await rig.Media.StillFrameAsked().WaitAsync(Bound))(thrown);

        Assert.Equal(thrown, (await rig.Landed().WaitAsync(Bound)).Landing);
        Assert.Equal(clock, rig.Clock.Position);
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task AStepBeforeTheLastOneHasLanded_IsAnsweredAtOnce_AndSucceeds()
    {
        await using var rig = await PausedAsync();
        await rig.Session.StepAsync(StepDirection.Forward, request: 1, default).AsTask().WaitAsync(Bound);
        var answer = await rig.Media.StillFrameAsked().WaitAsync(Bound);

        await rig.Session.StepAsync(StepDirection.Forward, request: 2, default).AsTask().WaitAsync(Bound);
        Assert.Equal(StillFrameLanding.Busy, (await rig.Landed().WaitAsync(Bound)).Landing);
        answer(StillFrameLanding.Shown(At3));
        await rig.Landed(2).WaitAsync(Bound);

        Assert.Equal([2L, 1L], rig.LandedRequests);
        Assert.Empty(rig.Log.Violations);
    }

    [Fact]
    public async Task AStepThatCannotBeDone_IsAnsweredWithTheReason_AndIsNoFailure()
    {
        await using var rig = await ItemRuntimeRig.Create().PlayingAsync();
        Assert.Equal(ItemRefusal.None, rig.Session.StepRefusal); // what it holds can be stepped, once it is paused
        await rig.Session.StepAsync(StepDirection.Forward, request: 1, default).AsTask().WaitAsync(Bound);

        await using var unseekable = ItemRuntimeRig.Create();
        unseekable.Media.CanSeek = false;
        await unseekable.PlayingAsync();
        await unseekable.Session.PauseAsync().AsTask().WaitAsync(Bound);
        var calls = unseekable.Log.Calls.Length;
        Assert.Equal(ItemRefusal.CannotSeek, unseekable.Session.StepRefusal);
        await unseekable.Session.StepAsync(StepDirection.Backward, request: 2, default).AsTask().WaitAsync(Bound);

        Assert.Equal(StillFrameLanding.Refused(ItemRefusal.CannotStep), Assert.Single(rig.Landings).Landing);
        Assert.Equal(StillFrameLanding.Refused(ItemRefusal.CannotSeek), Assert.Single(unseekable.Landings).Landing);
        Assert.Equal(calls, unseekable.Log.Calls.Length); // nothing was stopped
    }

    private static async Task<ItemRuntimeRig> PausedAsync(MediaShape? shape = null)
    {
        var rig = await ItemRuntimeRig.Create(shape).PlayingAsync();
        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);
        return rig;
    }
}

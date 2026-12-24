// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// The pacer in a still run: it presents one frame for each request, with the request's answer, and
/// nothing unasked, whatever the clock says. <c>StillFrameDeliveryTests</c> covers what it decides;
/// here is that the delivery loop does it.
/// </summary>
public sealed partial class ClockSelectVideoSinkTests
{
    private static readonly TimeSpan At7 = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(40);

    [Fact]
    public async Task AStillRun_PresentsNothingUntilItIsAsked_AndThenOneFrame()
    {
        var clock = new FakeClock();
        clock.Advance(At7 + Frame * 2); // every frame below is due
        var sink = new RecordingSink();
        var pacer = new ClockSelectVideoSink(sink, clock, capacity: 4);
        pacer.BeginRun(still: true);

        foreach (var at in new[] { At7, At7 + Frame, At7 + Frame * 2 })
        {
            // Read before the frame, so the wait below is for the park that follows its arrival.
            var parked = await pacer.ParkedGenerationAsync();
            await pacer.PresentAsync(new CountedFrame(at), default);
            await pacer.WaitForParkAfterAsync(parked);
        }
        Assert.Empty(sink.PresentedPts);

        Assert.Equal(StillFrameLanding.Shown(At7), await Ask(pacer, 1));

        // The dispose waits for the loop, so whatever it was going to present it has.
        await pacer.DisposeAsync();
        Assert.Equal([At7], sink.PresentedPts);
        Assert.Null(pacer.PresentationLag);
    }

    [Fact]
    public async Task ARequestAheadOfItsFrame_IsAnsweredWhenTheFrameArrives()
    {
        var sink = new RecordingSink();
        await using var pacer = new ClockSelectVideoSink(sink, new FakeClock(), capacity: 4);
        pacer.BeginRun(still: true);

        var answer = Ask(pacer, 1);
        await pacer.PresentAsync(new CountedFrame(At7), default);

        Assert.Equal(StillFrameLanding.Shown(At7), await answer);
    }

    [Fact]
    public async Task ARequestWithNoFrameByTheEndOfTheInput_IsAnsweredWithNone()
    {
        await using var pacer = new ClockSelectVideoSink(new RecordingSink(), new FakeClock(), capacity: 4);
        pacer.BeginRun(still: true);

        var answer = Ask(pacer, 1);
        pacer.SignalInputComplete();

        Assert.Equal(StillFrameLanding.None, await answer);
    }

    [Fact]
    public async Task ARequestForAFrameAfterAnother_ReleasesThoseItPassesOver()
    {
        var sink = new RecordingSink();
        await using var pacer = new ClockSelectVideoSink(sink, new FakeClock(), capacity: 2);
        pacer.BeginRun(still: true);
        var passed = new[] { new CountedFrame(At7 - Frame), new CountedFrame(At7) };
        foreach (var frame in passed)
            await pacer.PresentAsync(frame, default);

        // The ring is full, so this frame is let in only by the room the others leave.
        var answer = Ask(pacer, 1, after: At7);
        await pacer.PresentAsync(new CountedFrame(At7 + Frame), default).AsTask().WaitAsync(ItemRuntimeRig.Bound);

        Assert.Equal(StillFrameLanding.Shown(At7 + Frame), await answer);
        Assert.All(passed, f => Assert.Equal(0, f.References));
        Assert.Equal([At7 + Frame], sink.PresentedPts);
    }

    [Fact]
    public async Task ARetiredRequest_IsNotAnswered_AndTheFrameIsLeftForTheNext()
    {
        var sink = new RecordingSink();
        var pacer = new ClockSelectVideoSink(sink, new FakeClock(), capacity: 4);
        pacer.BeginRun(still: true);

        var retiredAnswers = 0;
        pacer.RequestStillFrame(new StillFrameRequest(1, After: null), _ => Interlocked.Increment(ref retiredAnswers));
        pacer.RetireStillFrame();
        var parked = await pacer.ParkedGenerationAsync();
        await pacer.PresentAsync(new CountedFrame(At7), default);
        await pacer.WaitForParkAfterAsync(parked);
        Assert.Empty(sink.PresentedPts);

        Assert.Equal(StillFrameLanding.Shown(At7), await Ask(pacer, 2));
        await pacer.DisposeAsync();
        Assert.Equal(0, retiredAnswers);
        Assert.Single(sink.PresentedPts);
    }

    [Fact]
    public async Task ARequestWhileTheSinkStillHasAFrameOfTheRunBefore_WaitsForThatCall()
    {
        var sink = new ScriptedSink { HoldPresent = 1 };
        await using var pacer = NewPacer(sink, new SinkFailureRecorder());
        pacer.BeginRun();
        await pacer.PresentAsync(new CountedFrame(TimeSpan.Zero), default);
        await sink.Held;

        pacer.Flush();
        pacer.BeginRun(still: true);
        await pacer.PresentAsync(new CountedFrame(At7), default);
        var answer = Ask(pacer, 1);

        // The delivery loop is inside the held call.
        Assert.False(answer.IsCompleted);
        Assert.Equal(1, sink.Calls);

        sink.ReleaseHeld();
        Assert.Equal(StillFrameLanding.Shown(At7), await answer);
        Assert.Equal(2, sink.Calls);
    }

    [Fact]
    public async Task ASinkThatThrowsOnTheFrame_FailsTheRequest_AndTheNextOnePresentsTheNextFrame()
    {
        var sink = new ScriptedSink { FailPresent = call => call == 1 };
        var failures = new SinkFailureRecorder();
        await using var pacer = NewPacer(sink, failures);
        pacer.BeginRun(still: true);
        var frame = new CountedFrame(At7);
        await pacer.PresentAsync(frame, default);
        await pacer.PresentAsync(new CountedFrame(At7 + Frame), default);

        AssertTheSinksFailure(sink, await Ask(pacer, 1));
        Assert.Equal(0, frame.References);
        Assert.Same(sink.Thrown[0], (await failures.WaitForReportAsync(1)).Inner);

        Assert.Equal(StillFrameLanding.Shown(At7 + Frame), await Ask(pacer, 2));
    }

    [Fact]
    public async Task AStillRunThatBeginsWhileTheLoopWaitsForAFrame_PresentsNothingWhenTheClockReachesIt()
    {
        // The wait was set up for a run that plays, and the clock is then seated past its frame.
        var clock = new FakeClock();
        var sink = new RecordingSink();
        await using var pacer = new ClockSelectVideoSink(sink, clock, capacity: 4);
        pacer.BeginRun();
        var parked = await pacer.ParkedGenerationAsync();
        await pacer.PresentAsync(new CountedFrame(At7), default);
        await pacer.WaitForParkAfterAsync(parked);

        parked = await pacer.ParkedGenerationAsync();
        pacer.BeginRun(still: true);
        clock.Advance(At7);
        await pacer.WaitForParkAfterAsync(parked);
        Assert.Empty(sink.PresentedPts);

        Assert.Equal(StillFrameLanding.Shown(At7), await Ask(pacer, 1));
    }

    [Fact]
    public async Task ARunThatPlaysAfterAStillRun_IsPacedByTheClock()
    {
        var clock = new FakeClock();
        var sink = new RecordingSink();
        await using var pacer = new ClockSelectVideoSink(sink, clock, capacity: 4);
        pacer.BeginRun(still: true);
        await pacer.PresentAsync(new CountedFrame(At7), default);
        await Ask(pacer, 1);

        pacer.Flush();
        pacer.BeginRun();
        clock.Advance(At7);
        await pacer.PresentAsync(new CountedFrame(At7), default);
        await sink.WaitForCountAsync(2);
        Assert.Equal([At7, At7], sink.PresentedPts);
    }

    [Fact]
    public async Task AStillRunThatPlays_ShowsTheFramesAfterItsOwn_EachAtItsTime_AndNoneTwice()
    {
        // The clock stands on the target, inside the frame shown.
        var clock = new FakeClock();
        clock.Advance(At7 + TimeSpan.FromMilliseconds(10));
        var sink = new RecordingSink();
        await using var pacer = new ClockSelectVideoSink(sink, clock, capacity: 4);
        pacer.Pause();
        pacer.BeginRun(still: true);
        foreach (var at in new[] { At7, At7 + Frame, At7 + Frame * 2 })
            await pacer.PresentAsync(new CountedFrame(at), default);
        await Ask(pacer, 1);

        // Played while it is paused, it waits for the clock, whatever is in the ring.
        var parked = await pacer.ParkedGenerationAsync();
        pacer.PlayStillRun();
        await pacer.WaitForParkAfterAsync(parked);
        Assert.Equal([At7], sink.PresentedPts);
        Assert.Equal(TimeSpan.Zero, pacer.PresentationLag); // the frame shown is this run's latest

        parked = await pacer.ParkedGenerationAsync();
        pacer.Resume();
        await pacer.WaitForParkAfterAsync(parked);
        Assert.Equal([At7], sink.PresentedPts);

        clock.Advance(At7 + Frame);
        await sink.WaitForCountAsync(2);
        clock.Advance(At7 + Frame * 2);
        await sink.WaitForCountAsync(3);
        Assert.Equal([At7, At7 + Frame, At7 + Frame * 2], sink.PresentedPts);
    }

    [Fact]
    public async Task TheLastFrameOfAStillRun_HasItsTimeOnScreen_BeforeTheRunEnds()
    {
        var clock = new FakeClock();
        clock.Advance(At7);
        var sink = new RecordingSink();
        await using var pacer = new ClockSelectVideoSink(sink, clock, capacity: 4);
        pacer.Pause();
        pacer.BeginRun(still: true);
        var last = new CountedFrame(At7);
        await pacer.PresentAsync(last, default);
        await Ask(pacer, 1);

        var parked = await pacer.ParkedGenerationAsync();
        pacer.SignalInputComplete();
        var drain = pacer.WaitForDrainAsync(default);
        await pacer.WaitForParkAfterAsync(parked);
        Assert.False(drain.IsCompleted, "the player is paused on the frame");

        parked = await pacer.ParkedGenerationAsync();
        pacer.PlayStillRun();
        await pacer.WaitForParkAfterAsync(parked);
        pacer.Resume();
        Assert.False(drain.IsCompleted, "the frame has not had its time");

        clock.Advance(At7 + last.Duration);
        await drain.WaitAsync(ItemRuntimeRig.Bound);
        Assert.Single(sink.PresentedPts);
    }

    [Fact]
    public async Task ARequestLeftWhenAStillRunPlays_IsNotAnswered()
    {
        var clock = new FakeClock();
        var sink = new RecordingSink();
        var pacer = new ClockSelectVideoSink(sink, clock, capacity: 4);
        pacer.BeginRun(still: true);
        var answers = 0;
        pacer.RequestStillFrame(new StillFrameRequest(1, After: null), _ => Interlocked.Increment(ref answers));

        pacer.PlayStillRun();
        clock.Advance(At7);
        await pacer.PresentAsync(new CountedFrame(At7), default);
        await sink.WaitForCountAsync(1);
        await pacer.DisposeAsync();

        Assert.Equal(0, answers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheFrameARunHasShown_IsKnownFromTheSinksCallOn_OrOnceAStillRunPlays_AndNotInTheNextRun(bool still)
    {
        var clock = new FakeClock();
        clock.Advance(At7);
        ClockSelectVideoSink? pacer = null;
        TimeSpan? inTheCall = null;
        var sink = new RecordingSink { OnPresent = () => inTheCall ??= pacer!.LastShownFrame };
        await using var created = pacer = new ClockSelectVideoSink(sink, clock, capacity: 4);
        pacer.BeginRun(still: still);
        Assert.Null(pacer.LastShownFrame);

        await pacer.PresentAsync(new CountedFrame(At7), default);
        if (still)
            await Ask(pacer, 1);
        else
            await sink.WaitForCountAsync(1);

        // The answer to a still run's request says whether the sink took the frame.
        Assert.Equal(still ? null : At7, inTheCall);
        Assert.Equal(still ? null : At7, pacer.LastShownFrame);
        pacer.PlayStillRun();
        Assert.Equal(At7, pacer.LastShownFrame);

        pacer.Flush();
        Assert.Equal(At7, pacer.LastShownFrame);
        pacer.BeginRun();
        Assert.Null(pacer.LastShownFrame);
    }

    // ── The first frame of a run that plays ─────────────────────────────────

    [Fact]
    public async Task ARunThatPlays_AnswersWithItsFirstFrame_WhenTheClockShowsIt_AndOnce()
    {
        var clock = new FakeClock();
        var sink = new RecordingSink();
        await using var pacer = new ClockSelectVideoSink(sink, clock, capacity: 4);
        pacer.BeginRun();
        var answers = new List<StillFrameLanding>();
        var answer = AskFirst(pacer, answers.Add);

        var parked = await pacer.ParkedGenerationAsync();
        await pacer.PresentAsync(new CountedFrame(At7), default);
        await pacer.WaitForParkAfterAsync(parked);
        Assert.False(answer.IsCompleted, "the frame is in the ring, and not yet due");

        clock.Advance(At7);
        Assert.Equal(StillFrameLanding.Shown(At7), await answer);

        // The loop answers before it goes on to the next frame, so a second answer would be in by its park.
        parked = await pacer.ParkedGenerationAsync();
        clock.Advance(At7 + Frame);
        await pacer.PresentAsync(new CountedFrame(At7 + Frame), default);
        await sink.WaitForCountAsync(2);
        await pacer.WaitForParkAfterAsync(parked);
        Assert.Single(answers);
    }

    [Fact]
    public async Task ASinkThatThrowsOnTheFirstFrame_FailsTheAnswer_AndIsReported()
    {
        var sink = new ScriptedSink { FailPresent = call => call == 1 };
        var failures = new SinkFailureRecorder();
        await using var pacer = NewPacer(sink, failures);
        pacer.BeginRun();
        var answer = AskFirst(pacer);

        await pacer.PresentAsync(new CountedFrame(TimeSpan.Zero), default);

        AssertTheSinksFailure(sink, await answer);
        Assert.Same(sink.Thrown[0], (await failures.WaitForReportAsync(1)).Inner);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ARunThatPlaysToItsEndWithNoFrame_AnswersThatThereIsNone(bool askedFirst, bool videoEndsAlone)
    {
        await using var pacer = new ClockSelectVideoSink(new RecordingSink(), new FakeClock(), capacity: 4);
        pacer.BeginRun();
        void End()
        {
            if (videoEndsAlone)
                pacer.SignalNoFrames(); // the audio plays on
            else
                pacer.SignalInputComplete();
        }

        if (!askedFirst)
            End();
        var answer = AskFirst(pacer);
        if (askedFirst)
            End();

        Assert.Equal(StillFrameLanding.None, await answer);
    }

    [Fact]
    public async Task AnInputThatEndsWithTheFirstFrameStillToShow_LeavesTheAnswerToTheFrame()
    {
        var clock = new FakeClock();
        await using var pacer = new ClockSelectVideoSink(new RecordingSink(), clock, capacity: 4);
        pacer.BeginRun();
        var answer = AskFirst(pacer);
        await pacer.PresentAsync(new CountedFrame(At7), default);
        pacer.SignalInputComplete();
        Assert.False(answer.IsCompleted);

        clock.Advance(At7);
        Assert.Equal(StillFrameLanding.Shown(At7), await answer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFirstFrameNoLongerWanted_IsShown_AndNotAnswered(bool byTheNextRun)
    {
        var sink = new RecordingSink();
        var pacer = new ClockSelectVideoSink(sink, new FakeClock(), capacity: 4);
        pacer.BeginRun();
        var answers = 0;
        pacer.RequestFirstFrame(_ => Interlocked.Increment(ref answers));

        if (byTheNextRun)
            pacer.BeginRun();
        else
            pacer.RetireStillFrame();
        await pacer.PresentAsync(new CountedFrame(TimeSpan.Zero), default);
        await sink.WaitForCountAsync(1);
        await pacer.DisposeAsync(); // waits for the loop, which answers before it goes on

        Assert.Equal(0, answers);
    }

    private static void AssertTheSinksFailure(ScriptedSink sink, StillFrameLanding landing)
    {
        Assert.Equal(StillFrameLandingKind.Failed, landing.Kind);
        Assert.Same(sink.Thrown[0], Assert.IsType<SinkFailedException>(landing.Error).InnerException);
    }

    private static Task<StillFrameLanding> AskFirst(ClockSelectVideoSink pacer, Action<StillFrameLanding>? also = null)
    {
        var answered = new TaskCompletionSource<StillFrameLanding>(TaskCreationOptions.RunContinuationsAsynchronously);
        pacer.RequestFirstFrame(landing =>
        {
            also?.Invoke(landing);
            answered.TrySetResult(landing);
        });
        return answered.Task.WaitAsync(ItemRuntimeRig.Bound);
    }

    private static async Task<StillFrameLanding> Ask(ClockSelectVideoSink pacer, long number, TimeSpan? after = null)
    {
        var answered = new TaskCompletionSource<StillFrameLanding>(TaskCreationOptions.RunContinuationsAsynchronously);
        pacer.RequestStillFrame(new StillFrameRequest(number, after), answered.SetResult);
        return await answered.Task.WaitAsync(ItemRuntimeRig.Bound);
    }
}

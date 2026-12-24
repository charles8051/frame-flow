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

        var failed = await Ask(pacer, 1);
        Assert.Equal(StillFrameLanding.Failed(sink.Thrown[0]), failed);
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

    private static async Task<StillFrameLanding> Ask(ClockSelectVideoSink pacer, long number, TimeSpan? after = null)
    {
        var answered = new TaskCompletionSource<StillFrameLanding>(TaskCreationOptions.RunContinuationsAsynchronously);
        pacer.RequestStillFrame(new StillFrameRequest(number, after), answered.SetResult);
        return await answered.Task.WaitAsync(ItemRuntimeRig.Bound);
    }
}

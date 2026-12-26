// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Audio.OpenAL;
using FrameFlow.Audio.OpenAL.Core;
using FrameFlow.Media;

namespace FrameFlow.Audio.Tests;

/// <summary>
/// Exhaustive reachability, named invariant tests, and CsCheck random-walk tests for
/// <see cref="OpenAlAudioProtocol"/> (#753).
/// </summary>
public sealed class OpenAlAudioProtocolWalkTests
{
    private const int CoalesceTarget = 4800;
    private const int PreBufferCount = 4;
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(2);

    private static OpenAlSinkState Initial() => OpenAlSinkState.Initial(CoalesceTarget, PreBufferCount);

    private static OpenAlSinkState ActivateCold(OpenAlSinkState state)
    {
        var plan = OpenAlAudioProtocol.PlanActivate(state);
        Assert.Equal(ActivateAction.AcquireNewDevice, plan.Action);
        return OpenAlAudioProtocol.CompleteColdActivate(plan.Next).Next;
    }

    private static OpenAlSinkState PrimeToPlaying(OpenAlSinkState state)
    {
        var accepted = OpenAlAudioProtocol.AcceptPresent(
            state,
            sampleRate: 48000,
            channels: 2,
            presentationTime: TimeSpan.FromSeconds(1),
            sampleCount: CoalesceTarget
        );
        Assert.True(accepted.Accepted);
        var uploaded = OpenAlAudioProtocol.CompleteUpload(accepted.Next, queuedDepth: PreBufferCount);
        Assert.True(uploaded.ShouldStartPlayback);
        return uploaded.Next;
    }

    [Fact]
    public void AllSevenPhases_AreReachable()
    {
        var reached = new HashSet<OpenAlSinkPhase>();

        var s0 = Initial();
        reached.Add(s0.Phase); // Inactive

        var s1 = ActivateCold(s0);
        reached.Add(s1.Phase); // Priming

        var s2 = PrimeToPlaying(s1);
        reached.Add(s2.Phase); // Playing

        var s3 = OpenAlAudioProtocol.CompletePause(s2, TimeSpan.FromSeconds(2));
        reached.Add(s3.Phase); // Paused

        var (s4, canDrain) = OpenAlAudioProtocol.BeginDrain(s2, StallLimit, TimeSpan.Zero);
        Assert.True(canDrain);
        reached.Add(s4.Phase); // Draining

        var revoked = OpenAlAudioProtocol.DeviceRevoked(s2);
        Assert.True(revoked.ShouldReleaseDevice);
        reached.Add(revoked.Next.Phase); // DeviceLost

        var disposed = OpenAlAudioProtocol.Dispose(s2);
        Assert.True(disposed.ShouldReleaseDevice);
        reached.Add(disposed.Next.Phase); // Disposed

        Assert.Equal(
            Enum.GetValues<OpenAlSinkPhase>().ToHashSet(),
            reached
        );
    }

    [Fact]
    public void Clock_NeverMovesWhilePaused_AndDoesNotConsultDevice()
    {
        var pausedAt = TimeSpan.FromSeconds(12.5);
        var playing = PrimeToPlaying(ActivateCold(Initial()));
        var paused = OpenAlAudioProtocol.CompletePause(playing, pausedAt);

        var read = OpenAlAudioProtocol.PreparePlaybackTimeRead(paused);
        Assert.False(read.NeedsDeviceRead);
        Assert.Equal(pausedAt, read.ImmediatePosition);
        Assert.Equal(OpenAlSinkPhase.Paused, paused.Phase);
    }

    [Fact]
    public void Resume_FromPausedSource_ContinuesFromPausedPosition_AndInvalidatesAnchors()
    {
        var playing = PrimeToPlaying(ActivateCold(Initial()));
        var read = OpenAlAudioProtocol.ComputePlaybackTime(
            playing,
            sampleOffset: 4800,
            sessionElapsed: TimeSpan.FromMilliseconds(100),
            nowTicks: 1000,
            timestampFrequency: 10000,
            sessionClockRunning: true
        );
        var pausedAt = TimeSpan.FromSeconds(1.1);
        var paused = OpenAlAudioProtocol.CompletePause(read.Next, pausedAt);

        var plan = OpenAlAudioProtocol.PlanResume(paused, DrainSourceState.Paused);
        Assert.True(plan.Active);
        Assert.True(plan.ShouldPlaySource);
        Assert.True(plan.ShouldRebase);
        Assert.False(plan.RearmPreBufferGate);
        Assert.Equal(AudioClockAnchor.None, plan.NextAfterInvalidate.ClockAnchor);
        Assert.Equal(AudioClockRateAnchor.None, plan.NextAfterInvalidate.RateAnchor);

        var resumed = OpenAlAudioProtocol.CompleteResume(
            plan.NextAfterInvalidate,
            plan.ResumeAt,
            sampleOffset: 9600,
            plan.RearmPreBufferGate
        );
        Assert.Equal(OpenAlSinkPhase.Playing, resumed.Phase);
        Assert.True(resumed.Queue.SourceStarted);
        Assert.Null(resumed.PausedPosition);
        Assert.Equal(AudioClockAnchor.None, resumed.ClockAnchor);
        Assert.Equal(AudioClockRateAnchor.None, resumed.RateAnchor);
        Assert.Equal(pausedAt, resumed.Clock.Position(9600, resumed.SampleRate));
    }

    [Theory]
    [InlineData("Stopped")]
    [InlineData("Initial")]
    public void Resume_FromDrainedOrNeverStartedSource_RebasesAndRearmsPreBufferGate(string observedName)
    {
        var observed = observedName == "Stopped" ? DrainSourceState.Stopped : DrainSourceState.Initial;
        var pausedAt = TimeSpan.FromSeconds(3.25);
        var playing = PrimeToPlaying(ActivateCold(Initial()));
        var paused = OpenAlAudioProtocol.CompletePause(playing, pausedAt);

        var plan = OpenAlAudioProtocol.PlanResume(paused, observed);
        Assert.True(plan.Active);
        Assert.False(plan.ShouldPlaySource);
        Assert.True(plan.ShouldRebase);
        Assert.True(plan.RearmPreBufferGate);

        var resumed = OpenAlAudioProtocol.CompleteResume(
            plan.NextAfterInvalidate,
            plan.ResumeAt,
            sampleOffset: 2400,
            plan.RearmPreBufferGate
        );
        Assert.Equal(OpenAlSinkPhase.Priming, resumed.Phase);
        Assert.False(resumed.Queue.SourceStarted);
        Assert.True(resumed.Queue.Priming);
        Assert.Equal(pausedAt, resumed.Clock.Position(2400, resumed.SampleRate));
    }

    [Fact]
    public void PauseDuringPriming_KeepsPreBufferGateShutOnUpload()
    {
        var priming = ActivateCold(Initial());
        var accepted = OpenAlAudioProtocol.AcceptPresent(
            priming,
            sampleRate: 48000,
            channels: 2,
            presentationTime: TimeSpan.Zero,
            sampleCount: CoalesceTarget
        ).Next;
        var paused = OpenAlAudioProtocol.CompletePause(accepted, TimeSpan.Zero);

        var uploaded = OpenAlAudioProtocol.CompleteUpload(paused, queuedDepth: PreBufferCount + 2);
        Assert.False(uploaded.ShouldStartPlayback);
        Assert.False(uploaded.Next.Queue.SourceStarted);
        Assert.Equal(OpenAlSinkPhase.Paused, uploaded.Next.Phase);
    }

    [Fact]
    public void DeviceLost_AndDisposed_BlockDeviceCalls_AndDisposedIsTerminal()
    {
        var playing = PrimeToPlaying(ActivateCold(Initial()));

        var lost = OpenAlAudioProtocol.DeviceRevoked(playing);
        Assert.True(lost.ShouldReleaseDevice);
        Assert.False(lost.Next.CanTouchDevice);
        Assert.False(OpenAlAudioProtocol.CanPause(lost.Next));
        Assert.False(OpenAlAudioProtocol.PlanResume(lost.Next, DrainSourceState.Paused).Active);
        Assert.False(OpenAlAudioProtocol.ShouldRecycleProcessed(lost.Next, force: true));
        Assert.Equal(UploadDecision.Nothing, OpenAlAudioProtocol.PlanUpload(lost.Next, 4, AlSourceState.PlayingOrInitial));
        Assert.False(OpenAlAudioProtocol.BeginDrain(lost.Next, StallLimit, TimeSpan.Zero).CanDrain);

        var disposed = OpenAlAudioProtocol.Dispose(playing);
        Assert.True(disposed.ShouldReleaseDevice);
        Assert.True(disposed.Next.IsDisposed);
        Assert.Equal(ActivateAction.None, OpenAlAudioProtocol.PlanActivate(disposed.Next).Action);
        Assert.Equal(OpenAlSinkPhase.Disposed, OpenAlAudioProtocol.FailColdActivate(disposed.Next).Phase);
        Assert.Equal(OpenAlSinkPhase.Disposed, OpenAlAudioProtocol.SeekBaseline(disposed.Next, TimeSpan.FromSeconds(5)).Phase);
        Assert.False(OpenAlAudioProtocol.Dispose(disposed.Next).ShouldReleaseDevice);
    }

    [Fact]
    public void Drain_HandlesInitialStart_PausedNoStall_AndFinishPreservesCreditedSamples()
    {
        var priming = ActivateCold(Initial());
        var accepted = OpenAlAudioProtocol.AcceptPresent(
            priming,
            sampleRate: 48000,
            channels: 2,
            presentationTime: TimeSpan.Zero,
            sampleCount: 1200
        ).Next;

        var uploaded = OpenAlAudioProtocol.CompleteUpload(accepted, queuedDepth: 1).Next;
        var (draining, canDrain) = OpenAlAudioProtocol.BeginDrain(uploaded, StallLimit, TimeSpan.Zero);
        Assert.True(canDrain);

        var startDecision = OpenAlAudioProtocol.StepDrain(
            draining,
            DrainSourceState.Initial,
            queuedBuffers: 1,
            sampleOffset: 0,
            now: TimeSpan.FromMilliseconds(10)
        );
        Assert.Equal(DrainStep.StartSource, startDecision.Step);
        Assert.True(startDecision.ShouldStartSource);
        Assert.True(startDecision.Next.Queue.SourceStarted);

        var paused = OpenAlAudioProtocol.CompletePause(startDecision.Next, TimeSpan.FromSeconds(1));
        var pausedStep = OpenAlAudioProtocol.StepDrain(
            paused,
            DrainSourceState.Initial,
            queuedBuffers: 1,
            sampleOffset: 0,
            now: TimeSpan.FromMinutes(10)
        );
        Assert.Equal(DrainStep.Wait, pausedStep.Step);

        var completed = OpenAlAudioProtocol.StepDrain(
            startDecision.Next,
            DrainSourceState.Stopped,
            queuedBuffers: 0,
            sampleOffset: 0,
            now: TimeSpan.FromMilliseconds(20)
        );
        Assert.Equal(DrainStep.Complete, completed.Step);
        Assert.True(completed.ShouldForceRecycleOnComplete);

        // Simulate forced recycle crediting samples before FinishDrain runs.
        var credited = OpenAlAudioProtocol.CreditProcessedSamples(completed.Next, 2400);
        var finished = OpenAlAudioProtocol.FinishDrain(credited);
        Assert.Equal(2400, finished.Clock.ProcessedSamplesPerChannel);
        Assert.False(finished.Queue.SourceStarted);
        Assert.Null(finished.ActiveDrain);
        Assert.Equal(OpenAlSinkPhase.Priming, finished.Phase);
    }

    [Fact]
    public void RandomCommandSequences_PreserveProtocolInvariants()
    {
        var opGen = Gen.Int[0, 11];
        opGen.Array[1, 25].Sample(ops =>
        {
            var state = Initial();
            foreach (var op in ops)
            {
                switch (op)
                {
                    case 0:
                        var plan = OpenAlAudioProtocol.PlanActivate(state);
                        state = plan.Action == ActivateAction.AcquireNewDevice
                            ? OpenAlAudioProtocol.CompleteColdActivate(plan.Next).Next
                            : plan.Next;
                        break;
                    case 1:
                        state = OpenAlAudioProtocol.AcceptPresent(state, 48000, 2, TimeSpan.FromSeconds(1), CoalesceTarget).Next;
                        break;
                    case 2:
                        state = OpenAlAudioProtocol.CompleteUpload(state, PreBufferCount).Next;
                        break;
                    case 3:
                        state = OpenAlAudioProtocol.ObserveFlushUnderrun(state, AlSourceState.Stopped).Next;
                        break;
                    case 4:
                        state = OpenAlAudioProtocol.CompletePause(state, TimeSpan.FromSeconds(2));
                        break;
                    case 5:
                        var r = OpenAlAudioProtocol.PlanResume(state, DrainSourceState.Paused);
                        if (r.Active)
                            state = OpenAlAudioProtocol.CompleteResume(r.NextAfterInvalidate, r.ResumeAt, 0, r.RearmPreBufferGate);
                        break;
                    case 6:
                        var rs = OpenAlAudioProtocol.PlanResume(state, DrainSourceState.Stopped);
                        if (rs.Active)
                            state = OpenAlAudioProtocol.CompleteResume(rs.NextAfterInvalidate, rs.ResumeAt, 0, rs.RearmPreBufferGate);
                        break;
                    case 7:
                        state = OpenAlAudioProtocol.SeekBaseline(state, TimeSpan.FromSeconds(4));
                        break;
                    case 8:
                        state = OpenAlAudioProtocol.BeginDrain(state, StallLimit, TimeSpan.Zero).Next;
                        break;
                    case 9:
                        var d = OpenAlAudioProtocol.StepDrain(state, DrainSourceState.Stopped, 0, 0, TimeSpan.FromMilliseconds(10));
                        state = d.Step == DrainStep.Complete ? OpenAlAudioProtocol.FinishDrain(d.Next) : d.Next;
                        break;
                    case 10:
                        state = OpenAlAudioProtocol.Deactivate(state).Next;
                        break;
                    case 11:
                        state = OpenAlAudioProtocol.DeviceRevoked(state).Next;
                        break;
                }

                AssertInvariants(state);
            }
        }, iter: 500);
    }

    private static void AssertInvariants(OpenAlSinkState state)
    {
        if (state.Phase is OpenAlSinkPhase.DeviceLost or OpenAlSinkPhase.Disposed)
        {
            Assert.False(state.HasDevice);
            Assert.False(state.CanTouchDevice);
            Assert.Null(state.ActiveDrain);
            Assert.Null(state.PausedPosition);
        }

        if (state.Phase == OpenAlSinkPhase.Playing)
            Assert.True(state.Queue.SourceStarted);

        if (state.Phase == OpenAlSinkPhase.Paused)
            Assert.NotNull(state.PausedPosition);
    }
}

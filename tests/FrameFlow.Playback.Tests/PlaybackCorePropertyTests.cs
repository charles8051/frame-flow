using CsCheck;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

public sealed class PlaybackCorePropertyTests
{
    [Fact]
    public void SinkFailureRun_ResetClearsInARow_WhilePreservingThrottle()
    {
        var now = TimeSpan.FromSeconds(10);
        var run = default(SinkFailureRun);
        for (int i = 0; i <= SinkFailureRun.MaxConsecutiveFailures; i++)
            (run, _) = run.Failed(now);

        Assert.True(run.Faulted);
        var reset = run.Reset();
        Assert.False(reset.Faulted);
        Assert.Equal(0, reset.InARow);
        Assert.Equal(run.ReportedAt, reset.ReportedAt);

        // First failure after reset does not escalate immediately, and respects ReportInterval.
        var (afterReset, verdict) = reset.Failed(now + TimeSpan.FromSeconds(1));
        Assert.Equal(SinkFailureAction.Continue, verdict.Action);
        Assert.False(verdict.Report);
        Assert.Equal(1, afterReset.InARow);
    }

    [Fact]
    public void SinkFailureRun_ThrottleReportsAtMostOncePerInterval()
    {
        var genStep = Gen.Int[0, 10].Select(s => TimeSpan.FromSeconds(s));
        var genIsFail = Gen.Bool;

        Gen.Select(genStep, genIsFail).Array[1, 50].Sample(events =>
        {
            var run = default(SinkFailureRun);
            var now = TimeSpan.Zero;
            TimeSpan? lastReported = null;

            foreach (var (dt, isFail) in events)
            {
                now += dt;
                if (!isFail)
                {
                    run = run.Presented();
                    Assert.Equal(0, run.InARow);
                    Assert.False(run.Faulted);
                    continue;
                }

                var (next, verdict) = run.Failed(now);
                if (verdict.Report)
                {
                    Assert.Equal(SinkFailureAction.Continue, verdict.Action);
                    if (lastReported is { } prev)
                        Assert.True(now - prev >= SinkFailureRun.ReportInterval);
                    lastReported = now;
                }
                if (verdict.Action == SinkFailureAction.Escalate)
                    Assert.True(next.InARow > SinkFailureRun.MaxConsecutiveFailures);
                run = next;
            }
        });
    }

    [Fact]
    public void PlaybackProtocol_PlayFromPlaying_IsIdempotent_AndPauseFromPaused_IsNotHandled()
    {
        var play = PlaybackProtocol.Advance(InternalPlaybackState.Playing, PlaybackTrigger.Play, default);
        Assert.True(play.Handled);
        Assert.Equal(InternalPlaybackState.Playing, play.NextState);
        Assert.Empty(play.Actions);

        var pause = PlaybackProtocol.Advance(InternalPlaybackState.Paused, PlaybackTrigger.Pause, default);
        Assert.False(pause.Handled);
        Assert.Equal(InternalPlaybackState.Paused, pause.NextState);
    }

    [Fact]
    public void PacerStarvation_ThresholdRespectsMinimumWait()
    {
        var genDur = Gen.Int[-10, 5000].Select(ms => TimeSpan.FromMilliseconds(ms));
        genDur.Sample(dur =>
        {
            var threshold = PacerStarvation.Threshold(dur);
            Assert.True(threshold >= PacerStarvation.MinimumWait);
        });
    }

    [Fact]
    public void PlaybackProtocol_IsTotalAcrossAllStatesAndTriggers()
    {
        var states = Enum.GetValues<InternalPlaybackState>();
        var triggers = Enum.GetValues<PlaybackTrigger>();
        var inputs = new[] { default(PlaybackInputs), new PlaybackInputs(HasSession: true) };

        foreach (var state in states)
            foreach (var trigger in triggers)
                foreach (var input in inputs)
                {
                    var decision = PlaybackProtocol.Advance(state, trigger, input);
                    Assert.NotNull(decision.Actions);
                }
    }
}

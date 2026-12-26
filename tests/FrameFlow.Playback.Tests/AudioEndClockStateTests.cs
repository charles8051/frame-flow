// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

public sealed class AudioEndClockStateTests
{
    private const long Freq = 10_000_000; // 1 tick = 100 ns

    [Fact]
    public void BeforeHandOff_ReadDelegatesToAudioLatest()
    {
        var state = AudioEndClockState.Initial;
        var audio = TimeSpan.FromSeconds(3.5);

        Assert.Equal(audio, state.Read(audio, nowTicks: 100 * Freq, Freq));
        Assert.Null(state.TimeUntil(TimeSpan.FromSeconds(4), audio, nowTicks: 100 * Freq, Freq));
        Assert.Equal(TimeSpan.Zero, state.TimeUntil(TimeSpan.FromSeconds(3), audio, nowTicks: 100 * Freq, Freq));
    }

    [Fact]
    public void AfterHandOff_AdvancesMonotonicallyFromDrainedPosition()
    {
        var anchor = TimeSpan.FromSeconds(4.0);
        var state = AudioEndClockState.Initial.OnAudioDrained(anchor, nowTicks: 10 * Freq);

        Assert.True(state.HandedOff);
        Assert.Equal(anchor, state.Read(TimeSpan.FromSeconds(1), nowTicks: 10 * Freq, Freq));
        Assert.Equal(anchor, state.Read(TimeSpan.FromSeconds(1), nowTicks: 5 * Freq, Freq)); // clamped non-negative
        Assert.Equal(TimeSpan.FromSeconds(4.5), state.Read(TimeSpan.FromSeconds(1), nowTicks: 10 * Freq + Freq / 2, Freq));
        Assert.Equal(
            TimeSpan.FromMilliseconds(250),
            state.TimeUntil(TimeSpan.FromSeconds(4.75), TimeSpan.Zero, nowTicks: 10 * Freq + Freq / 2, Freq)
        );
    }

    [Fact]
    public void OnAudioDrained_IsIdempotent()
    {
        var first = AudioEndClockState.Initial.OnAudioDrained(TimeSpan.FromSeconds(4), nowTicks: 10 * Freq);
        var second = first.OnAudioDrained(TimeSpan.FromSeconds(9), nowTicks: 99 * Freq);

        Assert.Equal(first, second);
    }

    [Fact]
    public void PauseBeforeDrain_EntersHandedOffPausedAtDrainedPosition()
    {
        var state = AudioEndClockState.Initial
            .OnPause(TimeSpan.FromSeconds(3.8), nowTicks: 10 * Freq, Freq)
            .OnAudioDrained(TimeSpan.FromSeconds(4.0), nowTicks: 12 * Freq);

        Assert.True(state.HandedOff);
        Assert.True(state.Paused);
        Assert.Equal(TimeSpan.FromSeconds(4.0), state.Read(TimeSpan.Zero, nowTicks: 20 * Freq, Freq));
        Assert.Null(state.TimeUntil(TimeSpan.FromSeconds(5.0), TimeSpan.Zero, nowTicks: 20 * Freq, Freq));

        var resumed = state.OnResume(nowTicks: 20 * Freq);
        Assert.False(resumed.Paused);
        Assert.Equal(TimeSpan.FromSeconds(4.5), resumed.Read(TimeSpan.Zero, nowTicks: 20 * Freq + Freq / 2, Freq));
    }

    [Fact]
    public void PauseAndResumeAfterHandOff_FreezesAndContinuesWithoutJump()
    {
        var state = AudioEndClockState.Initial
            .OnAudioDrained(TimeSpan.FromSeconds(4.0), nowTicks: 10 * Freq)
            .OnPause(TimeSpan.Zero, nowTicks: 11 * Freq, Freq);

        Assert.Equal(TimeSpan.FromSeconds(5.0), state.Read(TimeSpan.Zero, nowTicks: 100 * Freq, Freq));

        var resumed = state.OnResume(nowTicks: 100 * Freq);
        Assert.Equal(TimeSpan.FromSeconds(5.0), resumed.Read(TimeSpan.Zero, nowTicks: 100 * Freq, Freq));
        Assert.Equal(TimeSpan.FromSeconds(5.25), resumed.Read(TimeSpan.Zero, nowTicks: 100 * Freq + Freq / 4, Freq));
    }

    [Fact]
    public void ResetForRun_ReturnsToFollowingAudio_PreservingPauseFlag()
    {
        var handedOffPaused = AudioEndClockState.Initial
            .OnAudioDrained(TimeSpan.FromSeconds(4.0), nowTicks: 10 * Freq)
            .OnPause(TimeSpan.Zero, nowTicks: 11 * Freq, Freq);

        var reset = handedOffPaused.ResetForRun(paused: handedOffPaused.Paused);
        Assert.False(reset.HandedOff);
        Assert.True(reset.Paused);
        Assert.Equal(TimeSpan.FromSeconds(0.5), reset.Read(TimeSpan.FromSeconds(0.5), nowTicks: 50 * Freq, Freq));
    }

    [Fact]
    public void Property_HandedOffRunningClock_IsMonotonicInTicks()
    {
        Gen.Long[0, 10_000_000]
            .Select(Gen.Long[0, 1_000_000_000], Gen.Long[0, 1_000_000_000], Gen.Long[1, 100_000_000])
            .Sample((anchorMs, t0, dt, freq) =>
            {
                var state = AudioEndClockState.Initial.OnAudioDrained(TimeSpan.FromMilliseconds(anchorMs), t0);
                var r0 = state.Read(TimeSpan.Zero, t0, freq);
                var r1 = state.Read(TimeSpan.Zero, t0 + dt, freq);
                return r1 >= r0 && r0 == TimeSpan.FromMilliseconds(anchorMs);
            });
    }

    [Fact]
    public void Property_PauseResumeSequence_NeverMovesBackwards()
    {
        var stepGen = Gen.Byte[0, 3].Select(Gen.Long[1, 10_000_000]);
        stepGen.List[1, 30].Sample(steps =>
        {
            var state = AudioEndClockState.Initial.OnAudioDrained(TimeSpan.Zero, nowTicks: 0);
            long now = 0;
            var prev = TimeSpan.Zero;
            foreach (var (op, dt) in steps)
            {
                now += dt;
                state = op switch
                {
                    0 => state.OnPause(TimeSpan.Zero, now, Freq),
                    1 => state.OnResume(now),
                    _ => state,
                };
                var cur = state.Read(TimeSpan.Zero, now, Freq);
                if (cur < prev)
                    return false;
                prev = cur;
            }
            return true;
        });
    }
}

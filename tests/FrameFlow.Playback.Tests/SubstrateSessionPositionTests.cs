// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.Time.Testing;
using static FrameFlow.Playback.Tests.ItemRuntimeRig;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// Pins that the position of an audio-mastered item waits for its first sound (#903): from its first
/// play, from a play over a pause, and from a seek while it plays.
/// </summary>
public sealed class SubstrateSessionPositionTests
{
    private static readonly MediaShape AudioSeats = MediaShape.AudioAndVideo with { AudioMasters = true, AudioSeats = true };
    private static readonly TimeSpan At3 = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Walk = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan Heard = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task TheFirstPlay_HoldsThePositionUntilTheFirstSound()
    {
        var time = new FakeTimeProvider();
        await using var rig = await ItemRuntimeRig.Create(AudioSeats, clockTime: time).PlayingAsync();

        AssertWaitsForSound(rig, time, TimeSpan.Zero);
    }

    [Fact]
    public async Task ASeekWhilePlaying_HoldsThePositionAtItsTarget_UntilTheFirstSound()
    {
        var time = new FakeTimeProvider();
        await using var rig = await ItemRuntimeRig.Create(AudioSeats, clockTime: time).PlayingAsync();
        Sink(rig).Hear(Heard);
        time.Advance(TimeSpan.FromSeconds(1));

        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);

        AssertWaitsForSound(rig, time, At3);
    }

    [Fact]
    public async Task APlayAfterAPausedSeek_HoldsThePositionAtItsTarget_UntilTheFirstSound()
    {
        var time = new FakeTimeProvider();
        await using var rig = await ItemRuntimeRig.Create(AudioSeats, clockTime: time).PlayingAsync();
        Sink(rig).Hear(Heard);
        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(At3, rig.Position.Position);

        await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);

        AssertWaitsForSound(rig, time, At3);
    }

    [Fact]
    public async Task SoundThatMovesWhileTheSinkResumes_HasBeenHeard()
    {
        var time = new FakeTimeProvider();
        await using var rig = await ItemRuntimeRig.Create(AudioSeats, clockTime: time).PlayingAsync();
        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);
        var resuming = rig.Audio.HoldResume();
        var play = rig.Session.PlayAsync().AsTask();
        await resuming.WaitAsync(Bound);

        // All there is left of it: the audio clock does not move again.
        Sink(rig).Hear(Heard);
        rig.Audio.ReleaseResume();
        await play.WaitAsync(Bound);

        Assert.Equal(Heard, rig.Position.Position);
        time.Advance(Walk);
        Assert.Equal(Heard + Walk, rig.Position.Position);
    }

    [Fact]
    public async Task APauseBeforeTheFirstSound_LeavesThePositionAtTheSeeksTarget()
    {
        var time = new FakeTimeProvider();
        await using var rig = await ItemRuntimeRig.Create(AudioSeats, clockTime: time).PlayingAsync();
        await rig.Session.SeekAsync(At3).AsTask().WaitAsync(Bound);
        time.Advance(Walk);

        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);

        Assert.True(rig.Position.IsPaused);
        Assert.Equal(At3, rig.Position.Position);
    }

    [Theory]
    [InlineData(true)] // its origin cannot be seated, so it may read anything before its first sound
    [InlineData(false)] // it is no clock at all: the wallclock masters
    public async Task WhereTheSinkCannotSay_ThePositionRunsFromThePlay(bool audioMasters)
    {
        var time = new FakeTimeProvider();
        await using var rig = await ItemRuntimeRig
            .Create(MediaShape.AudioAndVideo with { AudioMasters = audioMasters }, clockTime: time)
            .PlayingAsync();

        time.Advance(Walk);

        Assert.Equal(Walk, rig.Position.Position);
    }

    private static void AssertWaitsForSound(ItemRuntimeRig rig, FakeTimeProvider time, TimeSpan from)
    {
        time.Advance(Walk);
        Assert.True(rig.Position.IsRunning);
        Assert.Equal(from, rig.Position.Position);

        Sink(rig).Hear(Heard);
        Assert.Equal(from + Heard, rig.Position.Position);
        time.Advance(Walk);
        Assert.Equal(from + Heard + Walk, rig.Position.Position);
    }

    private static SeatedClockAudioSink Sink(ItemRuntimeRig rig) => (SeatedClockAudioSink)rig.Audio;
}

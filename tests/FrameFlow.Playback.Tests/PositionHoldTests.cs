// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Playback.Core;
using Microsoft.Extensions.Time.Testing;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// Pins where the position stands until an audio-mastered item is heard (#903), as the rule and as the
/// clock that applies it.
/// </summary>
public sealed class PositionHoldTests
{
    private static readonly TimeSpan At3 = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan At5 = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(10);

    private static readonly Gen<TimeSpan> Time = Gen.Int[0, 20].Select(tenths => TimeSpan.FromMilliseconds(100 * tenths));
    private static readonly Gen<TimeSpan?> Frame = Gen.OneOf(Gen.Const((TimeSpan?)null), Time.Select(at => (TimeSpan?)at));

    [Fact]
    public void ThePosition_IsTheSoundsOnceItMoves_AndNeverGoesBackForAFrame()
    {
        Gen.Select(Time, Time, Frame, Time, Frame)
            .Sample(
                (at, soundBefore, shownBefore, sound, shown) =>
                {
                    var hold = new PositionHold(at, new PlayedSoFar(soundBefore, shownBefore));
                    var reached = hold.Reached(new PlayedSoFar(sound, shown));

                    if (sound > soundBefore)
                        return reached == sound;
                    if (shown == shownBefore || shown is null || shown <= at)
                        return reached is null;
                    return reached == shown;
                }
            );
    }

    [Fact]
    public void AHeldClock_RunsWithItsPositionStill_UntilTheSoundMoves()
    {
        var (time, clock, played) = Held();

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(clock.IsRunning);
        Assert.Equal(At3, clock.Position);

        played.Sound += Tick;
        Assert.Equal(At3 + Tick, clock.Position);

        // From there it is wall time, and a sound that stops does not stop it.
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(At3 + Tick + TimeSpan.FromSeconds(2), clock.Position);
    }

    [Fact]
    public void AFirstReadLongAfterTheSoundBegan_IsWhereTheSoundIs()
    {
        var (time, clock, played) = Held();

        time.Advance(At5);
        played.Sound = At5;

        Assert.Equal(At5, clock.Position);
    }

    [Fact]
    public void WhereNoSoundComes_AFrameAfterThePositionMovesIt()
    {
        var (time, clock, played) = Held();

        played.Shown = At3;
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(At3, clock.Position);

        played.Shown = At3 + Tick;
        Assert.Equal(At3 + Tick, clock.Position);
        time.Advance(Tick);
        Assert.Equal(At3 + (2 * Tick), clock.Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APause_StopsTheClockWhereTheItemHadPlayedTo(bool heard)
    {
        var (time, clock, played) = Held();
        time.Advance(TimeSpan.FromSeconds(1));
        if (heard)
            played.Sound += Tick;

        clock.Pause();
        played.Sound = At5;
        time.Advance(TimeSpan.FromSeconds(1));

        Assert.True(clock.IsPaused);
        Assert.Equal(heard ? At3 + Tick : At3, clock.Position);
        clock.Resume();
        time.Advance(Tick);
        Assert.Equal((heard ? At3 + Tick : At3) + Tick, clock.Position);
    }

    [Fact]
    public void ASeekAStartAndAStop_EndTheHold()
    {
        foreach (
            var (move, expected) in new (Action<HoldingPlaybackClock>, TimeSpan)[]
            {
                (c => c.Seek(At5), At5 + Tick),
                (c => c.Start(At5), At5 + Tick),
                (c => c.Stop(), TimeSpan.Zero),
            }
        )
        {
            var (time, clock, played) = Held();
            move(clock);
            played.Sound = TimeSpan.FromSeconds(9);
            time.Advance(Tick);
            Assert.Equal(expected, clock.Position);
        }
    }

    private static (FakeTimeProvider Time, HoldingPlaybackClock Clock, Played Played) Held()
    {
        var time = new FakeTimeProvider();
        var clock = new HoldingPlaybackClock(new PlaybackClock(time));
        var played = new Played { Sound = At3 };
        clock.Start(At3);
        clock.HoldAt(At3, new PlayedSoFar(At3, null), () => new PlayedSoFar(played.Sound, played.Shown));
        return (time, clock, played);
    }

    private sealed class Played
    {
        public TimeSpan Sound { get; set; }

        public TimeSpan? Shown { get; set; }
    }
}

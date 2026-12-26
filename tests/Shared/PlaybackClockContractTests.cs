// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Playback;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace FrameFlow.Tests.Shared;

/// <summary>
/// Shared contract suite for <see cref="IPlaybackClock"/> implementations (#946).
/// </summary>
public abstract class PlaybackClockContractTests
{
    /// <summary>Creates a fresh clock backed by <paramref name="timeProvider"/>.</summary>
    protected abstract IPlaybackClock CreateClock(TimeProvider timeProvider);

    [Fact]
    public void InitialState_IsZeroAndIdle()
    {
        var time = new FakeTimeProvider();
        var clock = CreateClock(time);

        Assert.Equal(TimeSpan.Zero, clock.Position);
        Assert.False(clock.IsRunning);
        Assert.False(clock.IsPaused);
    }

    [Fact]
    public void Start_SetsRunningAndAdvancesByExactElapsedDelta()
    {
        var time = new FakeTimeProvider();
        var clock = CreateClock(time);
        var start = TimeSpan.FromSeconds(5);

        clock.Start(start);
        Assert.True(clock.IsRunning);
        Assert.False(clock.IsPaused);
        Assert.Equal(start, clock.Position);

        time.Advance(TimeSpan.FromMilliseconds(750));
        Assert.Equal(start + TimeSpan.FromMilliseconds(750), clock.Position);

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(start + TimeSpan.FromMilliseconds(2750), clock.Position);
    }

    [Fact]
    public void Pause_FreezesPositionAndIsIdempotent()
    {
        var time = new FakeTimeProvider();
        var clock = CreateClock(time);

        // Pausing while idle is a no-op.
        clock.Pause();
        Assert.False(clock.IsRunning);
        Assert.False(clock.IsPaused);
        Assert.Equal(TimeSpan.Zero, clock.Position);

        clock.Start(TimeSpan.FromSeconds(1));
        time.Advance(TimeSpan.FromSeconds(3));
        clock.Pause();

        Assert.False(clock.IsRunning);
        Assert.True(clock.IsPaused);
        Assert.Equal(TimeSpan.FromSeconds(4), clock.Position);

        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(4), clock.Position);

        // Pausing again while paused preserves the frozen position.
        clock.Pause();
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(clock.IsPaused);
        Assert.Equal(TimeSpan.FromSeconds(4), clock.Position);
    }

    [Fact]
    public void Resume_ContinuesFromPausedPosition_AndIsNoOpWhenNotPaused()
    {
        var time = new FakeTimeProvider();
        var clock = CreateClock(time);

        // Resume while idle is a no-op.
        clock.Resume();
        Assert.False(clock.IsRunning);
        Assert.False(clock.IsPaused);

        clock.Start(TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(1));
        var beforeResume = clock.Position;

        // Resume while running does not reset elapsed time.
        clock.Resume();
        Assert.True(clock.IsRunning);
        Assert.Equal(beforeResume, clock.Position);

        clock.Pause();
        time.Advance(TimeSpan.FromSeconds(15));
        clock.Resume();

        Assert.True(clock.IsRunning);
        Assert.False(clock.IsPaused);
        Assert.Equal(TimeSpan.FromSeconds(3), clock.Position);

        time.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(TimeSpan.FromSeconds(7), clock.Position);
    }

    [Fact]
    public void Seek_RepositionsInRunningPausedAndIdleStates()
    {
        var time = new FakeTimeProvider();
        var clock = CreateClock(time);

        // Idle.
        clock.Seek(TimeSpan.FromSeconds(12));
        Assert.False(clock.IsRunning);
        Assert.False(clock.IsPaused);
        Assert.Equal(TimeSpan.FromSeconds(12), clock.Position);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(12), clock.Position);

        // Running.
        clock.Start(TimeSpan.Zero);
        time.Advance(TimeSpan.FromSeconds(1));
        clock.Seek(TimeSpan.FromSeconds(30));
        Assert.True(clock.IsRunning);
        Assert.False(clock.IsPaused);
        Assert.Equal(TimeSpan.FromSeconds(30), clock.Position);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(32), clock.Position);

        // Paused.
        clock.Pause();
        clock.Seek(TimeSpan.FromSeconds(7));
        Assert.False(clock.IsRunning);
        Assert.True(clock.IsPaused);
        Assert.Equal(TimeSpan.FromSeconds(7), clock.Position);
        time.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(TimeSpan.FromSeconds(7), clock.Position);
    }

    [Fact]
    public void Stop_ResetsToZeroAndIdle_AndIsIdempotent()
    {
        var time = new FakeTimeProvider();
        var clock = CreateClock(time);

        clock.Start(TimeSpan.FromSeconds(10));
        time.Advance(TimeSpan.FromSeconds(4));
        clock.Stop();

        Assert.Equal(TimeSpan.Zero, clock.Position);
        Assert.False(clock.IsRunning);
        Assert.False(clock.IsPaused);

        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.Zero, clock.Position);

        // Second stop is a no-op.
        clock.Stop();
        Assert.Equal(TimeSpan.Zero, clock.Position);
        Assert.False(clock.IsRunning);
        Assert.False(clock.IsPaused);
    }
}

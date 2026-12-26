// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Media;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

public sealed class LoopRangePolicyTests
{
    [Fact]
    public void LoopRange_ValidatesAndComputesDurationAndContains()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoopRange(TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoopRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoopRange(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2)));

        Gen.Select(Gen.Int[0, 10000], Gen.Int[1, 10000])
            .Sample((startMs, lenMs) =>
            {
                var start = TimeSpan.FromMilliseconds(startMs);
                var end = TimeSpan.FromMilliseconds(startMs + lenMs);
                var range = new LoopRange(start, end);

                Assert.Equal(TimeSpan.FromMilliseconds(lenMs), range.Duration);
                Assert.True(range.Contains(start));
                Assert.False(range.Contains(end));
                if (lenMs > 1)
                    Assert.True(range.Contains(TimeSpan.FromMilliseconds(startMs + lenMs / 2)));
            });
    }

    [Fact]
    public void Resolve_HandlesClearOpenEndedBoundedAndErrors()
    {
        var duration = TimeSpan.FromSeconds(10);

        var cleared = LoopRangePolicy.Resolve(null, null, duration);
        Assert.True(cleared.IsSuccess);
        Assert.Null(cleared.Range);

        var openStart = LoopRangePolicy.Resolve(null, TimeSpan.FromSeconds(4), duration);
        Assert.True(openStart.IsSuccess);
        Assert.Equal(new LoopRange(TimeSpan.Zero, TimeSpan.FromSeconds(4)), openStart.Range);

        var openEnd = LoopRangePolicy.Resolve(TimeSpan.FromSeconds(3), null, duration);
        Assert.True(openEnd.IsSuccess);
        Assert.Equal(new LoopRange(TimeSpan.FromSeconds(3), duration), openEnd.Range);

        Assert.False(LoopRangePolicy.Resolve(TimeSpan.FromSeconds(3), null, TimeSpan.Zero).IsSuccess);
        Assert.False(LoopRangePolicy.Resolve(TimeSpan.FromSeconds(10), null, duration).IsSuccess);
        Assert.False(LoopRangePolicy.Resolve(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(12), duration).IsSuccess);
        Assert.False(LoopRangePolicy.Resolve(null, TimeSpan.FromSeconds(12), duration).IsSuccess);
        Assert.False(LoopRangePolicy.Resolve(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20), duration).IsSuccess);
        Assert.True(LoopRangePolicy.Resolve(TimeSpan.FromSeconds(2), duration, duration).IsSuccess);

        Assert.Throws<ArgumentOutOfRangeException>(() => LoopRangePolicy.Resolve(TimeSpan.FromSeconds(-1), null, duration));
        Assert.Throws<ArgumentOutOfRangeException>(() => LoopRangePolicy.Resolve(null, TimeSpan.Zero, duration));
        Assert.Throws<ArgumentOutOfRangeException>(() => LoopRangePolicy.Resolve(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(4), duration));
    }

    [Fact]
    public void TriggerPredicates_RespectStateBoundsAndInFlightGuard()
    {
        var ab = new LoopRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));

        Assert.True(LoopRangePolicy.ShouldSeekToStartOnSet(ab, PlaybackState.Playing, TimeSpan.FromSeconds(1)));
        Assert.True(LoopRangePolicy.ShouldSeekToStartOnSet(ab, PlaybackState.Paused, TimeSpan.FromSeconds(5)));
        Assert.False(LoopRangePolicy.ShouldSeekToStartOnSet(ab, PlaybackState.Playing, TimeSpan.FromSeconds(3)));
        Assert.False(LoopRangePolicy.ShouldSeekToStartOnSet(ab, PlaybackState.Idle, TimeSpan.FromSeconds(0)));
        Assert.False(LoopRangePolicy.ShouldSeekToStartOnSet(null, PlaybackState.Playing, TimeSpan.FromSeconds(0)));

        Assert.True(LoopRangePolicy.ShouldLoopOnTick(ab, PlaybackState.Playing, TimeSpan.FromSeconds(5), seekInFlight: false));
        Assert.True(LoopRangePolicy.ShouldLoopOnTick(ab, PlaybackState.Playing, TimeSpan.FromSeconds(6), seekInFlight: false));
        Assert.False(LoopRangePolicy.ShouldLoopOnTick(ab, PlaybackState.Playing, TimeSpan.FromSeconds(4.9), seekInFlight: false));
        Assert.False(LoopRangePolicy.ShouldLoopOnTick(ab, PlaybackState.Playing, TimeSpan.FromSeconds(5.5), seekInFlight: true));
        Assert.False(LoopRangePolicy.ShouldLoopOnTick(ab, PlaybackState.Paused, TimeSpan.FromSeconds(5.5), seekInFlight: false));
        Assert.False(LoopRangePolicy.ShouldLoopOnTick(null, PlaybackState.Playing, TimeSpan.FromSeconds(5.5), seekInFlight: false));
    }
}

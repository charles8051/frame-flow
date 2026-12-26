// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Encoding.Core;
using FrameFlow.Media;

namespace FrameFlow.Encoding.Tests;

public sealed class StreamCopyRemuxTests
{
    private const long NoPts = long.MinValue;

    [Fact]
    public void RescaleTimestamp_IdentityAndNoPtsAndLargeValues()
    {
        Assert.Equal(NoPts, RemuxTimestampRebaser.RescaleTimestamp(NoPts, 1, 90000, 1, 1000, NoPts));
        Assert.Equal(12345L, RemuxTimestampRebaser.RescaleTimestamp(12345L, 1, 90000, 1, 90000, NoPts));
        Assert.Equal(90L, RemuxTimestampRebaser.RescaleTimestamp(1L, 1, 1000, 1, 90000, NoPts));

        // Large 64-bit timestamps must not overflow intermediate multiplication.
        var large = 10_000_000_000L;
        Assert.Equal(large, RemuxTimestampRebaser.RescaleTimestamp(large, 1, 90000, 1, 90000, NoPts));

        Gen.Int[0, 1_000_000].Sample(ts =>
        {
            Assert.Equal(ts, RemuxTimestampRebaser.RescaleTimestamp(ts, 1, 90000, 1, 90000, NoPts));
        });
    }

    [Fact]
    public void RebasePacket_EnforcesMonotonicDts_PtsGeDts_AndOriginRebasing()
    {
        var state = new RemuxStreamState(null);
        var origin = TimeSpan.FromSeconds(5);

        (state, var p0) = RemuxTimestampRebaser.RebasePacket(
            state,
            pts: TimeSpan.FromSeconds(5),
            hasPts: true,
            dts: TimeSpan.FromSeconds(5),
            hasDts: true,
            duration: TimeSpan.FromMilliseconds(40),
            origin: origin,
            dstNum: 1,
            dstDen: 90000,
            noPtsValue: NoPts
        );
        Assert.Equal(0, p0.Pts);
        Assert.Equal(0, p0.Dts);
        Assert.Equal(3600, p0.Duration);

        // Duplicate / backward input DTS and PTS < DTS must be normalized cleanly.
        (state, var p1) = RemuxTimestampRebaser.RebasePacket(
            state,
            pts: TimeSpan.FromSeconds(4.9),
            hasPts: true,
            dts: TimeSpan.FromSeconds(5),
            hasDts: true,
            duration: TimeSpan.Zero,
            origin: origin,
            dstNum: 1,
            dstDen: 90000,
            noPtsValue: NoPts
        );
        Assert.True(p1.Dts > p0.Dts);
        Assert.True(p1.Pts >= p1.Dts);
        Assert.Equal(0, p1.Duration);

        // Missing timestamps advance by the previous packet's duration (3600 ticks) once started.
        (_, var p2) = RemuxTimestampRebaser.RebasePacket(
            state,
            pts: TimeSpan.Zero,
            hasPts: false,
            dts: TimeSpan.Zero,
            hasDts: false,
            duration: TimeSpan.FromMilliseconds(10),
            origin: origin,
            dstNum: 1,
            dstDen: 90000,
            noPtsValue: NoPts
        );
        Assert.Equal(p1.Dts + 3600, p2.Dts);
        Assert.Equal(p2.Dts, p2.Pts);
    }

    [Fact]
    public void RebasePacket_Property_MonotonicDtsAndPtsGeDts()
    {
        Gen.Int[-500, 5000].Array[1, 30].Sample(dtsOffsets =>
        {
            var state = new RemuxStreamState(null);
            long? prevDts = null;
            var origin = TimeSpan.FromSeconds(1);

            foreach (var ms in dtsOffsets)
            {
                var dts = TimeSpan.FromMilliseconds(1000 + ms);
                var pts = dts + TimeSpan.FromMilliseconds((ms % 3 - 1) * 10);
                (state, var outTs) = RemuxTimestampRebaser.RebasePacket(
                    state,
                    pts,
                    hasPts: true,
                    dts,
                    hasDts: true,
                    duration: TimeSpan.FromMilliseconds(20),
                    origin: origin,
                    dstNum: 1,
                    dstDen: 1000,
                    noPtsValue: NoPts
                );
                if (prevDts is { } prev)
                    Assert.True(outTs.Dts > prev);
                Assert.True(outTs.Pts >= outTs.Dts);
                prevDts = outTs.Dts;
            }
        });
    }

    [Fact]
    public void TrimWindowFilter_WaitsForVideoKeyframe_DropsPreOrigin_AndStopsAtEnd()
    {
        var state = new TrimWindowState(Started: false, Origin: null);
        var start = TimeSpan.FromSeconds(2);
        var end = TimeSpan.FromSeconds(5);

        // Audio before first video keyframe is skipped.
        (state, var a0) = TrimWindowFilter.Decide(state, start, end, true, false, true, TimeSpan.FromSeconds(1.8), true);
        Assert.Equal(TrimWindowAction.Skip, a0);
        Assert.False(state.Started);

        // Non-keyframe video before first keyframe is skipped.
        (state, var v0) = TrimWindowFilter.Decide(state, start, end, true, true, false, TimeSpan.FromSeconds(1.9), true);
        Assert.Equal(TrimWindowAction.Skip, v0);
        Assert.False(state.Started);

        // Keyframe strictly before requested start is also skipped.
        (state, var vEarlyKey) = TrimWindowFilter.Decide(state, start, end, true, true, true, TimeSpan.FromSeconds(1.95), true);
        Assert.Equal(TrimWindowAction.Skip, vEarlyKey);
        Assert.False(state.Started);

        // Untimestamped keyframe cannot establish start bound and must be skipped.
        (state, var vNoTsKey) = TrimWindowFilter.Decide(state, start, end, true, true, true, TimeSpan.Zero, false);
        Assert.Equal(TrimWindowAction.Skip, vNoTsKey);
        Assert.False(state.Started);

        // First video keyframe at or after start latches origin.
        (state, var v1) = TrimWindowFilter.Decide(state, start, end, true, true, true, TimeSpan.FromSeconds(2.0), true);
        Assert.Equal(TrimWindowAction.Write, v1);
        Assert.True(state.Started);
        Assert.Equal(TimeSpan.FromSeconds(2.0), state.Origin);

        // Audio preceding latched origin is skipped.
        (state, var a1) = TrimWindowFilter.Decide(state, start, end, true, false, true, TimeSpan.FromSeconds(1.95), true);
        Assert.Equal(TrimWindowAction.Skip, a1);

        // Audio inside [origin, end) is written.
        (state, var a2) = TrimWindowFilter.Decide(state, start, end, true, false, true, TimeSpan.FromSeconds(2.5), true);
        Assert.Equal(TrimWindowAction.Write, a2);

        // Packet at or past end yields PastEnd.
        (_, var vEnd) = TrimWindowFilter.Decide(state, start, end, true, true, true, TimeSpan.FromSeconds(5.0), true);
        Assert.Equal(TrimWindowAction.PastEnd, vEnd);

        // Audio-only stream starts on first packet.
        var audioOnly = new TrimWindowState(Started: false, Origin: null);
        (audioOnly, var ao0) = TrimWindowFilter.Decide(audioOnly, null, null, false, false, false, TimeSpan.FromMilliseconds(500), true);
        Assert.Equal(TrimWindowAction.Write, ao0);
        Assert.Equal(TimeSpan.FromMilliseconds(500), audioOnly.Origin);
    }

    [Fact]
    public async Task RemuxAsync_ValidatesArguments()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Muxer.RemuxAsync(" ", "out.mp4"));
        await Assert.ThrowsAsync<ArgumentException>(() => Muxer.RemuxAsync("in.mp4", ""));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Muxer.RemuxAsync("in.mp4", "out.mp4", start: TimeSpan.FromSeconds(-1)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Muxer.RemuxAsync("in.mp4", "out.mp4", end: TimeSpan.Zero));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            Muxer.RemuxAsync("in.mp4", "out.mp4", start: TimeSpan.FromSeconds(3), end: TimeSpan.FromSeconds(2)));
    }
}

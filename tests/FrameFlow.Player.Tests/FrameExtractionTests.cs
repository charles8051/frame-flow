// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Player.Core;

namespace FrameFlow.Player.Tests;

public sealed class FrameExtractionTests
{
    private static CpuVideoFrame MakeFrame() =>
        CpuVideoFrame.Create(
            PixelFormat.Bgra32,
            4,
            4,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(33),
            TimelineId.Next(),
            0,
            static (_, _) => { }
        );

    [Fact]
    public void Sizing_ResolvesExactWidthOnlyHeightOnlyAndNeither()
    {
        Assert.Equal((640, 360), FrameExtractionSizing.Resolve(1280, 720, 640, 360));
        Assert.Equal((640, 360), FrameExtractionSizing.Resolve(1280, 720, 640, null));
        Assert.Equal((640, 360), FrameExtractionSizing.Resolve(1280, 720, null, 360));
        Assert.Equal((1280, 720), FrameExtractionSizing.Resolve(1280, 720, null, null));

        Gen.Select(Gen.Int[16, 4096], Gen.Int[16, 4096], Gen.Int[1, 1024])
            .Sample((srcW, srcH, targetW) =>
            {
                var (w, h) = FrameExtractionSizing.Resolve(srcW, srcH, targetW, null);
                Assert.Equal(targetW, w);
                Assert.True(h >= 1);
            });
    }

    [Fact]
    public void Planner_SortsMergesNearbyGroupsAndPreservesOriginalIndices()
    {
        Assert.Empty(FrameExtractionPlanner.PlanGroups([], TimeSpan.FromSeconds(2)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FrameExtractionPlanner.PlanGroups([TimeSpan.FromMilliseconds(-1)], TimeSpan.FromSeconds(2)));

        TimeSpan[] input =
        [
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(1.5),
            TimeSpan.FromSeconds(0.5),
            TimeSpan.FromSeconds(10.5),
            TimeSpan.FromSeconds(5.0),
        ];

        var groups = FrameExtractionPlanner.PlanGroups(input, TimeSpan.FromSeconds(2));
        Assert.Equal(3, groups.Count);
        Assert.Equal(TimeSpan.FromSeconds(0.5), groups[0].RangeStart);
        Assert.Equal([2, 1], groups[0].Targets.Select(t => t.OriginalIndex));
        Assert.Equal(TimeSpan.FromSeconds(5.0), groups[1].RangeStart);
        Assert.Equal([4], groups[1].Targets.Select(t => t.OriginalIndex));
        Assert.Equal(TimeSpan.FromSeconds(10.0), groups[2].RangeStart);
        Assert.Equal([0, 3], groups[2].Targets.Select(t => t.OriginalIndex));

        var singleGroup = FrameExtractionPlanner.PlanGroups(input, TimeSpan.MaxValue);
        Assert.Single(singleGroup);
        Assert.Equal(5, singleGroup[0].Targets.Count);

        Gen.Int[0, 10000].Array[1, 20].Sample(msValues =>
        {
            var timestamps = msValues.Select(ms => TimeSpan.FromMilliseconds(ms)).ToArray();
            var planned = FrameExtractionPlanner.PlanGroups(timestamps, TimeSpan.FromSeconds(2));
            var allIndices = planned.SelectMany(g => g.Targets.Select(t => t.OriginalIndex)).Order().ToArray();
            Assert.Equal(Enumerable.Range(0, timestamps.Length), allIndices);
            foreach (var g in planned)
                Assert.Equal(g.Targets[0].Timestamp, g.RangeStart);
        });
    }

    [Fact]
    public void CaptureState_MatchesContiguousTargetsAndStopsOnLast()
    {
        ExtractionTarget[] targets =
        [
            new(0, TimeSpan.FromMilliseconds(100)),
            new(1, TimeSpan.FromMilliseconds(150)),
            new(2, TimeSpan.FromMilliseconds(500)),
        ];
        var state = new FrameCaptureState(targets, 0);

        (state, var s0, var c0, var done0) = state.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(0, c0);
        Assert.False(done0);

        // One frame at 200 ms satisfies both 100 ms and 150 ms targets.
        (state, var s1, var c1, var done1) = state.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(0, s1);
        Assert.Equal(2, c1);
        Assert.False(done1);

        (_, var s2, var c2, var done2) = state.Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(2, s2);
        Assert.Equal(1, c2);
        Assert.True(done2);
    }

    [Fact]
    public void Options_Validate_RejectsInvalidSettings()
    {
        new FrameExtractionOptions().Validate();
        new FrameExtractionOptions { Width = 320, Format = PixelFormat.Rgba32, KeyframesOnly = true }.Validate();

        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameExtractionOptions { Width = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameExtractionOptions { Height = -5 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameExtractionOptions { DecoderThreads = -1 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameExtractionOptions { ColorMatrix = (ColorMatrix)99 }.Validate());
        Assert.Throws<NotSupportedException>(() => new FrameExtractionOptions { Format = PixelFormat.Yuv420P }.Validate());
        Assert.Throws<NotSupportedException>(() => new FrameExtractionOptions { Format = PixelFormat.P010 }.Validate());
    }

    [Fact]
    public void ExtractedFrames_Dispose_IsIdempotent_AndAddRefOutlivesBatch()
    {
        var f0 = MakeFrame();
        var f1 = MakeFrame();
        var retained = (CpuVideoFrame)f0.AddRef();

        var batch = new ExtractedFrames([f0, null, f1], [TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)]);
        Assert.False(batch.Frames is CpuVideoFrame?[]);
        Assert.False(batch.RequestedTimestamps is TimeSpan[]);
        batch.Dispose();
        batch.Dispose(); // idempotent

        Assert.NotNull(retained.AsCpu());
        Assert.Null(f1.AsCpu());

        retained.Dispose();
        Assert.Null(f0.AsCpu());
    }

    [Fact]
    public async Task ExtractThumbnailsAsync_EmptyReturnsImmediately_NegativeThrows()
    {
        var source = new MediaSource { DisplayName = "unused" };
        using var empty = await FrameFlowPass.ExtractThumbnailsAsync(source, []);
        Assert.Equal(0, empty.Count);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            FrameFlowPass.ExtractFrameAsync(source, TimeSpan.FromSeconds(-1)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            FrameFlowPass.ExtractThumbnailsAsync(source, [TimeSpan.FromSeconds(-1)]));
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task ExtractFrameAsync_AndThumbnails_DecodeRealCorpusFile()
    {
        var path = TestEnvironment.GetCorpusFile(PassDecodeDiscardTests.Clip);
        Assert.NotNull(path);

        using var single = await FrameFlowPass.ExtractFrameAsync(
            path!,
            TimeSpan.FromSeconds(1.0),
            new FrameExtractionOptions { Width = 160, Format = PixelFormat.Rgba32 }
        );
        Assert.NotNull(single);
        Assert.Equal(160, single!.Width);
        Assert.Equal(PixelFormat.Rgba32, single.Format);
        Assert.True(single.Pts >= TimeSpan.FromSeconds(1.0));

        using var strip = await FrameFlowPass.ExtractThumbnailsAsync(
            path!,
            [TimeSpan.FromSeconds(2.0), TimeSpan.FromSeconds(10.0), TimeSpan.FromSeconds(0.5)]
        );
        Assert.Equal(3, strip.Count);
        Assert.NotNull(strip[0]);
        Assert.Null(strip[1]); // past EOF
        Assert.NotNull(strip[2]);
        Assert.True(strip[0]!.Pts >= strip[2]!.Pts);
    }
}

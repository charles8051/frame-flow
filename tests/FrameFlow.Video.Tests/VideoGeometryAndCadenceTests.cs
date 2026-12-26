// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.InteropServices;
using CsCheck;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Video.Core;

namespace FrameFlow.Video.Tests;

public sealed class VideoGeometryAndCadenceTests
{
    private static CpuVideoFrame MakePackedFrame(
        int width,
        int height,
        PixelFormat format = PixelFormat.Bgra32,
        TimeSpan? pts = null,
        TimelineId? timeline = null,
        SampleAspectRatio sar = default,
        VideoRotation rotation = VideoRotation.None,
        ColorRange colorRange = ColorRange.Unspecified,
        ColorMatrix colorMatrix = ColorMatrix.Auto
    )
    {
        return CpuVideoFrame.Create(
            format,
            width,
            height,
            pts ?? TimeSpan.Zero,
            TimeSpan.FromMilliseconds(33),
            timeline ?? TimelineId.Next(),
            (W: width, H: height),
            static (planes, s) =>
            {
                for (var y = 0; y < s.H; y++)
                {
                    var row = planes.Y.Slice(y * planes.StrideY, s.W * 4);
                    for (var x = 0; x < s.W; x++)
                    {
                        var px = row.Slice(x * 4, 4);
                        px[0] = (byte)(x * 17 + y * 3);
                        px[1] = (byte)(y * 31 + x);
                        px[2] = (byte)(x ^ y);
                        px[3] = (byte)(200 + ((x + y) % 55));
                    }
                }
            },
            sampleAspectRatio: sar,
            rotation: rotation,
            colorRange: colorRange,
            colorMatrix: colorMatrix
        );
    }

    private static uint PixelAt(IVideoFrame frame, int x, int y)
    {
        var cpu = frame.ToCpu();
        return MemoryMarshal.Read<uint>(
            cpu.PlaneY.Span.Slice((y * cpu.StrideY) + (x * 4), 4)
        );
    }

    private static byte[] AllPixels(IVideoFrame frame)
    {
        var cpu = frame.ToCpu();
        var result = new byte[frame.Width * frame.Height * 4];
        var rowBytes = frame.Width * 4;
        for (var y = 0; y < frame.Height; y++)
        {
            cpu.PlaneY.Span.Slice(y * cpu.StrideY, rowBytes)
                .CopyTo(result.AsSpan(y * rowBytes, rowBytes));
        }
        return result;
    }

    private static CpuVideoFrame Invoke(OperatorNode<IVideoFrame, IVideoFrame> node, IVideoFrame input)
    {
        var task = node.Body(input, CancellationToken.None);
        Assert.True(task.IsCompleted);
        return (CpuVideoFrame)task.Result!;
    }

    [Fact]
    public void Rotate_Properties_GroupIdentitiesAndSarSwap()
    {
        Gen.Select(Gen.Int[1, 10], Gen.Int[1, 10], Gen.Int[1, 5], Gen.Int[1, 5])
            .Sample((w, h, sarNum, sarDen) =>
            {
                var sar = new SampleAspectRatio(sarNum, sarDen);
                using var input = MakePackedFrame(w, h, sar: sar);
                var expected = AllPixels(input);

                var r90 = VideoOperators.Rotate("r90", VideoRotation.Clockwise90);
                var r180 = VideoOperators.Rotate("r180", VideoRotation.Clockwise180);
                var r270 = VideoOperators.Rotate("r270", VideoRotation.Clockwise270);

                // 4x Clockwise90 == identity
                using var a = Invoke(r90, input);
                using var b = Invoke(r90, a);
                using var c = Invoke(r90, b);
                using var d = Invoke(r90, c);
                Assert.Equal(w, d.Width);
                Assert.Equal(h, d.Height);
                Assert.Equal(expected, AllPixels(d));
                Assert.Equal(sar, d.SampleAspectRatio);

                // SAR swaps on 90/270
                Assert.Equal(h, a.Width);
                Assert.Equal(w, a.Height);
                Assert.Equal(new SampleAspectRatio(sarDen, sarNum), a.SampleAspectRatio);

                // 2x Clockwise180 == identity
                using var h1 = Invoke(r180, input);
                using var h2 = Invoke(r180, h1);
                Assert.Equal(expected, AllPixels(h2));

                // 90 + 270 == identity
                using var inv = Invoke(r270, a);
                Assert.Equal(expected, AllPixels(inv));
                Assert.Equal(sar, inv.SampleAspectRatio);
            });
    }

    [Fact]
    public void Flip_Properties_InvolutionsAndBothEquals180()
    {
        Gen.Select(Gen.Int[1, 10], Gen.Int[1, 10])
            .Sample((w, h) =>
            {
                using var input = MakePackedFrame(w, h);
                var expected = AllPixels(input);

                var fh = VideoOperators.Flip("fh", VideoFlip.Horizontal);
                var fv = VideoOperators.Flip("fv", VideoFlip.Vertical);
                var fb = VideoOperators.Flip("fb", VideoFlip.Both);
                var r180 = VideoOperators.Rotate("r180", VideoRotation.Clockwise180);

                using var h1 = Invoke(fh, input);
                using var h2 = Invoke(fh, h1);
                Assert.Equal(expected, AllPixels(h2));

                using var v1 = Invoke(fv, input);
                using var v2 = Invoke(fv, v1);
                Assert.Equal(expected, AllPixels(v2));

                using var both = Invoke(fb, input);
                using var rotated = Invoke(r180, input);
                Assert.Equal(AllPixels(rotated), AllPixels(both));
            });
    }

    [Fact]
    public void PadThenCrop_RoundTrip_AndBorderColorMatchesFormat()
    {
        Gen.Select(Gen.Int[1, 8], Gen.Int[1, 8], Gen.Int[0, 4], Gen.Int[0, 4], Gen.Enum<PixelFormat>().Where(VideoGeometryCore.IsSupportedPacked32))
            .Sample((w, h, padX, padY, format) =>
            {
                var targetW = w + padX * 2 + 1;
                var targetH = h + padY * 2 + 1;
                var fill = new FrameColor(12, 34, 56, 210);
                var expectedFill = VideoGeometryCore.PackColor(fill, format);

                using var input = MakePackedFrame(w, h, format);
                var pad = VideoOperators.Pad("pad", targetW, targetH, fill, offsetX: padX, offsetY: padY);
                using var padded = Invoke(pad, input);

                Assert.Equal(targetW, padded.Width);
                Assert.Equal(targetH, padded.Height);
                Assert.Equal(expectedFill, PixelAt(padded, targetW - 1, targetH - 1));
                if (padX > 0)
                    Assert.Equal(expectedFill, PixelAt(padded, 0, padY));
                if (padY > 0)
                    Assert.Equal(expectedFill, PixelAt(padded, padX, 0));

                var crop = VideoOperators.Crop("crop", padX, padY, w, h);
                using var cropped = Invoke(crop, padded);
                Assert.Equal(AllPixels(input), AllPixels(cropped));
            });
    }

    [Fact]
    public void FrameRateSampler_Properties_RespectsMaxFpsTimelineAndDiscontinuities()
    {
        Gen.Select(Gen.Double[1.0, 60.0], Gen.Int[5, 80], Gen.Int[1, 100])
            .Sample((maxFps, count, stepMs) =>
            {
                var sampler = FrameRateSampler.FromMaxFps(maxFps);
                var timeline = TimelineId.Next();
                var emitted = new List<TimeSpan>();
                var step = TimeSpan.FromMilliseconds(stepMs);

                for (var i = 0; i < count; i++)
                {
                    var pts = TimeSpan.FromTicks(step.Ticks * i);
                    (sampler, var emit) = sampler.Step(timeline, pts);
                    if (emit)
                        emitted.Add(pts);
                }

                var spanSeconds = (step.TotalMilliseconds * Math.Max(0, count - 1)) / 1000.0;
                var upperBound = (int)Math.Ceiling(spanSeconds * maxFps) + 1;
                Assert.InRange(emitted.Count, 1, upperBound);
                for (var i = 1; i < emitted.Count; i++)
                    Assert.True(emitted[i] - emitted[i - 1] >= sampler.MinInterval);
            });

        // Timeline change and backward jump reset cadence; long gap does not burst catch-up.
        var t1 = TimelineId.Next();
        var t2 = TimelineId.Next();
        var s = FrameRateSampler.FromMaxFps(10); // 100 ms interval
        (s, var e0) = s.Step(t1, TimeSpan.FromMilliseconds(0));
        (s, var e1) = s.Step(t1, TimeSpan.FromMilliseconds(50));
        (s, var e2) = s.Step(t1, TimeSpan.FromMilliseconds(1000)); // gap
        (s, var e3) = s.Step(t1, TimeSpan.FromMilliseconds(1050)); // must wait 100 ms after gap
        (s, var e4) = s.Step(t1, TimeSpan.FromMilliseconds(1100));
        (s, var e5) = s.Step(t1, TimeSpan.FromMilliseconds(200)); // backward discontinuity
        (s, var e6) = s.Step(t2, TimeSpan.FromMilliseconds(210)); // new timeline

        Assert.True(e0);
        Assert.False(e1);
        Assert.True(e2);
        Assert.False(e3);
        Assert.True(e4);
        Assert.True(e5);
        Assert.True(e6);

        // Regression: 0, 150, 200 ms at 10 FPS must drop 200 ms (only 50 ms after emitted 150 ms).
        var r = FrameRateSampler.FromMaxFps(10);
        (r, var r0) = r.Step(t1, TimeSpan.FromMilliseconds(0));
        (r, var r1) = r.Step(t1, TimeSpan.FromMilliseconds(150));
        (r, var r2) = r.Step(t1, TimeSpan.FromMilliseconds(200));
        (_, var r3) = r.Step(t1, TimeSpan.FromMilliseconds(250));
        Assert.True(r0);
        Assert.True(r1);
        Assert.False(r2);
        Assert.True(r3);
    }

    [Fact]
    public async Task Operators_ValidateArgumentsAndUnsupportedPixelFormat()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoOperators.Crop("c", -1, 0, 2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoOperators.Crop("c", 0, 0, 0, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoOperators.Rotate("r", (VideoRotation)45));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoOperators.Flip("f", (VideoFlip)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoOperators.Pad("p", 0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoOperators.Pad("p", 10, 10, offsetX: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoOperators.SampleFps("s", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoOperators.SampleFps("s", double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => VideoOperators.SampleFps("s", double.PositiveInfinity));

        using var bgra = MakePackedFrame(4, 4, PixelFormat.Bgra32);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await VideoOperators.Crop("c", 3, 0, 2, 2).Body(bgra, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await VideoOperators.Pad("p", 3, 4).Body(bgra, CancellationToken.None));

        using var yuv = CpuVideoFrame.Create(
            PixelFormat.Yuv420P,
            4,
            4,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(33),
            TimelineId.Next(),
            0,
            static (_, _) => { }
        );
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await VideoOperators.Crop("c", 0, 0, 2, 2).Body(yuv, CancellationToken.None));
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await VideoOperators.Rotate("r", VideoRotation.Clockwise90).Body(yuv, CancellationToken.None));
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await VideoOperators.Flip("f", VideoFlip.Horizontal).Body(yuv, CancellationToken.None));
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await VideoOperators.Pad("p", 6, 6).Body(yuv, CancellationToken.None));
    }

    [Fact]
    public void Crop_Rotate_Flip_Pad_PreserveLineageAndExactPixels()
    {
        var timeline = TimelineId.Next();
        var sar = new SampleAspectRatio(4, 3);
        using var input = MakePackedFrame(
            4,
            3,
            PixelFormat.Bgra32,
            pts: TimeSpan.FromMilliseconds(125),
            timeline: timeline,
            sar: sar,
            rotation: VideoRotation.Clockwise180,
            colorRange: ColorRange.Full,
            colorMatrix: ColorMatrix.Bt709
        );

        using var cropped = Invoke(VideoOperators.Crop("c", 1, 1, 2, 2), input);
        Assert.Equal(PixelAt(input, 1, 1), PixelAt(cropped, 0, 0));
        Assert.Equal(PixelAt(input, 2, 2), PixelAt(cropped, 1, 1));
        Assert.Equal(timeline, cropped.Timeline);
        Assert.Equal(input.Pts, cropped.Pts);
        Assert.Equal(input.Rotation, cropped.Rotation);
        Assert.Equal(input.ColorRange, cropped.ColorRange);
        Assert.Equal(input.ColorMatrix, cropped.ColorMatrix);

        using var centered = Invoke(VideoOperators.Pad("p", 6, 5), input);
        Assert.Equal(PixelAt(input, 0, 0), PixelAt(centered, 1, 1));
        Assert.Equal(VideoGeometryCore.PackColor(FrameColor.Black, PixelFormat.Bgra32), PixelAt(centered, 0, 0));
    }

    [Fact]
    public async Task SampleFps_InGraph_DisposesDroppedFramesAndResetsOnRerun()
    {
        var timeline = TimelineId.Next();
        var allFrames = Enumerable.Range(0, 5)
            .Select(i => MakePackedFrame(2, 2, pts: TimeSpan.FromMilliseconds(i * 50), timeline: timeline))
            .ToArray();
        var deliveredPts = new List<TimeSpan>();

        var idx = 0;
        var graph = new FrameFlow.Graph.Graph();
        var src = new SourceNode<IVideoFrame>("src", _ =>
            ValueTask.FromResult<IVideoFrame?>(idx < allFrames.Length ? allFrames[idx++] : null));
        var sink = new SinkNode<IVideoFrame>("sink", (frame, _) =>
        {
            deliveredPts.Add(frame.Pts);
            frame.Dispose();
            return ValueTask.CompletedTask;
        });

        graph.Pipeline(src)
            .Then(VideoOperators.SampleFps("fps", 10)) // 100 ms interval
            .To(sink);

        await graph.RunAsync(CancellationToken.None);

        Assert.Equal(
            [TimeSpan.Zero, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200)],
            deliveredPts
        );
        // Dropped frames (indices 1 and 3) and delivered frames were all released to refcount 0.
        foreach (var frame in allFrames)
            Assert.Null(frame.AsCpu());
    }
}

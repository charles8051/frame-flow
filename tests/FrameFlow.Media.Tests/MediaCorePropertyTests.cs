using CsCheck;
using FrameFlow.Media;
using FrameFlow.Media.Core;
using FrameFlow.Media.Diagnostics;
using Xunit;

namespace FrameFlow.Media.Tests;

public sealed class MediaCorePropertyTests
{
    [Fact]
    public void ExactBucketSizing_CoversRequestAndIsExactAtOrAboveThreshold()
    {
        var genElemSize = Gen.OneOf(Gen.Const(1), Gen.Const(2), Gen.Const(4));
        var genLen = Gen.OneOf(
            Gen.Int[0, 128 * 1024],
            Gen.Int[0, 16 * 1024],
            Gen.Const(3_110_400),  // 1080p NV12
            Gen.Const(35_389_440)  // 4K DCI BGRA
        );

        Gen.Select(genLen, genElemSize).Sample((len, elemSize) =>
        {
            int bucket = ExactBucketSizing.BucketLengthFor(len, elemSize);
            Assert.True(bucket >= len);
            Assert.Equal(bucket, ExactBucketSizing.BucketLengthFor(bucket, elemSize));
            if (len == 0)
                Assert.Equal(0, bucket);
            else if ((long)len * elemSize >= ExactBucketSizing.ExactThresholdBytes)
                Assert.Equal(len, bucket);
        });
    }

    [Fact]
    public void ExactBucketSizing_IsIdempotentForAllSubThresholdLengths()
    {
        // Regression for CsCheck seed "0FCfb3heUcv8": (4107, 4) previously rounded to 4352,
        // which then rounded again to 4608 and caused ExactBucketArrayPool.Return to drop it.
        int reg = ExactBucketSizing.BucketLengthFor(4107, 4);
        Assert.True(reg >= 4107);
        Assert.Equal(reg, ExactBucketSizing.BucketLengthFor(reg, 4));

        int[] elemSizes = [1, 2, 3, 4];
        foreach (int elemSize in elemSizes)
        {
            int limit = ExactBucketSizing.ExactThresholdBytes / elemSize + 16;
            for (int len = 0; len <= limit; len++)
            {
                int bucket = ExactBucketSizing.BucketLengthFor(len, elemSize);
                Assert.True(bucket >= len);
                Assert.Equal(bucket, ExactBucketSizing.BucketLengthFor(bucket, elemSize));
            }
        }
    }

    [Fact]
    public void ExactBucketArrayPool_ReturnsExactVideoSizesAndEnforcesBounds()
    {
        var pool = new ExactBucketArrayPool<byte>(maxArraysPerBucket: 2, maxBuckets: 3, maxRetainedBytes: 128 * 1024 * 1024);

        // 1080p NV12, 4K DCI BGRA, 8K NV12 must all be exact length (0% power-of-2 waste).
        int[] videoSizes = [3_110_400, 35_389_440, 49_766_400];
        foreach (var size in videoSizes)
        {
            var rented = pool.Rent(size);
            Assert.Equal(size, rented.Length);
            pool.Return(rented);
            var reused = pool.Rent(size);
            Assert.Same(rented, reused);
            pool.Return(reused);
        }

        // Foreign non-canonical array length is safely ignored.
        var foreign = new byte[1234];
        pool.Return(foreign);
        Assert.Equal(3, pool.BucketCount);

        // Trim drops retained bytes to zero immediately.
        pool.Trim();
        Assert.Equal(0, pool.RetainedBytes);

        // Eviction caps retained distinct buckets when exceeding maxBuckets.
        var extra = pool.Rent(12_441_600);
        pool.Return(extra);
        Assert.True(pool.BucketCount <= 3);
    }

    [Fact]
    public void DisplaySize_ScaledSampleAspectRatio_HandlesExtremeValuesWithoutOverflow()
    {
        var genDim = Gen.OneOf(Gen.Int[1, 16384], Gen.Const(65535));
        var genSar = Gen.Select(Gen.Int[1, 10000], Gen.Int[1, 10000]);

        Gen.Select(genSar, genDim, genDim, genDim, genDim).Sample((sar, fw, fh, tw, th) =>
        {
            var input = new SampleAspectRatio(sar.Item1, sar.Item2);
            var scaled = DisplaySize.ScaledSampleAspectRatio(input, fw, fh, tw, th);
            Assert.True(scaled.IsKnown);
            Assert.True(scaled.Numerator > 0 && scaled.Denominator > 0);
        });
    }

    [Fact]
    public void DisplaySize_ScaledSampleAspectRatio_PinnedExtremeCases_RemainPositiveAndKnown()
    {
        // Regression for CsCheck seed "0sYdWRkfaQZ1": small ratio used to round numerator to 0.
        var smallInput = new SampleAspectRatio(212, 1845);
        var smallScaled = DisplaySize.ScaledSampleAspectRatio(smallInput, 168, 10980, 65535, 1055);
        double expectedSmall = smallInput.Value * (168.0 / 10980.0) * (1055.0 / 65535.0);
        Assert.True(smallScaled.IsKnown);
        Assert.True(smallScaled.Numerator > 0 && smallScaled.Denominator > 0);
        Assert.True(Math.Abs(smallScaled.Value - expectedSmall) / expectedSmall < 1e-3);

        // Symmetric extreme large ratio clamps cleanly to int.MaxValue:1.
        var hugeScaled = DisplaySize.ScaledSampleAspectRatio(
            new SampleAspectRatio(10_000, 1), 65_535, 1, 1, 65_535);
        Assert.True(hugeScaled.IsKnown);
        Assert.Equal(new SampleAspectRatio(int.MaxValue, 1), hugeScaled);

        // Symmetric extreme small ratio clamps cleanly to 1:int.MaxValue.
        var tinyScaled = DisplaySize.ScaledSampleAspectRatio(
            new SampleAspectRatio(1, 10_000), 1, 65_535, 65_535, 1);
        Assert.True(tinyScaled.IsKnown);
        Assert.Equal(new SampleAspectRatio(1, int.MaxValue), tinyScaled);
    }

    [Fact]
    public void CpuFrameLayout_SumsContiguousPlanesAcrossFormatsAndOddDims()
    {
        var genFormat = Gen.OneOf(
            Gen.Const(PixelFormat.Bgra32),
            Gen.Const(PixelFormat.Rgba32),
            Gen.Const(PixelFormat.Yuv420P),
            Gen.Const(PixelFormat.Nv12),
            Gen.Const(PixelFormat.Yuyv422),
            Gen.Const(PixelFormat.Uyvy422)
        );
        var genDim = Gen.Int[0, 1025];

        Gen.Select(genFormat, genDim, genDim).Sample((fmt, w, h) =>
        {
            var layout = CpuFrameLayout.For(fmt, w, h);
            Assert.Equal(layout.LengthY + layout.LengthU + layout.LengthV, layout.TotalBytes);
            Assert.Equal(layout.LengthY, layout.OffsetU);
            Assert.Equal(layout.LengthY + layout.LengthU, layout.OffsetV);
            Assert.True(layout.TotalBytes >= 0);
        });

        Assert.Throws<NotSupportedException>(() => CpuFrameLayout.For(PixelFormat.P010, 64, 64));
    }

    [Fact]
    public void DeviceLossLatch_IsMonotonicAndRaisesOnce()
    {
        int[] codes = [0, unchecked((int)0x887A0001), .. DeviceLoss.Codes];
        var genSeq = Gen.Int[0, codes.Length - 1].Select(i => codes[i]).Array[0, 30];

        genSeq.Sample(seq =>
        {
            var latch = DeviceLossLatch.Live;
            int raises = 0;
            int? firstLoss = null;
            foreach (var code in seq)
            {
                var (next, raise) = latch.Observe(code);
                if (DeviceLoss.IsDeviceLostCode(code) && firstLoss is null)
                {
                    Assert.True(raise);
                    firstLoss = code;
                    raises++;
                }
                else
                {
                    Assert.False(raise);
                }

                if (firstLoss is not null)
                {
                    Assert.True(next.Lost);
                    Assert.Equal(firstLoss.Value, next.Reason);
                }
                latch = next;
            }
            Assert.True(raises <= 1);
        });
    }

    [Fact]
    public void FanOutRules_MaxHeldFrames_DetectsNullAndOverflow()
    {
        var genItem = Gen.OneOf(
            Gen.Const((int?)null),
            Gen.Const((int?)0),
            Gen.Const((int?)int.MaxValue),
            Gen.Int[1, 100].Select(i => (int?)i)
        );

        genItem.Array[1, 8].Sample(items =>
        {
            var actual = FanOutRules.MaxHeldFrames(items);
            if (items.Any(x => x is null))
            {
                Assert.Null(actual);
                return;
            }

            Int128 sum = 0;
            foreach (var x in items)
                sum += x!.Value;
            Assert.Equal(sum > int.MaxValue ? (int?)null : (int)sum, actual);
        });
    }

    [Fact]
    public void VideoSinkTelemetry_ReportsNegativePtsFaithfully()
    {
        var meters = new VideoSinkMeters("FrameFlow.Test.Telemetry", "frameflow.test.telemetry", "Test");
        var telemetry = new VideoSinkTelemetry(meters);
        Assert.Null(telemetry.Snapshot().LastPresentedPresentationTime);

        var negative = TimeSpan.FromMilliseconds(-250);
        telemetry.RecordPresented(negative);
        Assert.Equal(negative, telemetry.Snapshot().LastPresentedPresentationTime);
    }
}

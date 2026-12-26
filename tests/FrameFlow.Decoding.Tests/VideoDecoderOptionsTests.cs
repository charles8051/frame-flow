// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;

namespace FrameFlow.Decoding.Tests;

public sealed class VideoDecoderOptionsTests
{
    [Fact]
    public void HeldHardwareFrames_DefaultsToZero()
    {
        Assert.Equal(0, new VideoDecoderOptions().HeldHardwareFrames);
    }

    [Fact]
    public void HeldHardwareFrames_RejectsANegativeCount()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoDecoderOptions { HeldHardwareFrames = -1 });
    }

    [Fact]
    public void With_PreservesUnmodifiedFields_AndOverridesSpecifiedFields()
    {
        using var cache = new HardwareDeviceCache(Microsoft.Extensions.Logging.Abstractions.NullLogger<HardwareDeviceCache>.Instance);
        var original = new VideoDecoderOptions
        {
            PacketQueueCapacity = 32,
            HeldHardwareFrames = 6,
            DecoderThreads = 3,
            ColorMatrix = ColorMatrix.Bt601,
            DeviceCache = cache,
        };

        var copy = original.With(decoderThreads: 5, colorMatrix: ColorMatrix.Bt709);

        Assert.Equal(32, copy.PacketQueueCapacity);
        Assert.Equal(6, copy.HeldHardwareFrames);
        Assert.Equal(5, copy.DecoderThreads);
        Assert.Equal(ColorMatrix.Bt709, copy.ColorMatrix);
        Assert.Same(cache, copy.DeviceCache);
        Assert.Null(copy.Device);

        // Original remains unchanged.
        Assert.Equal(3, original.DecoderThreads);
        Assert.Equal(ColorMatrix.Bt601, original.ColorMatrix);
    }
}

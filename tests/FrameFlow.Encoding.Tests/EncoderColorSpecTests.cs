using FrameFlow.Encoding.Core;
using FrameFlow.Media;
using FrameFlow.Media.Core;

namespace FrameFlow.Encoding.Tests;

/// <summary>
/// Pure tests for <see cref="EncoderColorSpec"/> (#388): defaults, explicit overrides, inheriting
/// frame metadata when options are Auto/Unspecified, and invalid argument rejection.
/// </summary>
public sealed class EncoderColorSpecTests
{
    [Fact]
    public void Defaults_ResolveToBt709Limited()
    {
        var spec = EncoderColorSpec.Resolve(
            ColorMatrix.Bt709, ColorRange.Limited, ColorMatrix.Bt601, ColorRange.Full, 480);

        Assert.Equal(YcbcrMatrix.Bt709, spec.Matrix);
        Assert.Equal(ColorRange.Limited, spec.Range);
        Assert.False(spec.FullRange);
        Assert.Equal(1, spec.SwsColorSpace);
        Assert.Equal(1, spec.AvColorSpace);
        Assert.Equal(1, spec.AvColorPrimaries);
        Assert.Equal(1, spec.AvColorTransfer);
        Assert.Equal(1, spec.AvColorRange);
    }

    [Fact]
    public void AutoAndUnspecified_InheritFrameMetadata_ElseSizeRuleAndLimited()
    {
        var fromFrame = EncoderColorSpec.Resolve(
            ColorMatrix.Auto, ColorRange.Unspecified, ColorMatrix.Bt2020, ColorRange.Full, 480);
        Assert.Equal(YcbcrMatrix.Bt2020, fromFrame.Matrix);
        Assert.Equal(ColorRange.Full, fromFrame.Range);
        Assert.True(fromFrame.FullRange);
        Assert.Equal(9, fromFrame.SwsColorSpace);
        Assert.Equal(9, fromFrame.AvColorSpace);
        Assert.Equal(9, fromFrame.AvColorPrimaries);
        Assert.Equal(1, fromFrame.AvColorTransfer);
        Assert.Equal(2, fromFrame.AvColorRange);

        var sdFallback = EncoderColorSpec.Resolve(
            ColorMatrix.Auto, ColorRange.Unspecified, ColorMatrix.Auto, ColorRange.Unspecified, 480);
        Assert.Equal(YcbcrMatrix.Bt601, sdFallback.Matrix);
        Assert.Equal(ColorRange.Limited, sdFallback.Range);
        Assert.Equal(5, sdFallback.SwsColorSpace);
        Assert.Equal(6, sdFallback.AvColorSpace);

        var hdFallback = EncoderColorSpec.Resolve(
            ColorMatrix.Auto, ColorRange.Unspecified, ColorMatrix.Auto, ColorRange.Unspecified, 720);
        Assert.Equal(YcbcrMatrix.Bt709, hdFallback.Matrix);
        Assert.Equal(ColorRange.Limited, hdFallback.Range);
    }

    [Theory]
    [InlineData(ColorMatrix.Bt601, 5, 6, 6, 6)]
    [InlineData(ColorMatrix.Bt709, 1, 1, 1, 1)]
    [InlineData(ColorMatrix.Bt2020, 9, 9, 9, 1)]
    [InlineData(ColorMatrix.Fcc, 4, 4, 4, 4)]
    [InlineData(ColorMatrix.Smpte240M, 7, 7, 7, 7)]
    public void EveryMatrix_MapsToItsSwscaleAndFfmpegTags(
        ColorMatrix matrix, int sws, int spc, int pri, int trc)
    {
        var spec = EncoderColorSpec.Resolve(
            matrix, ColorRange.Full, ColorMatrix.Auto, ColorRange.Unspecified, 720);

        Assert.Equal((sws, spc, pri, trc, 2), (spec.SwsColorSpace, spec.AvColorSpace, spec.AvColorPrimaries, spec.AvColorTransfer, spec.AvColorRange));
    }

    [Fact]
    public void Resolve_RejectsUndefinedOptions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            EncoderColorSpec.Resolve((ColorMatrix)99, ColorRange.Limited, ColorMatrix.Auto, ColorRange.Unspecified, 720));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            EncoderColorSpec.Resolve(ColorMatrix.Bt709, (ColorRange)99, ColorMatrix.Auto, ColorRange.Unspecified, 720));
    }
}

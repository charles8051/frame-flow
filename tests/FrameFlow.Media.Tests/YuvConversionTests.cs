using CsCheck;
using FrameFlow.Media.Core;

namespace FrameFlow.Media.Tests;

/// <summary>
/// Pure tests and CsCheck properties for <see cref="YuvConversion"/> (#388): range scaling across
/// bit depths, all five matrices' luma-preservation invariant, and argument validation.
/// </summary>
public sealed class YuvConversionTests
{
    private const double Nv12Code = 1.0 / 255;
    private const double P010Code = 64.0 / 65535;

    [Theory]
    [InlineData(ColorRange.Limited, false)]
    [InlineData(ColorRange.Unspecified, false)]
    [InlineData(ColorRange.Full, true)]
    public void EightBitRanges_MapBlackWhiteAndChromaCorrectly(ColorRange range, bool full)
    {
        var c = YuvConversion.Create(YcbcrMatrix.Bt709, range, 8, Nv12Code);
        double black = full ? 0 : 16;
        double white = full ? 255 : 235;
        double chromaTop = full ? 255.5 : 240;

        Assert.Equal(0, (black * Nv12Code - c.YOffset) * c.YScale, 1e-9);
        Assert.Equal(1, (white * Nv12Code - c.YOffset) * c.YScale, 1e-9);
        Assert.Equal(0, (128 * Nv12Code - c.COffset) * c.CScale, 1e-9);
        if (!full)
            Assert.Equal(0.5, (chromaTop * Nv12Code - c.COffset) * c.CScale, 1e-9);
        else
            Assert.Equal(1, c.CScale, 1e-9);
    }

    [Fact]
    public void TenBitLimitedAndFull_ScaleCodesToUnitRange()
    {
        var limited = YuvConversion.Create(YcbcrMatrix.Bt601, ColorRange.Limited, 10, P010Code);
        Assert.Equal(0, (64 * P010Code - limited.YOffset) * limited.YScale, 1e-9);
        Assert.Equal(1, (940 * P010Code - limited.YOffset) * limited.YScale, 1e-9);
        Assert.Equal(-0.5, (64 * P010Code - limited.COffset) * limited.CScale, 1e-9);
        Assert.Equal(0.5, (960 * P010Code - limited.COffset) * limited.CScale, 1e-9);

        var full = YuvConversion.Create(YcbcrMatrix.Bt601, ColorRange.Full, 10, P010Code);
        Assert.Equal(0, (0 * P010Code - full.YOffset) * full.YScale, 1e-9);
        Assert.Equal(1, (1023 * P010Code - full.YOffset) * full.YScale, 1e-9);
        Assert.Equal(0, (512 * P010Code - full.COffset) * full.CScale, 1e-9);
    }

    [Fact]
    public void UnspecifiedRange_MatchesLimitedExactly()
    {
        foreach (var matrix in Enum.GetValues<YcbcrMatrix>())
        {
            Assert.Equal(
                YuvConversion.Create(matrix, ColorRange.Limited, 8, Nv12Code),
                YuvConversion.Create(matrix, ColorRange.Unspecified, 8, Nv12Code));
            Assert.Equal(
                YuvConversion.Create(matrix, ColorRange.Limited, 10, P010Code),
                YuvConversion.Create(matrix, ColorRange.Unspecified, 10, P010Code));
        }
    }

    [Fact]
    public void Property_AllMatricesRangesAndBitDepths_PreserveBlackWhiteNeutralAndZeroLuma()
    {
        var genMatrix = Gen.Enum<YcbcrMatrix>();
        var genRange = Gen.Enum<ColorRange>();
        var genBitDepth = Gen.Int[8, 16];
        var genCodeValue = Gen.Double[1e-6, 2.0];

        Gen.Select(genMatrix, genRange, genBitDepth, genCodeValue).Sample((matrix, range, bitDepth, codeValue) =>
        {
            var c = YuvConversion.Create(matrix, range, bitDepth, codeValue);
            var (kr, kb) = YcbcrMatrices.Weights(matrix);
            bool limited = !ColorRanges.IsFull(range);
            double step = 1 << (bitDepth - 8);
            double black = (limited ? 16 * step : 0) * codeValue;
            double white = (limited ? 235 * step : (1 << bitDepth) - 1) * codeValue;
            double neutral = (1 << (bitDepth - 1)) * codeValue;

            Assert.Equal(0, (black - c.YOffset) * c.YScale, 1e-9);
            Assert.Equal(1, (white - c.YOffset) * c.YScale, 1e-9);
            Assert.Equal(0, (neutral - c.COffset) * c.CScale, 1e-9);

            double u = 0.25, v = -0.125;
            double r = c.RedFromCr * v;
            double g = -c.GreenFromCb * u - c.GreenFromCr * v;
            double b = c.BlueFromCb * u;
            Assert.Equal(0, kr * r + (1 - kr - kb) * g + kb * b, 1e-9);
        });
    }

    [Fact]
    public void Create_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => YuvConversion.Create((YcbcrMatrix)99, ColorRange.Limited, 8, Nv12Code));
        Assert.Throws<ArgumentOutOfRangeException>(() => YuvConversion.Create(YcbcrMatrix.Bt709, (ColorRange)99, 8, Nv12Code));
        Assert.Throws<ArgumentOutOfRangeException>(() => YuvConversion.Create(YcbcrMatrix.Bt709, ColorRange.Limited, 7, Nv12Code));
        Assert.Throws<ArgumentOutOfRangeException>(() => YuvConversion.Create(YcbcrMatrix.Bt709, ColorRange.Limited, 17, Nv12Code));
        Assert.Throws<ArgumentOutOfRangeException>(() => YuvConversion.Create(YcbcrMatrix.Bt709, ColorRange.Limited, 8, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => YuvConversion.Create(YcbcrMatrix.Bt709, ColorRange.Limited, 8, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => YuvConversion.Create(YcbcrMatrix.Bt709, ColorRange.Limited, 8, double.PositiveInfinity));
    }
}

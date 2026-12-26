// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Media.Core;

/// <summary>
/// Resolves <see cref="ColorRange"/> values for YUV conversion (#388). Pure:
/// <see cref="ColorRange.Unspecified"/> resolves to <see cref="ColorRange.Limited"/>.
/// </summary>
internal static class ColorRanges
{
    /// <summary><see langword="true"/> only for <see cref="ColorRange.Full"/>.</summary>
    public static bool IsFull(ColorRange range) => range == ColorRange.Full;

    /// <summary>
    /// Resolves <paramref name="range"/> to a concrete range: <see cref="ColorRange.Full"/> stays
    /// full, and <see cref="ColorRange.Limited"/> or <see cref="ColorRange.Unspecified"/> resolves
    /// to <see cref="ColorRange.Limited"/>.
    /// </summary>
    public static ColorRange Resolve(ColorRange range) =>
        range == ColorRange.Full ? ColorRange.Full : ColorRange.Limited;
}

/// <summary>
/// How a stage that reads YUV samples turns them into RGB: the levels its range sets at its bit
/// depth, and its matrix's coefficients (#388). Pure: a matrix, a range, a bit depth and how the
/// stage reads one code in, eight numbers out. Shared by presenters and device-side inference
/// stages so every GPU path computes identical math.
/// </summary>
/// <remarks>
/// With <c>s</c> a sample as the stage reads it, <c>Y' = (s - YOffset) · YScale</c> runs 0 to 1 and
/// <c>C' = (s - COffset) · CScale</c> runs -½ to ½. Then <c>R = Y' + RedFromCr·Cr'</c>,
/// <c>G = Y' - GreenFromCb·Cb' - GreenFromCr·Cr'</c> and <c>B = Y' + BlueFromCb·Cb'</c>.
/// </remarks>
internal readonly record struct YuvConversion(
    double YOffset,
    double YScale,
    double COffset,
    double CScale,
    double RedFromCr,
    double GreenFromCb,
    double GreenFromCr,
    double BlueFromCb)
{
    /// <param name="matrix">The YCbCr-to-RGB matrix.</param>
    /// <param name="range">
    /// The sample range; <see cref="ColorRange.Unspecified"/> is treated as
    /// <see cref="ColorRange.Limited"/>.
    /// </param>
    /// <param name="bitDepth">The samples' bit depth, 8 to 16.</param>
    /// <param name="codeValue">
    /// The value the stage reads for one code: <c>1 / 255</c> for an 8-bit sample read as UNORM,
    /// and <c>64 / 65535</c> for a P010 sample, whose 10-bit code sits in the high bits of a
    /// 16-bit UNORM.
    /// </param>
    public static YuvConversion Create(YcbcrMatrix matrix, ColorRange range, int bitDepth, double codeValue)
    {
        var (kr, kb) = YcbcrMatrices.Weights(matrix);
        if (!Enum.IsDefined(range))
            throw new ArgumentOutOfRangeException(nameof(range), range, "Undefined color range.");
        if (bitDepth is < 8 or > 16)
            throw new ArgumentOutOfRangeException(nameof(bitDepth), bitDepth, "The bit depth must be 8 to 16.");
        if (!double.IsFinite(codeValue) || codeValue <= 0)
            throw new ArgumentOutOfRangeException(nameof(codeValue), codeValue, "A code's value must be positive.");

        bool limited = !ColorRanges.IsFull(range);

        // Limited range is 16 to 235 (chroma 16 to 240) at 8 bits; each extra bit doubles the codes.
        double step = 1 << (bitDepth - 8);
        double max = (1 << bitDepth) - 1;
        double chromaZero = 1 << (bitDepth - 1);
        double kg = 1 - kr - kb;

        return new YuvConversion(
            YOffset: limited ? 16 * step * codeValue : 0,
            YScale: 1 / ((limited ? 219 * step : max) * codeValue),
            COffset: chromaZero * codeValue,
            CScale: 1 / ((limited ? 224 * step : max) * codeValue),
            RedFromCr: 2 * (1 - kr),
            GreenFromCb: 2 * kb * (1 - kb) / kg,
            GreenFromCr: 2 * kr * (1 - kr) / kg,
            BlueFromCb: 2 * (1 - kb));
    }
}

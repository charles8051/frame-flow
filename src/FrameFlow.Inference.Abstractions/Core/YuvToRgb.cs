// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Media.Core;

namespace FrameFlow.Inference.Core;

/// <summary>
/// How a stage that reads YUV samples turns them into RGB: the levels its range sets at its bit
/// depth, and its matrix's coefficients. Pure: delegates to <see cref="YuvConversion"/> so every
/// presenter and device-side stage shares one formula (#388).
/// </summary>
/// <remarks>
/// With <c>s</c> a sample as the stage reads it, <c>Y' = (s - YOffset) · YScale</c> runs 0 to 1 and
/// <c>C' = (s - COffset) · CScale</c> runs -½ to ½. Then <c>R = Y' + RedFromCr·Cr'</c>,
/// <c>G = Y' - GreenFromCb·Cb' - GreenFromCr·Cr'</c> and <c>B = Y' + BlueFromCb·Cb'</c>.
/// </remarks>
internal readonly record struct YuvToRgb(
    double YOffset,
    double YScale,
    double COffset,
    double CScale,
    double RedFromCr,
    double GreenFromCb,
    double GreenFromCr,
    double BlueFromCb)
{
    /// <summary>
    /// Resolves the matrix and range a YUV stage uses: explicit <paramref name="options"/> override
    /// frame metadata; otherwise the frame's <paramref name="frameMatrix"/> (with the height rule)
    /// and <paramref name="frameRange"/> (treating unspecified as limited) apply (#388).
    /// </summary>
    public static (YcbcrMatrix Matrix, ColorRange Range) Resolve(
        ImageToTensorOptions options, ColorMatrix frameMatrix, ColorRange frameRange, int frameHeight)
    {
        var matrix = options.YuvMatrix switch
        {
            null => YcbcrMatrices.Resolve(frameMatrix, frameHeight),
            YuvMatrix.Bt601 => YcbcrMatrix.Bt601,
            YuvMatrix.Bt709 => YcbcrMatrix.Bt709,
            YuvMatrix.Bt2020 => YcbcrMatrix.Bt2020,
            var other => throw new ArgumentOutOfRangeException(nameof(options), other, "Undefined YUV matrix."),
        };
        var range = options.YuvRange switch
        {
            null => ColorRanges.Resolve(frameRange),
            YuvRange.Limited => ColorRange.Limited,
            YuvRange.Full => ColorRange.Full,
            var other => throw new ArgumentOutOfRangeException(nameof(options), other, "Undefined YUV range."),
        };
        return (matrix, range);
    }

    /// <summary>Creates coefficients directly from canonical frame colour types.</summary>
    public static YuvToRgb Create(YcbcrMatrix matrix, ColorRange range, int bitDepth, double codeValue)
    {
        var c = YuvConversion.Create(matrix, range, bitDepth, codeValue);
        return new YuvToRgb(
            c.YOffset, c.YScale, c.COffset, c.CScale,
            c.RedFromCr, c.GreenFromCb, c.GreenFromCr, c.BlueFromCb);
    }

    /// <param name="matrix">The matrix.</param>
    /// <param name="range">The range, whose levels scale with <paramref name="bitDepth"/>.</param>
    /// <param name="bitDepth">The samples' bit depth, 8 to 16.</param>
    /// <param name="codeValue">
    /// The value the stage reads for one code: <c>1 / 255</c> for an 8-bit sample read as UNORM, and
    /// <c>64 / 65535</c> for a P010 sample, whose 10-bit code sits in the high bits of a 16-bit UNORM.
    /// </param>
    public static YuvToRgb Create(YuvMatrix matrix, YuvRange range, int bitDepth, double codeValue)
    {
        var ycbcr = matrix switch
        {
            YuvMatrix.Bt601 => YcbcrMatrix.Bt601,
            YuvMatrix.Bt709 => YcbcrMatrix.Bt709,
            YuvMatrix.Bt2020 => YcbcrMatrix.Bt2020,
            _ => throw new ArgumentOutOfRangeException(nameof(matrix), matrix, "Undefined YUV matrix."),
        };
        var colorRange = range switch
        {
            YuvRange.Limited => ColorRange.Limited,
            YuvRange.Full => ColorRange.Full,
            _ => throw new ArgumentOutOfRangeException(nameof(range), range, "Undefined YUV range."),
        };
        return Create(ycbcr, colorRange, bitDepth, codeValue);
    }
}

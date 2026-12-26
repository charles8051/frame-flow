// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Media.Core;

namespace FrameFlow.Encoding.Core;

/// <summary>
/// Resolved colour matrix, range, swscale table, and FFmpeg stream tags for H.264 encoding (#388).
/// Pure: options, first-frame metadata, and coded height in, FFmpeg/swscale constants out.
/// </summary>
internal readonly record struct EncoderColorSpec(
    YcbcrMatrix Matrix,
    ColorRange Range,
    int SwsColorSpace,
    int AvColorSpace,
    int AvColorPrimaries,
    int AvColorTransfer,
    int AvColorRange,
    bool FullRange)
{
    private const int SwsCsItu709 = 1;
    private const int SwsCsFcc = 4;
    private const int SwsCsItu601 = 5;
    private const int SwsCsSmpte240M = 7;
    private const int SwsCsBt2020 = 9;

    private const int AvColSpcBt709 = 1;
    private const int AvColSpcFcc = 4;
    private const int AvColSpcSmpte170M = 6;
    private const int AvColSpcSmpte240M = 7;
    private const int AvColSpcBt2020Ncl = 9;

    private const int AvColPriBt709 = 1;
    private const int AvColPriBt470M = 4;
    private const int AvColPriSmpte170M = 6;
    private const int AvColPriSmpte240M = 7;
    private const int AvColPriBt2020 = 9;

    private const int AvColTrcBt709 = 1;
    private const int AvColTrcGamma22 = 4;
    private const int AvColTrcSmpte170M = 6;
    private const int AvColTrcSmpte240M = 7;

    private const int AvColRangeMpeg = 1;
    private const int AvColRangeJpeg = 2;

    /// <summary>
    /// Resolves the matrix and range to encode and tag with. Explicit options win over frame
    /// metadata; <see cref="ColorMatrix.Auto"/> inherits <paramref name="frameMatrix"/> and falls
    /// back to <see cref="YcbcrMatrices.Unsignalled"/>; <see cref="ColorRange.Unspecified"/>
    /// inherits <paramref name="frameRange"/> and falls back to <see cref="ColorRange.Limited"/>.
    /// </summary>
    public static EncoderColorSpec Resolve(
        ColorMatrix optionMatrix,
        ColorRange optionRange,
        ColorMatrix frameMatrix,
        ColorRange frameRange,
        int codedHeight)
    {
        if (!Enum.IsDefined(optionMatrix))
            throw new ArgumentOutOfRangeException(nameof(optionMatrix), optionMatrix, "Undefined color matrix.");
        if (!Enum.IsDefined(optionRange))
            throw new ArgumentOutOfRangeException(nameof(optionRange), optionRange, "Undefined color range.");

        var matrix = optionMatrix != ColorMatrix.Auto
            ? YcbcrMatrices.Resolve(optionMatrix, codedHeight)
            : frameMatrix != ColorMatrix.Auto
                ? YcbcrMatrices.Resolve(frameMatrix, codedHeight)
                : YcbcrMatrices.Unsignalled(codedHeight);

        var range = optionRange != ColorRange.Unspecified
            ? ColorRanges.Resolve(optionRange)
            : ColorRanges.Resolve(frameRange);

        bool fullRange = ColorRanges.IsFull(range);
        var (sws, spc, pri, trc) = matrix switch
        {
            YcbcrMatrix.Bt709 => (SwsCsItu709, AvColSpcBt709, AvColPriBt709, AvColTrcBt709),
            YcbcrMatrix.Bt601 => (SwsCsItu601, AvColSpcSmpte170M, AvColPriSmpte170M, AvColTrcSmpte170M),
            // 8-bit SDR BT.2020 uses BT.709 transfer characteristics.
            YcbcrMatrix.Bt2020 => (SwsCsBt2020, AvColSpcBt2020Ncl, AvColPriBt2020, AvColTrcBt709),
            YcbcrMatrix.Fcc => (SwsCsFcc, AvColSpcFcc, AvColPriBt470M, AvColTrcGamma22),
            YcbcrMatrix.Smpte240M => (SwsCsSmpte240M, AvColSpcSmpte240M, AvColPriSmpte240M, AvColTrcSmpte240M),
            _ => throw new ArgumentOutOfRangeException(nameof(matrix), matrix, "Undefined matrix."),
        };

        return new EncoderColorSpec(
            matrix,
            range,
            sws,
            spc,
            pri,
            trc,
            fullRange ? AvColRangeJpeg : AvColRangeMpeg,
            fullRange);
    }
}

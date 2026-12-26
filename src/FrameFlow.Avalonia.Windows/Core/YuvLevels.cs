// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.InteropServices;
using FrameFlow.Media;
using FrameFlow.Media.Core;
using Vortice.DXGI;

namespace FrameFlow.Avalonia.Windows.Core;

/// <summary>How a decode texture stores its YUV samples.</summary>
internal enum YuvSampleFormat
{
    /// <summary>NV12: 8-bit samples, read through a UNORM view as <c>code / 255</c>.</summary>
    Nv12,

    /// <summary>P010: 10-bit codes in the high bits of 16-bit samples, read as <c>code · 64 / 65535</c>.</summary>
    P010,
}

/// <summary>
/// How a presenter's pixel shader turns a sample, read through a UNORM view, into luma and chroma:
/// luma is <c>(sample - YOffset) · YScale</c>, from 0 at black to 1 at white, and chroma is
/// <c>(sample - COffset) · CScale</c>, from -0.5 to 0.5. Pure: a sample format and range in, four
/// values out. The D3D11 and D3D12 presenters share it (#388, #559).
/// </summary>
/// <remarks>Laid out as the D3D11 shader's constant buffer reads it.</remarks>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct YuvLevels(float YOffset, float YScale, float COffset, float CScale)
{
    public static YuvLevels For(YuvSampleFormat samples, ColorRange range = ColorRange.Limited)
    {
        var (bitDepth, codeValue) = samples switch
        {
            YuvSampleFormat.Nv12 => (8, 1.0 / 255),
            YuvSampleFormat.P010 => (10, 64.0 / 65535),
            _ => throw new ArgumentOutOfRangeException(nameof(samples), samples, "Undefined sample format."),
        };

        var conversion = YuvConversion.Create(YcbcrMatrix.Bt709, range, bitDepth, codeValue);
        return new YuvLevels(
            YOffset: (float)conversion.YOffset,
            YScale: (float)conversion.YScale,
            COffset: (float)conversion.COffset,
            CScale: (float)conversion.CScale);
    }
}

/// <summary>
/// The coefficients a presenter's pixel shader turns luma and chroma into RGB with
/// (#841): <c>R = Y + RV·V</c>, <c>G = Y - GU·U - GV·V</c> and <c>B = Y + BU·U</c>. Pure: a matrix in,
/// four values out. The D3D11 and D3D12 presenters share it, and the matrix is the one the frame
/// converts with on the CPU path, so both paths agree.
/// </summary>
/// <remarks>Laid out as one 16-byte row of the shaders' constants.</remarks>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct YcbcrCoefficients(float RV, float GU, float GV, float BU)
{
    public static YcbcrCoefficients For(YcbcrMatrix matrix)
    {
        var conversion = YuvConversion.Create(matrix, ColorRange.Limited, 8, 1.0 / 255);
        return new YcbcrCoefficients(
            RV: (float)conversion.RedFromCr,
            GU: (float)conversion.GreenFromCb,
            GV: (float)conversion.GreenFromCr,
            BU: (float)conversion.BlueFromCb);
    }
}

/// <summary>
/// Maps a frame's matrix and sample range to DXGI's <see cref="ColorSpaceType"/> for the D3D11
/// video processor (#388, #841). DXGI names no FCC or SMPTE 240M space, so those take the nearest
/// of BT.601 and BT.709 by their luma weights.
/// </summary>
internal static class DxgiColorSpaces
{
    public static ColorSpaceType For(YcbcrMatrix matrix, ColorRange range = ColorRange.Limited) =>
        ColorRanges.IsFull(range)
            ? matrix switch
            {
                YcbcrMatrix.Bt601 or YcbcrMatrix.Fcc => ColorSpaceType.YcbcrFullG22LeftP601,
                YcbcrMatrix.Bt2020 => ColorSpaceType.YcbcrFullG22LeftP2020,
                _ => ColorSpaceType.YcbcrFullG22LeftP709,
            }
            : matrix switch
            {
                YcbcrMatrix.Bt601 or YcbcrMatrix.Fcc => ColorSpaceType.YcbcrStudioG22LeftP601,
                YcbcrMatrix.Bt2020 => ColorSpaceType.YcbcrStudioG22LeftP2020,
                _ => ColorSpaceType.YcbcrStudioG22LeftP709,
            };
}

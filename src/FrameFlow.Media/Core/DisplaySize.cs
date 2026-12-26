// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Media.Core;

/// <summary>
/// The size a frame shows at once its pixel shape and rotation are applied (#542). Pure.
/// </summary>
internal static class DisplaySize
{
    /// <summary>
    /// <paramref name="width"/> scaled by <paramref name="sampleAspectRatio"/>, with the height
    /// kept, as players stretch an anamorphic frame. A quarter or three-quarter turn swaps the two.
    /// </summary>
    public static (int Width, int Height) Of(
        int width, int height, SampleAspectRatio sampleAspectRatio, VideoRotation rotation)
    {
        int scaled = sampleAspectRatio.IsSquare
            ? width
            : (int)Math.Round(width * sampleAspectRatio.Value, MidpointRounding.AwayFromZero);
        return IsQuarterTurn(rotation) ? (height, scaled) : (scaled, height);
    }

    /// <summary>
    /// The pixel shape that shows a frame scaled from <paramref name="fromWidth"/> x
    /// <paramref name="fromHeight"/> to <paramref name="toWidth"/> x <paramref name="toHeight"/> at
    /// the shape it had: <paramref name="sampleAspectRatio"/> times the change in the width-to-height
    /// ratio of the grid, in lowest terms. Square when that is square.
    /// </summary>
    public static SampleAspectRatio ScaledSampleAspectRatio(
        SampleAspectRatio sampleAspectRatio, int fromWidth, int fromHeight, int toWidth, int toHeight)
    {
        if (fromWidth <= 0 || fromHeight <= 0 || toWidth <= 0 || toHeight <= 0)
            return SampleAspectRatio.Square;
        var known = sampleAspectRatio.IsKnown ? sampleAspectRatio : SampleAspectRatio.Square;
        Int128 numerator = (Int128)known.Numerator * fromWidth * toHeight;
        Int128 denominator = (Int128)known.Denominator * fromHeight * toWidth;
        Int128 divisor = GreatestCommonDivisor(numerator, denominator);
        numerator /= divisor;
        denominator /= divisor;
        if (numerator == denominator)
            return SampleAspectRatio.Square;
        if (numerator <= int.MaxValue && denominator <= int.MaxValue)
            return new SampleAspectRatio((int)numerator, (int)denominator);
        return Approximate(numerator, denominator);
    }

    // A ratio whose exact terms overflow an int, reduced to bounded positive terms.
    private static SampleAspectRatio Approximate(Int128 numerator, Int128 denominator)
    {
        const int MaxTerm = int.MaxValue;
        if (numerator >= denominator)
        {
            double ratio = (double)numerator / (double)denominator;
            if (ratio >= MaxTerm)
                return new SampleAspectRatio(MaxTerm, 1);

            long den = Math.Min(10_000L, Math.Max(1L, (long)(MaxTerm / ratio)));
            long num = Math.Clamp((long)Math.Round(ratio * den), 1L, MaxTerm);
            long g = (long)GreatestCommonDivisor(num, den);
            return new SampleAspectRatio((int)(num / g), (int)(den / g));
        }
        else
        {
            double inv = (double)denominator / (double)numerator;
            if (inv >= MaxTerm)
                return new SampleAspectRatio(1, MaxTerm);

            long num = Math.Min(10_000L, Math.Max(1L, (long)(MaxTerm / inv)));
            long den = Math.Clamp((long)Math.Round(inv * num), 1L, MaxTerm);
            long g = (long)GreatestCommonDivisor(num, den);
            return new SampleAspectRatio((int)(num / g), (int)(den / g));
        }
    }

    private static Int128 GreatestCommonDivisor(Int128 a, Int128 b)
    {
        while (b != 0)
            (a, b) = (b, a % b);
        return a;
    }

    /// <summary>Whether <paramref name="rotation"/> swaps width and height.</summary>
    public static bool IsQuarterTurn(VideoRotation rotation) =>
        rotation is VideoRotation.Clockwise90 or VideoRotation.Clockwise270;
}

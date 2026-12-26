// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Numerics;

namespace FrameFlow.Media.Core;

/// <summary>
/// Pure bucket-sizing policy for <c>ExactBucketArrayPool&lt;T&gt;</c>.
/// Large buffers (video frames and full-frame scratch planes) use exact lengths to eliminate
/// power-of-2 LOH waste (up to ~50% on 4K DCI BGRA and ~26% on NV12/YUV420P); smaller buffers
/// (audio frames) round up to tight steps so nearby frame counts share buckets.
/// </summary>
internal static class ExactBucketSizing
{
    /// <summary>Threshold in bytes at which buckets become exact-length.</summary>
    public const int ExactThresholdBytes = 64 * 1024;

    /// <summary>
    /// Returns the bucket length (in elements of <paramref name="elementSizeBytes"/> bytes) for a
    /// request of <paramref name="minimumLength"/> elements.
    /// </summary>
    public static int BucketLengthFor(int minimumLength, int elementSizeBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimumLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(elementSizeBytes);

        if (minimumLength == 0)
            return 0;

        long bytes = (long)minimumLength * elementSizeBytes;
        if (bytes >= ExactThresholdBytes)
            return minimumLength;

        // Round smaller buffers up to a power-of-two octave step (baseStep >= 256 bytes, or
        // floorPow2(minimumLength) / 16) so every bucket is strictly idempotent across octave
        // boundaries (a multiple of 2^(k-4) in [2^k, 2^(k+1)] is also a multiple of 2^(k-3) at 2^(k+1)).
        // Waste is <= 6.25% in the octave-stepped range (minimumLength >= 16 * baseStep); smaller
        // requests round up to a multiple of baseStep.
        int baseStep = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(256 / elementSizeBytes, 1));
        int floorPow2 = 1 << BitOperations.Log2((uint)minimumLength);
        int step = Math.Max(baseStep, floorPow2 >> 4);

        long rounded = ((long)minimumLength + step - 1) / step * step;
        return rounded > Array.MaxLength ? minimumLength : (int)rounded;
    }
}

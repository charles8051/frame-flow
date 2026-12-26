// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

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

        // Round smaller buffers up to a tight alignment (256-byte granularity minimum, or next
        // multiple of max(64, minimumLength/16)) to balance reuse against waste (<= ~6.25% above
        // 1 KiB).
        int step = Math.Max(256 / elementSizeBytes, 1);
        if (minimumLength > step * 16)
            step = Math.Max(step, RoundUpPow2(minimumLength / 16));

        long rounded = ((long)minimumLength + step - 1) / step * step;
        return rounded > Array.MaxLength ? minimumLength : (int)rounded;
    }

    private static int RoundUpPow2(int value)
    {
        int v = value - 1;
        v |= v >> 1;
        v |= v >> 2;
        v |= v >> 4;
        v |= v >> 8;
        v |= v >> 16;
        return v + 1;
    }
}

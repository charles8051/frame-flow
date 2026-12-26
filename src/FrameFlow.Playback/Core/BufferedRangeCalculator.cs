// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;

namespace FrameFlow.Playback.Core;

/// <summary>
/// Pure calculation projecting demux packet progress (high-water mark) onto an estimated
/// <see cref="BufferedRange"/> (#940). Does not detect mid-stream holes or sparse gaps.
/// </summary>
internal static class BufferedRangeCalculator
{
    /// <summary>
    /// Computes the buffered range from the current playback position, optional total duration,
    /// latest observed packet PTS, and EOF flag. Returns <see langword="null"/> when no packet
    /// progress has been observed yet and EOF has not been reached.
    /// </summary>
    public static BufferedRange? Compute(
        TimeSpan position,
        TimeSpan duration,
        TimeSpan? latestPacketPts,
        bool endOfStreamReached
    )
    {
        var hasKnownDuration = duration > TimeSpan.Zero;
        var start = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        if (hasKnownDuration && start > duration)
            start = duration;

        if (endOfStreamReached && hasKnownDuration)
            return new BufferedRange(start, duration);

        if (latestPacketPts is not { } observed)
            return null;

        var end = observed < start ? start : observed;
        if (hasKnownDuration && end > duration)
            end = duration;

        return new BufferedRange(start, end);
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Media;

/// <summary>
/// A contiguous buffered time span in media coordinates (#940).
/// </summary>
public readonly record struct BufferedRange
{
    /// <summary>Start of the buffered range in media time.</summary>
    public TimeSpan Start { get; }

    /// <summary>End of the buffered range in media time.</summary>
    public TimeSpan End { get; }

    /// <summary>
    /// Creates a buffered range covering [<paramref name="start"/>, <paramref name="end"/>].
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="start"/> is negative or <paramref name="end"/> is earlier than
    /// <paramref name="start"/>.
    /// </exception>
    public BufferedRange(TimeSpan start, TimeSpan end)
    {
        if (start < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(start),
                start,
                "Buffered range start must be non-negative."
            );

        if (end < start)
            throw new ArgumentOutOfRangeException(
                nameof(end),
                end,
                "Buffered range end must be greater than or equal to start."
            );

        Start = start;
        End = end;
    }

    /// <summary>Length of the buffered range.</summary>
    public TimeSpan Duration => End - Start;

    /// <summary><see langword="true"/> when the range has zero length.</summary>
    public bool IsEmpty => End <= Start;

    /// <summary>
    /// Returns how far the buffered range extends ahead of <paramref name="position"/>,
    /// clamped to <see cref="TimeSpan.Zero"/>.
    /// </summary>
    public TimeSpan AheadOf(TimeSpan position) =>
        End > position ? End - position : TimeSpan.Zero;
}

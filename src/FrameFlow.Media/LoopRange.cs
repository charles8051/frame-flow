// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Media;

/// <summary>
/// A half-open playback loop interval [<see cref="Start"/>, <see cref="End"/>) in media time.
/// </summary>
public readonly record struct LoopRange
{
    /// <summary>Initializes a validated <see cref="LoopRange"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="start"/> is negative, or <paramref name="end"/> is not after
    /// <paramref name="start"/>.
    /// </exception>
    public LoopRange(TimeSpan start, TimeSpan end)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(start, TimeSpan.Zero);
        if (end <= start)
        {
            throw new ArgumentOutOfRangeException(
                nameof(end),
                end,
                "LoopRange end must be greater than start."
            );
        }

        Start = start;
        End = end;
    }

    /// <summary>Inclusive loop start timestamp.</summary>
    public TimeSpan Start { get; }

    /// <summary>Exclusive loop end timestamp.</summary>
    public TimeSpan End { get; }

    /// <summary>Length of the loop interval.</summary>
    public TimeSpan Duration => End - Start;

    /// <summary>Returns <see langword="true"/> when <paramref name="position"/> lies in [<see cref="Start"/>, <see cref="End"/>).</summary>
    public bool Contains(TimeSpan position) => position >= Start && position < End;
}

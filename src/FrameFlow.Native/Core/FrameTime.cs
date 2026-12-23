// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

namespace FrameFlow.Native.Core;

/// <summary>
/// Converts a timestamp in a stream's time base to the time a decoded frame reports: a whole
/// number of microseconds, with any fraction cut off. Pure.
/// </summary>
/// <remarks>
/// Whatever decides which frame a time belongs to has to place packets with this conversion too.
/// A finer one puts a packet up to a microsecond after its own frame.
/// </remarks>
internal static class FrameTime
{
    /// <summary>
    /// <paramref name="timestamp"/> in units of <paramref name="timeBaseNum"/> /
    /// <paramref name="timeBaseDen"/> seconds, whose denominator is not zero.
    /// </summary>
    /// <remarks>
    /// The product is 128-bit. With a nanosecond time base, which Matroska can state, the 64-bit
    /// one overflows after two and a half hours. A time past what a <see cref="TimeSpan"/> holds
    /// is the nearest one it does.
    /// </remarks>
    internal static TimeSpan FromTimestamp(long timestamp, int timeBaseNum, int timeBaseDen)
    {
        Int128 microseconds = (Int128)timestamp * timeBaseNum * 1_000_000 / timeBaseDen;
        Int128 ticks = microseconds * TimeSpan.TicksPerMicrosecond;
        return ticks > long.MaxValue ? TimeSpan.MaxValue
            : ticks < long.MinValue ? TimeSpan.MinValue
            : TimeSpan.FromTicks((long)ticks);
    }
}

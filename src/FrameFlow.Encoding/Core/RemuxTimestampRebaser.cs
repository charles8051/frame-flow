// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Encoding.Core;

/// <summary>Rescaled and rebased packet timestamps in the output stream's time base.</summary>
internal readonly record struct MuxedTimestamps(long Pts, long Dts, long Duration);

/// <summary>Per-stream monotonic DTS state for lossless stream-copy remuxing.</summary>
internal readonly record struct RemuxStreamState(long? LastOutputDts, long LastOutputDuration = 1);

/// <summary>Decision returned by <see cref="TrimWindowFilter.Decide"/> for a demuxed packet.</summary>
internal enum TrimWindowAction
{
    /// <summary>Skip this packet and continue reading.</summary>
    Skip,

    /// <summary>Write this packet to the output muxer.</summary>
    Write,

    /// <summary>Packet is at or past the exclusive end timestamp; caller may skip or stop.</summary>
    PastEnd,
}

/// <summary>State tracked by <see cref="TrimWindowFilter"/> across a remux pass.</summary>
internal readonly record struct TrimWindowState(bool Started, TimeSpan? Origin);

/// <summary>
/// Pure timestamp rescaling and monotonic rebasing helpers shared by encoded and stream-copy muxing.
/// Zero IO, zero clock, zero mutable state.
/// </summary>
internal static class RemuxTimestampRebaser
{
    private const int TicksPerSecond = (int)TimeSpan.TicksPerSecond;

    /// <summary>
    /// Rescales a timestamp from <paramref name="srcNum"/>/<paramref name="srcDen"/> to
    /// <paramref name="dstNum"/>/<paramref name="dstDen"/> using 128-bit integer arithmetic with
    /// symmetric round-half-away-from-zero.
    /// </summary>
    public static long RescaleTimestamp(
        long ts,
        int srcNum,
        int srcDen,
        int dstNum,
        int dstDen,
        long noPtsValue = long.MinValue
    )
    {
        if (ts == noPtsValue)
            return ts;
        if (srcNum <= 0 || srcDen <= 0 || dstNum <= 0 || dstDen <= 0)
            return ts;

        var num = (Int128)ts * srcNum * dstDen;
        var den = (Int128)srcDen * dstNum;
        var half = den / 2;
        var rescaled = num >= 0 ? (num + half) / den : (num - half) / den;
        return (long)Int128.Clamp(rescaled, long.MinValue, long.MaxValue);
    }

    /// <summary>Rescales .NET <see cref="TimeSpan"/> ticks into the destination stream time base.</summary>
    public static long RescaleTicksToStream(long ticks, int dstNum, int dstDen) =>
        RescaleTimestamp(ticks, 1, TicksPerSecond, dstNum, dstDen);

    /// <summary>
    /// Rebases a demuxed packet relative to <paramref name="origin"/>, rescales into the output
    /// stream time base, and enforces monotonic DTS and <c>PTS &gt;= DTS</c>.
    /// </summary>
    public static (RemuxStreamState Next, MuxedTimestamps Timestamps) RebasePacket(
        RemuxStreamState state,
        TimeSpan pts,
        bool hasPts,
        TimeSpan dts,
        bool hasDts,
        TimeSpan duration,
        TimeSpan origin,
        int dstNum,
        int dstDen,
        long noPtsValue
    )
    {
        var outDuration =
            duration > TimeSpan.Zero
                ? Math.Max(1L, RescaleTicksToStream(duration.Ticks, dstNum, dstDen))
                : 0L;

        var nextDuration = outDuration > 0 ? outDuration : Math.Max(1L, state.LastOutputDuration);
        if (!hasDts && !hasPts)
        {
            if (state.LastOutputDts is { } lastOnly)
            {
                var nextTs = lastOnly + Math.Max(1L, state.LastOutputDuration);
                return (new RemuxStreamState(nextTs, nextDuration), new MuxedTimestamps(nextTs, nextTs, outDuration));
            }
            return (new RemuxStreamState(null, nextDuration), new MuxedTimestamps(noPtsValue, noPtsValue, outDuration));
        }

        var dtsTicks = hasDts ? (dts - origin).Ticks : (pts - origin).Ticks;
        var ptsTicks = hasPts ? (pts - origin).Ticks : dtsTicks;

        var outDts = RescaleTicksToStream(dtsTicks, dstNum, dstDen);
        var outPts = hasPts ? RescaleTicksToStream(ptsTicks, dstNum, dstDen) : outDts;

        if (state.LastOutputDts is { } prev && outDts <= prev)
            outDts = prev + 1;

        if (outPts < outDts)
            outPts = outDts;

        return (new RemuxStreamState(outDts, nextDuration), new MuxedTimestamps(outPts, outDts, outDuration));
    }
}

/// <summary>
/// Pure packet admission filter for keyframe-aligned lossless remux trimming.
/// </summary>
internal static class TrimWindowFilter
{
    public static (TrimWindowState Next, TrimWindowAction Action) Decide(
        TrimWindowState state,
        TimeSpan? start,
        TimeSpan? end,
        bool hasVideo,
        bool isVideoStream,
        bool isKeyFrame,
        TimeSpan packetTime,
        bool hasPacketTime
    )
    {
        if (end is { } endTime && hasPacketTime && packetTime >= endTime)
            return (state, TrimWindowAction.PastEnd);

        if (!state.Started)
        {
            if (start is { } startTime && (!hasPacketTime || packetTime < startTime))
                return (state, TrimWindowAction.Skip);

            if (hasVideo && !(isVideoStream && isKeyFrame))
                return (state, TrimWindowAction.Skip);

            var origin = hasPacketTime ? packetTime : (start ?? TimeSpan.Zero);
            return (new TrimWindowState(Started: true, Origin: origin), TrimWindowAction.Write);
        }

        if (hasPacketTime && state.Origin is { } latched && packetTime < latched)
            return (state, TrimWindowAction.Skip);

        return (state, TrimWindowAction.Write);
    }
}

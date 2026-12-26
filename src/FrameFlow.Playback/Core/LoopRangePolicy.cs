// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;

namespace FrameFlow.Playback.Core;

/// <summary>Outcome of resolving requested A/B loop endpoints against the active item duration.</summary>
internal readonly record struct LoopRangeResolution(
    bool IsSuccess,
    LoopRange? Range,
    string? ErrorMessage
);

/// <summary>
/// Pure validation and trigger rules for live A/B loop ranges on <c>IMediaTransport</c>.
/// Zero IO, zero clock, zero mutable state.
/// </summary>
internal static class LoopRangePolicy
{
    /// <summary>
    /// Validates caller bounds and resolves optional open-ended loop endpoints against
    /// <paramref name="mediaDuration"/>.
    /// </summary>
    public static LoopRangeResolution Resolve(
        TimeSpan? start,
        TimeSpan? end,
        TimeSpan mediaDuration
    )
    {
        if (start is null && end is null)
            return new LoopRangeResolution(true, null, null);

        if (start is { } s && s < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(start), s, "Loop start must be non-negative.");
        if (end is { } e)
        {
            if (e <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(end), e, "Loop end must be positive.");
            if (start is { } st && e <= st)
                throw new ArgumentOutOfRangeException(nameof(end), e, "Loop end must be after start.");
        }

        if (start is { } onlyStart && end is null)
        {
            if (mediaDuration <= TimeSpan.Zero)
            {
                return new LoopRangeResolution(
                    false,
                    null,
                    "Cannot set an open-ended loop range when media duration is unknown."
                );
            }
            if (onlyStart >= mediaDuration)
            {
                return new LoopRangeResolution(
                    false,
                    null,
                    "Loop range start must be before media duration."
                );
            }
            return new LoopRangeResolution(true, new LoopRange(onlyStart, mediaDuration), null);
        }

        if (start is null && end is { } onlyEnd)
        {
            if (mediaDuration > TimeSpan.Zero && onlyEnd > mediaDuration)
            {
                return new LoopRangeResolution(
                    false,
                    null,
                    "Loop range end must not exceed media duration."
                );
            }
            return new LoopRangeResolution(true, new LoopRange(TimeSpan.Zero, onlyEnd), null);
        }

        var resolvedStart = start!.Value;
        var resolvedEnd = end!.Value;
        if (mediaDuration > TimeSpan.Zero)
        {
            if (resolvedStart >= mediaDuration)
            {
                return new LoopRangeResolution(
                    false,
                    null,
                    "Loop range start must be before media duration."
                );
            }
            if (resolvedEnd > mediaDuration)
            {
                return new LoopRangeResolution(
                    false,
                    null,
                    "Loop range end must not exceed media duration."
                );
            }
        }

        return new LoopRangeResolution(true, new LoopRange(resolvedStart, resolvedEnd), null);
    }

    /// <summary>
    /// Returns <see langword="true"/> when setting <paramref name="range"/> should immediately seek
    /// to <see cref="LoopRange.Start"/> because the player sits outside the interval.
    /// </summary>
    public static bool ShouldSeekToStartOnSet(
        LoopRange? range,
        PlaybackState state,
        TimeSpan currentPosition
    ) =>
        range is { } ab
        && state is PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Ended
        && !ab.Contains(currentPosition);

    /// <summary>
    /// Returns <see langword="true"/> when a position tick crossing <see cref="LoopRange.End"/>
    /// should trigger a loop seek back to <see cref="LoopRange.Start"/>.
    /// </summary>
    public static bool ShouldLoopOnTick(
        LoopRange? range,
        PlaybackState state,
        TimeSpan position,
        bool seekInFlight
    ) =>
        range is { } ab
        && state == PlaybackState.Playing
        && !seekInFlight
        && position >= ab.End;
}

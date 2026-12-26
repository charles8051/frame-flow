// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Playback;

namespace FrameFlow.Playback.Core;

/// <summary>
/// The start and optional exclusive end of one playable item in its source's timeline (#813).
/// </summary>
internal readonly record struct ClipSpan(TimeSpan Start, TimeSpan? End)
{
    /// <summary>A span covering the full source from zero to end.</summary>
    public static ClipSpan Full => new(TimeSpan.Zero, null);

    /// <summary>Creates a span from <paramref name="clip"/>.</summary>
    public static ClipSpan From(MediaClip clip) => new(clip.Start, clip.End);

    /// <summary>Creates a span from <paramref name="item"/>.</summary>
    public static ClipSpan From(PlaylistItem item) => new(item.Start, item.End);

    /// <summary>
    /// Where the item stops in the source's timeline: <see cref="End"/> when it falls before a
    /// known <paramref name="sourceDuration"/>, otherwise <paramref name="sourceDuration"/> (zero
    /// when unknown).
    /// </summary>
    public TimeSpan EffectiveEnd(TimeSpan sourceDuration) =>
        End is { } end && (sourceDuration <= TimeSpan.Zero || end < sourceDuration)
            ? end
            : sourceDuration;

    /// <summary>
    /// The item's playable duration against <paramref name="sourceDuration"/>, never negative.
    /// </summary>
    public TimeSpan EffectiveDuration(TimeSpan sourceDuration)
    {
        var end = EffectiveEnd(sourceDuration);
        return end > Start ? end - Start : TimeSpan.Zero;
    }
}

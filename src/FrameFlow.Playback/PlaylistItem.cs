// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback;

/// <summary>
/// One place in a playlist player's queue: a source with an identity of its own.
/// </summary>
/// <remarks>
/// <para>
/// The player creates items, and they compare by reference. The same source added twice is two
/// items, so a caller can jump to or remove one of them without naming it by position.
/// </para>
/// <para>
/// The constructor is public so a caller can build one for a test double or a decorator over
/// <c>IMediaPlayer</c> (#318). An item built that way belongs to no player, and reference
/// equality is what says so: <c>JumpToAsync</c> and <c>RemoveAsync</c> refuse it with a failed
/// <see cref="Result"/>, exactly as they refuse an item another player owns.
/// </para>
/// </remarks>
public sealed class PlaylistItem
{
    /// <summary>Creates an item over <paramref name="source"/>, belonging to no player.</summary>
    public PlaylistItem(IMediaSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Clip = new MediaClip(source);
    }

    /// <summary>
    /// Creates an item that plays <paramref name="clip"/> from its start, belonging to no player.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="clip"/> has no source.</exception>
    public PlaylistItem(MediaClip clip)
    {
        if (clip.Source is null)
            throw new ArgumentException("The clip has no source.", nameof(clip));
        Clip = clip;
    }

    /// <summary>The underlying clip this item plays (#813).</summary>
    internal MediaClip Clip { get; }

    /// <summary>The item's start/end span in the source's timeline (#813).</summary>
    internal ClipSpan Span => ClipSpan.From(Clip);

    /// <summary>The source this item plays.</summary>
    public IMediaSource Source => Clip.Source;

    /// <summary>
    /// Where the item starts, in the source's time. The item opens here, and a loop or a replay of
    /// it returns here. Zero for an item created from a source alone.
    /// </summary>
    public TimeSpan Start => Clip.Start;

    /// <summary>
    /// Where the item stops, in the source's time, exclusive, or null to play to the end of the
    /// source. See <see cref="MediaClip.End"/>.
    /// </summary>
    public TimeSpan? End => Clip.End;

    /// <inheritdoc/>
    public override string ToString() =>
        Start == TimeSpan.Zero ? Source.DisplayName : $"{Source.DisplayName} @ {Start}";
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Playback;

/// <summary>
/// What a session is presenting, read as one value. The controller's loop-stall fold needs the
/// repeat expectation and the item together, and reading them as two properties lets the session
/// advance in between — producing a verdict about one item and an attribution naming another.
/// </summary>
/// <param name="ExpectsRepeat">
/// Whether the session expects its current item to repeat at its end. The stall watchdog is
/// eligible only while this is <see langword="true"/>.
/// </param>
/// <param name="CurrentItem">
/// The item that has <b>started</b>, or <see langword="null"/> when the session presents none. It
/// is the started item rather than the one an advance has taken, because that is what is on
/// screen, and a stall is about what is on screen.
/// </param>
/// <remarks>
/// <para>
/// It is a reference type so that one write publishes the whole pair. A struct field would be
/// written in parts, and a reader could take the repeat expectation from one instant and the item
/// from another — which is the mismatch this type exists to prevent.
/// </para>
/// <para>
/// A session builds it once per state change, after its queue has been committed, from that
/// committed queue and its own state. A session that presents no queue of its own uses
/// <see cref="Empty"/>.
/// </para>
/// </remarks>
internal sealed record SessionPresentation(
    bool ExpectsRepeat,
    PlaylistItem? CurrentItem,
    TimeSpan EffectiveEnd = default,
    TimeSpan ItemDuration = default
)
{
    /// <summary>Nothing is presenting, and no repeat is expected.</summary>
    public static SessionPresentation Empty { get; } = new(false, null);

    /// <summary>Creates a presentation snapshot with clip bounds derived once from <paramref name="slot"/>.</summary>
    public static SessionPresentation Create(bool expectsRepeat, PlaylistItem? reported, PlaylistItemSlot? slot)
    {
        if (reported is null || slot is null || !ReferenceEquals(slot.Item, reported))
            return new(expectsRepeat, reported);
        return new(expectsRepeat, reported, reported.Span.EffectiveEnd(slot.Duration), reported.Span.EffectiveDuration(slot.Duration));
    }

    /// <summary>Returns <see cref="EffectiveEnd"/> when known, otherwise <paramref name="fallbackDuration"/>.</summary>
    public TimeSpan ResolveEffectiveEnd(TimeSpan fallbackDuration) =>
        EffectiveEnd > TimeSpan.Zero ? EffectiveEnd : fallbackDuration;

    /// <summary>Returns <paramref name="item"/>'s clipped duration against <paramref name="sourceDuration"/> when positive, otherwise <paramref name="sourceDuration"/>.</summary>
    public static TimeSpan ResolveItemDuration(PlaylistItem? item, TimeSpan sourceDuration) =>
        item is not null && item.Span.EffectiveDuration(sourceDuration) is var d && d > TimeSpan.Zero ? d : sourceDuration;
}

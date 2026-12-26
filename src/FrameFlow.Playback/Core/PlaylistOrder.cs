// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FrameFlow.Media;

namespace FrameFlow.Playback.Core;

/// <summary>
/// Pure, deterministic shuffle ordering helpers for <see cref="PlaylistQueue"/>.
/// Zero IO, zero clock, zero shared mutable state.
/// </summary>
internal static class PlaylistShuffle
{
    private const ulong Gamma = 0x9E3779B97F4A7C15UL;

    /// <summary>
    /// Advances a shuffle seed deterministically via one SplitMix64 mixing step.
    /// </summary>
    public static int NextSeed(int seed) =>
        unchecked((int)SplitMix64(unchecked((ulong)(uint)seed + Gamma)));

    /// <summary>
    /// Builds a deterministic permutation of <paramref name="playlist"/> using Fisher-Yates driven
    /// by <paramref name="seed"/>.
    /// </summary>
    /// <param name="playlist">The items to permute.</param>
    /// <param name="seed">The seed driving the permutation.</param>
    /// <param name="pinFirst">
    /// If non-null and present in <paramref name="playlist"/> (by reference), placed at index 0.
    /// </param>
    /// <param name="avoidFirst">
    /// If <paramref name="pinFirst"/> is null, the playlist has at least two items, and this item
    /// lands at index 0 (by reference), swapped with index 1 to avoid back-to-back repeats across
    /// a wrap.
    /// </param>
    public static ImmutableList<PlaylistItem> BuildOrder(
        ImmutableList<PlaylistItem> playlist,
        int seed,
        PlaylistItem? pinFirst = null,
        PlaylistItem? avoidFirst = null
    )
    {
        if (playlist.IsEmpty)
            return [];

        var items = new PlaylistItem[playlist.Count];
        playlist.CopyTo(items);

        var state = (ulong)(uint)seed;
        for (var i = items.Length - 1; i > 0; i--)
        {
            state = unchecked(state + Gamma);
            var j = (int)(SplitMix64(state) % (ulong)(i + 1));
            (items[i], items[j]) = (items[j], items[i]);
        }

        if (pinFirst is not null)
        {
            var index = FindReference(items, pinFirst);
            if (index > 0)
                (items[0], items[index]) = (items[index], items[0]);
        }
        else if (
            avoidFirst is not null
            && items.Length > 1
            && ReferenceEquals(items[0], avoidFirst)
        )
        {
            (items[0], items[1]) = (items[1], items[0]);
        }

        return [.. items];
    }

    /// <summary>
    /// Builds a shuffle order that preserves the already-played prefix before
    /// <paramref name="cursor"/> and deterministically shuffles the remaining items.
    /// </summary>
    public static ImmutableList<PlaylistItem> BuildOrderForRemaining(
        ImmutableList<PlaylistItem> playlist,
        int seed,
        int cursor
    )
    {
        if (playlist.IsEmpty)
            return [];

        if (cursor <= 0 || cursor >= playlist.Count)
            return BuildOrder(playlist, seed);

        var played = playlist.GetRange(0, cursor);
        var remaining = BuildOrder(playlist.GetRange(cursor, playlist.Count - cursor), seed);
        return played.AddRange(remaining);
    }

    private static int FindReference(PlaylistItem[] items, PlaylistItem target)
    {
        for (var i = 0; i < items.Length; i++)
        {
            if (ReferenceEquals(items[i], target))
                return i;
        }

        return -1;
    }

    private static ulong SplitMix64(ulong x)
    {
        x = unchecked((x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL);
        x = unchecked((x ^ (x >> 27)) * 0x94D049BB133111EBUL);
        return x ^ (x >> 31);
    }
}

/// <summary>
/// Pure cursor and backward-navigation rules for <see cref="PlaylistQueue"/>.
/// </summary>
internal static class PlaylistOrder
{
    /// <summary>
    /// Computes the updated playlist gap cursor after moving an item from
    /// <paramref name="oldIndex"/> to <paramref name="targetIndex"/>.
    /// </summary>
    public static int CursorAfterMove(
        int oldIndex,
        int targetIndex,
        int currentCursor,
        int playlistCount,
        bool movedIsCurrent,
        int? currentIndexInResult
    )
    {
        if (playlistCount <= 0)
            return 0;

        if (movedIsCurrent && currentIndexInResult is { } currentIdx)
            return Math.Clamp(currentIdx + 1, 0, playlistCount);

        var cursor = currentCursor;
        if (oldIndex < cursor && targetIndex >= cursor)
            cursor--;
        else if (oldIndex >= cursor && targetIndex < cursor)
            cursor++;

        return Math.Clamp(cursor, 0, playlistCount);
    }

    /// <summary>
    /// Selects the item that <c>SkipToPreviousAsync</c> should jump to, or <see langword="null"/>
    /// when there is no previous item in <paramref name="order"/>.
    /// </summary>
    public static PlaylistItem? PreviousTarget(
        ImmutableList<PlaylistItem> order,
        int cursor,
        PlaylistItem? current,
        bool currentRemoved,
        RepeatMode repeat
    )
    {
        if (order.IsEmpty)
            return null;

        if (current is not null && !currentRemoved)
        {
            var currentIndex = FindReference(order, current);
            if (currentIndex >= 0)
            {
                if (currentIndex > 0)
                    return order[currentIndex - 1];
                return repeat == RepeatMode.All ? order[^1] : null;
            }
        }

        if (cursor > 0 && cursor <= order.Count)
            return order[cursor - 1];

        if (cursor == 0)
            return repeat == RepeatMode.All ? order[^1] : null;

        return null;
    }

    private static int FindReference(ImmutableList<PlaylistItem> items, PlaylistItem target)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], target))
                return i;
        }

        return -1;
    }

    /// <summary>
    /// Maps the active cursor back to an index in <paramref name="playlist"/> (or
    /// <c>playlist.Count</c> at the end of a pass).
    /// </summary>
    public static int EffectiveResumeIndex(
        ImmutableList<PlaylistItem> playlist,
        int cursor,
        bool isShuffled,
        ImmutableList<PlaylistItem> shuffleOrder,
        int shuffleCursor
    )
    {
        if (!isShuffled)
            return cursor;
        if (shuffleCursor >= shuffleOrder.Count)
            return playlist.Count;
        var nextIndex = FindReference(playlist, shuffleOrder[shuffleCursor]);
        return nextIndex >= 0 ? nextIndex : playlist.Count;
    }
}

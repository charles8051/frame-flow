// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using CsCheck;
using FrameFlow.Media;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

public sealed class PlaylistOrderTests
{
    private static PlaylistItem[] Items(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new PlaylistItem(new MediaSource { DisplayName = $"item-{i}" }))];

    [Fact]
    public void BuildOrder_IsDeterministicPermutation()
    {
        Gen.Select(Gen.Int[0, 12], Gen.Int)
            .Sample((count, seed) =>
            {
                var items = ImmutableList.CreateRange(Items(count));
                var first = PlaylistShuffle.BuildOrder(items, seed);
                var second = PlaylistShuffle.BuildOrder(items, seed);

                Assert.Equal(items.Count, first.Count);
                Assert.True(first.SequenceEqual(second, ReferenceEqualityComparer.Instance));
                Assert.True(
                    items.All(item => first.Count(x => ReferenceEquals(x, item)) == 1)
                );
            });
    }

    [Fact]
    public void BuildOrder_HonorsPinFirst()
    {
        Gen.Select(Gen.Int[1, 10], Gen.Int, Gen.Int[0, 9])
            .Sample((count, seed, rawPin) =>
            {
                var items = ImmutableList.CreateRange(Items(count));
                var pin = items[rawPin % count];
                var order = PlaylistShuffle.BuildOrder(items, seed, pinFirst: pin);

                Assert.Same(pin, order[0]);
                Assert.Equal(items.Count, order.Count);
                Assert.True(items.All(item => order.Count(x => ReferenceEquals(x, item)) == 1));
            });
    }

    [Fact]
    public void BuildOrder_AvoidsFirstWhenMultipleItems()
    {
        Gen.Select(Gen.Int[2, 10], Gen.Int, Gen.Int[0, 9])
            .Sample((count, seed, rawAvoid) =>
            {
                var items = ImmutableList.CreateRange(Items(count));
                var avoid = items[rawAvoid % count];
                var order = PlaylistShuffle.BuildOrder(items, seed, avoidFirst: avoid);

                Assert.NotSame(avoid, order[0]);
                Assert.Equal(items.Count, order.Count);
            });
    }

    [Fact]
    public void CursorAfterMove_StaysInBounds_AndFollowsMovedCurrent()
    {
        Gen.Select(Gen.Int[1, 10], Gen.Int[0, 9], Gen.Int[0, 9], Gen.Int[0, 10], Gen.Bool)
            .Sample((count, rawOld, rawTarget, rawCursor, movedIsCurrent) =>
            {
                var oldIndex = rawOld % count;
                var targetIndex = rawTarget % count;
                var cursor = rawCursor % (count + 1);
                var result = PlaylistOrder.CursorAfterMove(
                    oldIndex,
                    targetIndex,
                    cursor,
                    count,
                    movedIsCurrent,
                    movedIsCurrent ? targetIndex : null
                );

                Assert.InRange(result, 0, count);
                if (movedIsCurrent)
                    Assert.Equal(targetIndex + 1, result);
            });
    }

    [Fact]
    public void Move_ReordersPlaylist_PreservesGapCursor_AndFollowsCurrent()
    {
        var items = Items(4);
        var queue = PlaylistQueue.Create(items, RepeatMode.Off);
        (queue, _) = queue.TakeStart(); // Current = 0, Cursor = 1
        (queue, _) = queue.DecideNext(PlaylistAdvance.EndOfStream); // Current = 1, Cursor = 2

        // Move item before cursor (0) past cursor (3): [1, 2, 3, 0], Cursor = 1 (still before 2).
        var (afterBeforeToAfter, moved, found) = queue.Move(items[0], 3);
        Assert.True(moved);
        Assert.True(found);
        Assert.Equal([items[1], items[2], items[3], items[0]], afterBeforeToAfter.Playlist);
        Assert.Equal(1, afterBeforeToAfter.Cursor);

        // Move item after cursor (2) before cursor (0): [2, 1, 3, 0], Cursor = 2 (still before 3).
        var (afterAfterToBefore, moved2, _) = afterBeforeToAfter.Move(items[2], 0);
        Assert.True(moved2);
        Assert.Equal([items[2], items[1], items[3], items[0]], afterAfterToBefore.Playlist);
        Assert.Equal(2, afterAfterToBefore.Cursor);

        // Move current item (1) to end (3): Cursor follows it to count (4).
        var (afterMoveCurrent, moved3, _) = afterAfterToBefore.Move(items[1], 3);
        Assert.True(moved3);
        Assert.Equal([items[2], items[3], items[0], items[1]], afterMoveCurrent.Playlist);
        Assert.Equal(4, afterMoveCurrent.Cursor);

        // No-op move does not bump revision.
        var (same, movedSame, foundSame) = afterMoveCurrent.Move(items[1], 3);
        Assert.False(movedSame);
        Assert.True(foundSame);
        Assert.Equal(afterMoveCurrent.Revision, same.Revision);

        // Foreign item returns not found.
        var foreign = Items(1)[0];
        var (_, movedForeign, foundForeign) = afterMoveCurrent.Move(foreign, 0);
        Assert.False(movedForeign);
        Assert.False(foundForeign);

        // Out-of-range target index throws.
        Assert.Throws<ArgumentOutOfRangeException>(() => afterMoveCurrent.Move(items[0], 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => afterMoveCurrent.Move(items[0], -1));
    }

    [Fact]
    public void RequestSkipPrevious_HandlesLinearWrapSingleOneShotAndShuffle()
    {
        var items = Items(3);

        // At first item with RepeatMode.Off -> no previous.
        var off = PlaylistQueue.Create(items, RepeatMode.Off);
        (off, _) = off.TakeStart(); // items[0]
        var (_, res0) = off.RequestSkipPrevious();
        Assert.Equal(JumpRequest.NotInPlayer, res0);

        // At first item with RepeatMode.All -> wraps to last.
        var all = PlaylistQueue.Create(items, RepeatMode.All);
        (all, _) = all.TakeStart(); // items[0]
        var (allJump, resWrap) = all.RequestSkipPrevious();
        Assert.Equal(JumpRequest.Pending, resWrap);
        Assert.Same(items[2], allJump.PendingJump);

        // Linear move back from items[1] -> items[0].
        (off, _) = off.DecideNext(PlaylistAdvance.EndOfStream); // items[1]
        var (back, resBack) = off.RequestSkipPrevious();
        Assert.Equal(JumpRequest.Pending, resBack);
        Assert.Same(items[0], back.PendingJump);

        // Single item under RepeatMode.All -> AlreadyCurrent.
        var single = PlaylistQueue.Create(items[..1], RepeatMode.All);
        (single, _) = single.TakeStart();
        var (_, resSingle) = single.RequestSkipPrevious();
        Assert.Equal(JumpRequest.AlreadyCurrent, resSingle);

        // One-shot item playing after items[0] -> jumps back to items[0].
        var oneShot = Items(1)[0];
        var withNext = off.SetNext(oneShot); // Cursor is 2 (past items[1])
        (withNext, _) = withNext.DecideNext(PlaylistAdvance.EndOfStream); // plays oneShot
        var (fromOneShot, resOneShot) = withNext.RequestSkipPrevious();
        Assert.Equal(JumpRequest.Pending, resOneShot);
        Assert.Same(items[1], fromOneShot.PendingJump);

        // Shuffled previous follows ShuffleOrder, not Playlist order.
        var shuffled = PlaylistQueue.Create(items, RepeatMode.Off).SetShuffle(true, seed: 42);
        (shuffled, var firstShuffled) = shuffled.TakeStart();
        (shuffled, var secondShuffled) = shuffled.DecideNext(PlaylistAdvance.EndOfStream);
        Assert.NotSame(firstShuffled, secondShuffled.Item);
        var (shuffledBack, resShuffled) = shuffled.RequestSkipPrevious();
        Assert.Equal(JumpRequest.Pending, resShuffled);
        Assert.Same(firstShuffled, shuffledBack.PendingJump);
    }

    [Fact]
    public void SetShuffle_PinsCurrent_HandlesAddRemoveWrapAndDisable()
    {
        var items = Items(4);
        var queue = PlaylistQueue.Create(items, RepeatMode.All);
        (queue, _) = queue.TakeStart(); // items[0]
        (queue, var second) = queue.DecideNext(PlaylistAdvance.EndOfStream); // items[1]

        // Enable shuffle pins current item at index 0 and sets ShuffleCursor = 1.
        queue = queue.SetShuffle(true, seed: 123);
        Assert.True(queue.IsShuffled);
        Assert.Same(second.Item, queue.ShuffleOrder[0]);
        Assert.Equal(1, queue.ShuffleCursor);

        // Add appends to both Playlist and ShuffleOrder.
        var added = Items(1)[0];
        queue = queue.Add(added);
        Assert.Contains(added, queue.ShuffleOrder);
        Assert.Equal(queue.Playlist.Count, queue.ShuffleOrder.Count);

        // Remove drops from both and keeps ShuffleCursor valid.
        var (afterRemove, removed) = queue.Remove(added);
        Assert.True(removed);
        Assert.DoesNotContain(added, afterRemove.ShuffleOrder);
        queue = afterRemove;

        // Play through the remaining items of the pass and wrap into a new shuffled pass without repeating last item.
        PlaylistItem? last = queue.Current;
        var seen = new List<PlaylistItem> { last! };
        for (var i = 0; i < queue.Playlist.Count - 1; i++)
        {
            (queue, var step) = queue.DecideNext(PlaylistAdvance.EndOfStream);
            Assert.False(step.Wrapped);
            seen.Add(step.Item!);
            last = step.Item;
        }
        Assert.Equal(queue.Playlist.Count, seen.Distinct(ReferenceEqualityComparer.Instance).Count());

        (queue, var wrapped) = queue.DecideNext(PlaylistAdvance.EndOfStream);
        Assert.True(wrapped.Wrapped);
        Assert.NotSame(last, wrapped.Item);

        // Disable shuffle restores cursor right after Current in Playlist order.
        var expectedResume = queue.Playlist.IndexOf(wrapped.Item!) + 1;
        var unshuffled = queue.SetShuffle(false, seed: 0);
        Assert.False(unshuffled.IsShuffled);
        Assert.Empty(unshuffled.ShuffleOrder);
        Assert.Equal(expectedResume, unshuffled.Cursor);
        Assert.False(unshuffled.Snapshot().IsShuffled);

        // Disabling when already unshuffled is a no-op (no revision bump).
        var unshuffledAgain = unshuffled.SetShuffle(false, seed: 0);
        Assert.Equal(unshuffled.Revision, unshuffledAgain.Revision);
    }

    [Fact]
    public void Replace_WhileShuffled_PinsFirstItemAndBuildsNewShuffle()
    {
        var initial = Items(3);
        var replacement = Items(4);
        var queue = PlaylistQueue.Create(initial, RepeatMode.All).SetShuffle(true, seed: 7);

        var replaced = queue.Replace(replacement);
        Assert.True(replaced.IsShuffled);
        Assert.Same(replacement[0], replaced.PendingJump);
        Assert.Same(replacement[0], replaced.ShuffleOrder[0]);
        Assert.Equal(replacement.Length, replaced.ShuffleOrder.Count);
        Assert.Equal(0, replaced.ShuffleCursor);
    }

    [Fact]
    public void ToggleShuffle_DuringOneShotItem_PreservesPassPositionAndSnapshotResumeIndex()
    {
        var items = Items(4);
        var queue = PlaylistQueue.Create(items, RepeatMode.Off);
        (queue, _) = queue.TakeStart(); // items[0], Cursor = 1
        var oneShot = Items(1)[0];
        queue = queue.SetNext(oneShot);
        (queue, var currentOneShot) = queue.DecideNext(PlaylistAdvance.EndOfStream);
        Assert.Same(oneShot, currentOneShot.Item);

        // Enabling shuffle during a one-shot item keeps items[0] before ShuffleCursor and shuffles only the remainder.
        var shuffled = queue.SetShuffle(true, seed: 55);
        Assert.Equal(1, shuffled.ShuffleCursor);
        Assert.Same(items[0], shuffled.ShuffleOrder[0]);
        var nextShuffled = shuffled.ShuffleOrder[shuffled.ShuffleCursor];
        Assert.NotSame(items[0], nextShuffled);

        // Snapshot.ResumeIndex points to the next shuffled item in Playlist.
        var snap = shuffled.Snapshot();
        Assert.True(snap.IsShuffled);
        Assert.Equal(shuffled.Playlist.IndexOf(nextShuffled), snap.ResumeIndex);

        // Disabling shuffle during a one-shot item maps ShuffleOrder[ShuffleCursor] back to its Playlist index.
        var unshuffled = shuffled.SetShuffle(false, seed: 0);
        Assert.Equal(unshuffled.Playlist.IndexOf(nextShuffled), unshuffled.Cursor);

        // Disabling shuffle before anything has started resets Cursor to 0.
        var freshShuffled = PlaylistQueue.Create(items, RepeatMode.Off).SetShuffle(true, seed: 11);
        Assert.Equal(
            freshShuffled.Playlist.IndexOf(freshShuffled.ShuffleOrder[0]),
            freshShuffled.Snapshot().ResumeIndex
        );
        Assert.Equal(0, freshShuffled.SetShuffle(false, seed: 0).Cursor);
    }
}

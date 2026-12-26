// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Playback;

namespace FrameFlow.Player.Tests;

public sealed class PlaylistNavigationAndShuffleTests
{
    private static IMediaSource Source(string name) => new MediaSource { DisplayName = name };

    private static PlaylistMediaPlayerCore NewPlayer(
        PlaybackState state,
        RepeatMode repeat,
        out PlaylistCoordinator coordinator,
        params IMediaSource[] sources
    )
    {
        coordinator = new PlaylistCoordinator(sources, repeat);
        return new PlaylistMediaPlayerCore(
            new PlaylistPlayerQueueTests.StubController { State = state },
            coordinator,
            audioSink: null
        );
    }

    [Fact]
    public async Task SkipToPreviousAsync_NavigatesBackward_AndRefusesWhenNoPrevious()
    {
        await using var player = NewPlayer(
            PlaybackState.Paused,
            RepeatMode.Off,
            out var coordinator,
            Source("a"),
            Source("b")
        );

        var jumpPokes = 0;
        coordinator.AttachSession(() => { }, () => jumpPokes++);

        // At start with RepeatMode.Off, no previous item.
        var none = await player.SkipToPreviousAsync();
        Assert.False(none.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, none.Error.Category);
        Assert.Equal(0, jumpPokes);

        // Advance to second item, then skip back.
        _ = coordinator.TakeStart();
        _ = coordinator.DecideNext(PlaylistAdvance.EndOfStream);

        var back = await player.SkipToPreviousAsync();
        Assert.True(back.IsSuccess);
        Assert.Equal(1, jumpPokes);
        Assert.Same(player.GetPlaylist().Playlist[0], player.GetPlaylist().PendingJump);
    }

    [Fact]
    public async Task MoveAsync_ReordersPlaylist_AndRefusesForeignItem()
    {
        await using var player = NewPlayer(
            PlaybackState.Paused,
            RepeatMode.Off,
            out _,
            Source("a"),
            Source("b"),
            Source("c")
        );

        var items = player.GetPlaylist().Playlist;
        var move = await player.MoveAsync(items[2], 0);
        Assert.True(move.IsSuccess);
        Assert.Equal(["c", "a", "b"], player.GetPlaylist().Playlist.Select(i => i.Source.DisplayName));

        var foreign = new PlaylistItem(Source("x"));
        var refuseForeign = await player.MoveAsync(foreign, 0);
        Assert.False(refuseForeign.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, refuseForeign.Error.Category);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => player.MoveAsync(items[0], 9));
    }

    [Fact]
    public async Task SetShuffleAsync_UpdatesSurfaceAndSnapshotDeterministically()
    {
        await using var player = NewPlayer(
            PlaybackState.Paused,
            RepeatMode.All,
            out _,
            Source("a"),
            Source("b"),
            Source("c")
        );

        Assert.False(player.IsShuffled);
        Assert.False(player.GetPlaylist().IsShuffled);

        var enable = await player.SetShuffleAsync(true, seed: 99);
        Assert.True(enable.IsSuccess);
        Assert.True(player.IsShuffled);
        Assert.True(player.GetPlaylist().IsShuffled);

        var disable = await player.SetShuffleAsync(false);
        Assert.True(disable.IsSuccess);
        Assert.False(player.IsShuffled);
        Assert.False(player.GetPlaylist().IsShuffled);
    }

    [Fact]
    public async Task NavigationAndShuffle_RefuseInErrorAndAfterDispose()
    {
        await using var errored = NewPlayer(
            PlaybackState.Error,
            RepeatMode.All,
            out _,
            Source("a"),
            Source("b")
        );
        var item = errored.GetPlaylist().Playlist[0];

        var erroredPrev = await errored.SkipToPreviousAsync();
        var erroredMove = await errored.MoveAsync(item, 1);
        var erroredShuffle = await errored.SetShuffleAsync(true, seed: 1);

        Assert.False(erroredPrev.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, erroredPrev.Error!.Category);
        Assert.False(erroredMove.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, erroredMove.Error!.Category);
        Assert.False(erroredShuffle.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, erroredShuffle.Error!.Category);

        var disposed = NewPlayer(PlaybackState.Paused, RepeatMode.All, out _, Source("a"), Source("b"));
        var dItem = disposed.GetPlaylist().Playlist[0];
        await disposed.DisposeAsync();

        var disposedPrev = await disposed.SkipToPreviousAsync();
        var disposedMove = await disposed.MoveAsync(dItem, 1);
        var disposedShuffle = await disposed.SetShuffleAsync(true, seed: 1);

        Assert.False(disposedPrev.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, disposedPrev.Error!.Category);
        Assert.False(disposedMove.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, disposedMove.Error!.Category);
        Assert.False(disposedShuffle.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, disposedShuffle.Error!.Category);
    }
}

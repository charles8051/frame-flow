// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Diagnostics;

namespace FrameFlow.Player.Tests;

public sealed class LoopRangeTests
{
    private sealed class Subject<T> : IObservable<T>, IDisposable
    {
        private readonly List<IObserver<T>> _observers = [];

        public IDisposable Subscribe(IObserver<T> observer)
        {
            _observers.Add(observer);
            return new Sub(() => _observers.Remove(observer));
        }

        public void OnNext(T value)
        {
            foreach (var o in _observers.ToArray())
                o.OnNext(value);
        }

        public void Dispose()
        {
            foreach (var o in _observers.ToArray())
                o.OnCompleted();
            _observers.Clear();
        }

        private sealed class Sub(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }

    private sealed class FakeController : IPlaybackController
    {
        public PlaybackState State { get; set; } = PlaybackState.Playing;
        public TimeSpan Position { get; set; } = TimeSpan.FromSeconds(3);
        public TimeSpan Duration { get; set; } = TimeSpan.FromSeconds(10);
        public List<TimeSpan> Seeks { get; } = [];
        public Result SeekResult { get; set; } = Result.Ok();
        public Func<TimeSpan, CancellationToken, Task<Result>>? OnSeekAsync { get; set; }
        public Subject<TimeSpan> Ticks { get; } = new();

        public Task<Result> LoadAsync(IMediaSource source, CancellationToken ct = default) => Task.FromResult(Result.Ok());
        public Task<Result> UnloadAsync(CancellationToken ct = default) => Task.FromResult(Result.Ok());
        public Task<Result> PlayAsync(CancellationToken ct = default) => Task.FromResult(Result.Ok());
        public Task<Result> PauseAsync(CancellationToken ct = default) => Task.FromResult(Result.Ok());
        public Task<Result> SeekAsync(TimeSpan position, CancellationToken ct = default)
        {
            Seeks.Add(position);
            if (OnSeekAsync is not null)
                return OnSeekAsync(position, ct);
            if (SeekResult.IsSuccess)
                Position = position;
            return Task.FromResult(SeekResult);
        }
        public Task<Result<FrameLanding>> SeekToFrameAsync(TimeSpan position, CancellationToken ct = default) => Task.FromResult(Result<FrameLanding>.Ok(default));
        public Task<Result<FrameLanding>> StepAsync(StepDirection direction, CancellationToken ct = default) => Task.FromResult(Result<FrameLanding>.Ok(default));
        public Task<Result> SetRepeatModeAsync(RepeatMode mode, CancellationToken ct = default) => Task.FromResult(Result.Ok());
        public SeekState SeekingState => SeekState.NotSeeking;
        public RepeatMode RepeatMode => RepeatMode.Off;
        public bool IsActivelyPresenting => State == PlaybackState.Playing;
        public MediaInfo? MediaInfo => null;
        public IObservable<StateTransition<PlaybackState>> PlaybackStateChanged { get; } = new Subject<StateTransition<PlaybackState>>();
        public IObservable<StateTransition<SeekState>> SeekStateChanged { get; } = new Subject<StateTransition<SeekState>>();
        public IObservable<StateTransition<RepeatMode>> RepeatModeChanged { get; } = new Subject<StateTransition<RepeatMode>>();
        public IObservable<LoopRestarted> LoopRestarted { get; } = new Subject<LoopRestarted>();
        public IObservable<PlaylistItemFailed> ItemFailed { get; } = new Subject<PlaylistItemFailed>();
        public IObservable<PlaylistItemLooped> ItemLooped { get; } = new Subject<PlaylistItemLooped>();
        public IObservable<PlaylistItemStalled> ItemStalled { get; } = new Subject<PlaylistItemStalled>();
        public IObservable<LoopStalled> LoopStalled { get; } = new Subject<LoopStalled>();
        public IObservable<TimeSpan> PositionTick => Ticks;
        public IObservable<PlaybackError> ErrorOccurred { get; } = new Subject<PlaybackError>();
        public PlaybackDiagnosticsSnapshot GetDiagnostics() => PlaybackDiagnosticsSnapshot.Empty;
        public ValueTask DisposeAsync()
        {
            Ticks.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static PlaylistMediaPlayerCore NewPlayer(
        out FakeController controller,
        out PlaylistCoordinator coordinator,
        double durationSeconds = 10
    )
    {
        controller = new FakeController { Duration = TimeSpan.FromSeconds(durationSeconds) };
        var source = new MediaSource { DisplayName = "a" };
        coordinator = new PlaylistCoordinator([source], RepeatMode.Off);
        var (item, info) = (coordinator.TakeStart()!, new MediaInfo("mp4", TimeSpan.FromSeconds(durationSeconds), [], []));
        coordinator.ReportCurrent(item, info, wrapped: false);
        return new PlaylistMediaPlayerCore(controller, coordinator, audioSink: null);
    }

    [Fact]
    public async Task SetLoopRangeAsync_SeeksWhenOutside_LoopsOnTick_AndClearsOnTransition()
    {
        await using var player = NewPlayer(out var controller, out var coordinator);
        var changes = new List<LoopRange?>();
        using var _ = player.LoopRangeChanged.Subscribe(changes.Add);

        controller.Position = TimeSpan.FromSeconds(1);
        var set = await player.SetLoopRangeAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        Assert.True(set.IsSuccess);
        Assert.Equal(new LoopRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)), player.LoopRange);
        Assert.Equal([TimeSpan.FromSeconds(2)], controller.Seeks);

        // Duplicate set raises no second event.
        Assert.True((await player.SetLoopRangeAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5))).IsSuccess);
        Assert.Single(changes);

        // Tick before End does not seek; tick at End loops back to Start.
        controller.Ticks.OnNext(TimeSpan.FromSeconds(4.5));
        Assert.Single(controller.Seeks);

        controller.Ticks.OnNext(TimeSpan.FromSeconds(5.1));
        Assert.Equal(2, controller.Seeks.Count);
        Assert.Equal(TimeSpan.FromSeconds(2), controller.Seeks[1]);

        // Paused tick past End does not seek.
        controller.State = PlaybackState.Paused;
        controller.Ticks.OnNext(TimeSpan.FromSeconds(6));
        Assert.Equal(2, controller.Seeks.Count);

        // Transitioning to another item clears the active loop range.
        var next = coordinator.Add(new MediaSource { DisplayName = "b" });
        coordinator.ReportCurrent(next, new MediaInfo("mp4", TimeSpan.FromSeconds(20), [], []), wrapped: false);
        Assert.Null(player.LoopRange);
        Assert.Null(changes[^1]);
    }

    [Fact]
    public async Task SetLoopRangeAsync_RefusesInvalidStateAndFailedSeek_AndCompletesOnDispose()
    {
        var player = NewPlayer(out var controller, out var _unused);
        var completed = false;
        using var _ = player.LoopRangeChanged.Subscribe(new CompleteObserver<LoopRange?>(() => completed = true));

        controller.SeekResult = Result.Fail(ErrorCategory.Source, "seek failed");
        controller.Position = TimeSpan.Zero;
        var failed = await player.SetLoopRangeAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
        Assert.False(failed.IsSuccess);
        Assert.Null(player.LoopRange);

        controller.State = PlaybackState.Error;
        var errored = await player.SetLoopRangeAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
        Assert.False(errored.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, errored.Error!.Category);

        await player.DisposeAsync();
        Assert.True(completed);

        var disposed = await player.SetLoopRangeAsync(null, null);
        Assert.False(disposed.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, disposed.Error!.Category);
    }

    [Fact]
    public async Task SetLoopRangeAsync_DoesNotCommitOntoNextItemWhenTransitionOccursDuringSeek()
    {
        await using var player = NewPlayer(out var controller, out var coordinator);
        var seekEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seekRelease = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Position = TimeSpan.Zero;
        controller.OnSeekAsync = async (_, ct) =>
        {
            seekEntered.SetResult();
            return await seekRelease.Task.WaitAsync(ct);
        };

        var setTask = player.SetLoopRangeAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        await seekEntered.Task;

        var next = coordinator.Add(new MediaSource { DisplayName = "b" });
        coordinator.ReportCurrent(next, new MediaInfo("mp4", TimeSpan.FromSeconds(20), [], []), wrapped: false);

        var setResult = await setTask;

        Assert.False(setResult.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, setResult.Error!.Category);
        Assert.Null(player.LoopRange);
    }

    [Fact]
    public async Task LoopBackSeek_IsCancelledWhenSourceTransitionsInFlight()
    {
        await using var player = NewPlayer(out var controller, out var coordinator);
        controller.Position = TimeSpan.FromSeconds(3);
        Assert.True((await player.SetLoopRangeAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5))).IsSuccess);

        var loopSeekStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loopSeekCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverDone = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.OnSeekAsync = (_, ct) =>
        {
            ct.Register(() => loopSeekCancelled.TrySetResult(true));
            loopSeekStarted.SetResult();
            return neverDone.Task.WaitAsync(ct);
        };

        controller.Ticks.OnNext(TimeSpan.FromSeconds(5.5));
        await loopSeekStarted.Task;

        var next = coordinator.Add(new MediaSource { DisplayName = "b" });
        coordinator.ReportCurrent(next, new MediaInfo("mp4", TimeSpan.FromSeconds(20), [], []), wrapped: false);

        Assert.True(await loopSeekCancelled.Task);
        Assert.Null(player.LoopRange);
    }

    private sealed class CompleteObserver<T>(Action onCompleted) : IObserver<T>
    {
        public void OnCompleted() => onCompleted();
        public void OnError(Exception error) { }
        public void OnNext(T value) { }
    }
}

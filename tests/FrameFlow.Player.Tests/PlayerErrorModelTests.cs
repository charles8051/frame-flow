using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Diagnostics;

namespace FrameFlow.Player.Tests;

/// <summary>
/// Covers the ADR-0069 error model on <see cref="IMediaTransport"/>: transport
/// commands answer in <see cref="Result"/>, and the structured error reaches
/// the caller intact.
/// </summary>
/// <remarks>
/// The wrapper used to translate every failed <see cref="Result"/> into an
/// <see cref="InvalidOperationException"/> whose message read
/// <c>"{op} failed: {Category} — {Message}"</c>. That discarded
/// <see cref="ErrorCategory"/> as a value: a caller who wanted to tell a
/// non-seekable source from a disposed player had to parse the string. These
/// tests pin that the category, the message and the inner exception all survive
/// the layer.
/// </remarks>
public sealed class PlayerErrorModelTests
{
    private static readonly PlaybackError Refusal = new(
        ErrorCategory.InvalidOperation,
        "Cannot seek a non-seekable source.",
        new NotSupportedException("underlying")
    );

    [Fact]
    public async Task Transport_ReturnsOk_WhenTheControllerSucceeds()
    {
        await using var player = NewPlayer(new StubController());

        Assert.True((await player.PlayAsync()).IsSuccess);
        Assert.True((await player.PauseAsync()).IsSuccess);
        Assert.True((await player.SeekAsync(TimeSpan.FromSeconds(1))).IsSuccess);
        Assert.Equal(StubController.Landing, (await player.SeekToFrameAsync(TimeSpan.FromSeconds(1))).Value);
        Assert.Equal(StubController.Landing, (await player.StepAsync(StepDirection.Backward)).Value);
        Assert.True((await player.SetRepeatModeAsync(RepeatMode.One)).IsSuccess);
    }

    [Fact]
    public async Task SeekAsync_ReturnsTheRefusal_RatherThanThrowing()
    {
        await using var player = NewPlayer(new StubController { Failure = Refusal });

        var result = await player.SeekAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.IsSuccess);
        Assert.Same(Refusal, result.Error);
    }

    [Fact]
    public async Task Transport_KeepsTheCategoryAsAValue_NotAFormattedString()
    {
        await using var player = NewPlayer(new StubController { Failure = Refusal });

        var result = await player.PlayAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, result.Error.Category);
        Assert.Equal("Cannot seek a non-seekable source.", result.Error.Message);
        Assert.IsType<NotSupportedException>(result.Error.Inner);
    }

    [Theory]
    [InlineData(nameof(IMediaTransport.PlayAsync))]
    [InlineData(nameof(IMediaTransport.PauseAsync))]
    [InlineData(nameof(IMediaTransport.SeekAsync))]
    [InlineData(nameof(IMediaTransport.SeekToFrameAsync))]
    [InlineData(nameof(IMediaTransport.StepAsync))]
    [InlineData(nameof(IMediaTransport.SetRepeatModeAsync))]
    public async Task EveryTransportCommand_ReportsRefusalTheSameWay(string command)
    {
        await using var player = NewPlayer(new StubController { Failure = Refusal });

        var error = command switch
        {
            nameof(IMediaTransport.PlayAsync) => (await player.PlayAsync()).Error,
            nameof(IMediaTransport.PauseAsync) => (await player.PauseAsync()).Error,
            nameof(IMediaTransport.SeekAsync) => (await player.SeekAsync(TimeSpan.Zero)).Error,
            nameof(IMediaTransport.SeekToFrameAsync) => (await player.SeekToFrameAsync(TimeSpan.Zero)).Error,
            nameof(IMediaTransport.StepAsync) => (await player.StepAsync(StepDirection.Forward)).Error,
            _ => (await player.SetRepeatModeAsync(RepeatMode.All)).Error,
        };

        Assert.Same(Refusal, error);
    }

    [Fact]
    public async Task ErrorOccurred_ForwardsTheControllersStream()
    {
        var controller = new StubController();
        await using var player = NewPlayer(controller);

        PlaybackError? seen = null;
        using var subscription = player.ErrorOccurred.Subscribe(new Capture(e => seen = e));

        // A mid-playback failure, not the answer to any command: the channel
        // IMediaTransport had no way to expose before ADR-0069.
        controller.RaiseError(Refusal);

        Assert.Same(Refusal, seen);
    }

    // ── Playlist player: the coordinator must not run ahead of the controller ──

    [Fact]
    public async Task Playlist_SetRepeatMode_AppliesToTheCoordinator_OnSuccess()
    {
        var coordinator = new PlaylistCoordinator([MediaSource.FromFile("a.mp4")], RepeatMode.Off);
        await using var rig = new ControllerRig(RepeatMode.Off, coordinator: coordinator);

        var result = await rig.Player.SetRepeatModeAsync(RepeatMode.All);

        Assert.True(result.IsSuccess);
        Assert.Equal(RepeatMode.All, rig.Player.RepeatMode);
        Assert.Equal(RepeatMode.All, coordinator.RepeatMode);
    }

    [Fact]
    public async Task Playlist_ConcurrentSetRepeatMode_NeverLeavesCoordinatorAndControllerDisagreeing()
    {
        // #814: previously the wrapper also wrote coordinator.RepeatMode after awaiting the
        // controller on a pool continuation, allowing two overlapping calls to leave them split.
        var coordinator = new PlaylistCoordinator([MediaSource.FromFile("a.mp4")], RepeatMode.Off);
        await using var rig = new ControllerRig(RepeatMode.Off, coordinator: coordinator);

        for (int i = 0; i < 100; i++)
        {
            var t1 = Task.Run(() => rig.Player.SetRepeatModeAsync(RepeatMode.One));
            var t2 = Task.Run(() => rig.Player.SetRepeatModeAsync(RepeatMode.All));
            var results = await Task.WhenAll(t1, t2);

            Assert.All(results, static r => Assert.True(r.IsSuccess));
            Assert.Equal(rig.Player.RepeatMode, coordinator.RepeatMode);
        }
    }

    [Fact]
    public async Task Playlist_SetRepeatMode_LeavesTheCoordinatorAlone_WhenRefused()
    {
        // The coordinator used to be assigned before the controller was asked,
        // so a refused command left the playlist running on a mode the caller
        // was told had failed. The old exception model hid it: the throw
        // unwound past an assignment that had already happened.
        var coordinator = new PlaylistCoordinator([MediaSource.FromFile("a.mp4")], RepeatMode.Off);
        await using var player = NewPlaylistPlayer(
            new StubController { Failure = Refusal },
            coordinator
        );

        var result = await player.SetRepeatModeAsync(RepeatMode.All);

        Assert.False(result.IsSuccess);
        Assert.Same(Refusal, result.Error);
        Assert.Equal(RepeatMode.Off, coordinator.RepeatMode);
    }

    private static PlaylistMediaPlayerCore NewPlayer(IPlaybackController controller) =>
        NewPlaylistPlayer(controller, new PlaylistCoordinator([new MediaSource { DisplayName = "a" }], RepeatMode.Off));

    private static PlaylistMediaPlayerCore NewPlaylistPlayer(
        IPlaybackController controller,
        PlaylistCoordinator coordinator
    ) => new(controller, coordinator, audioSink: null);

    // ── Doubles ──────────────────────────────────────────────────────────────

    private sealed class Capture(Action<PlaybackError> onNext) : IObserver<PlaybackError>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(PlaybackError value) => onNext(value);
    }

    /// <summary>
    /// A controller that answers every transport command with
    /// <see cref="Failure"/> when one is set, and can push an out-of-band error
    /// onto <see cref="ErrorOccurred"/>.
    /// </summary>
    private sealed class StubController : IPlaybackController
    {
        private readonly SubjectObservable<PlaybackError> _errors = new();

        public PlaybackError? Failure { get; init; }

        public void RaiseError(PlaybackError error) => _errors.Push(error);

        private Task<Result> Answer() =>
            Task.FromResult(Failure is null ? Result.Ok() : Result.Fail(Failure));

        public Task<Result> LoadAsync(IMediaSource source, CancellationToken ct = default) =>
            Answer();

        public Task<Result> UnloadAsync(CancellationToken ct = default) => Answer();

        public Task<Result> PlayAsync(CancellationToken ct = default) => Answer();

        public Task<Result> PauseAsync(CancellationToken ct = default) => Answer();

        public Task<Result> SeekAsync(TimeSpan position, CancellationToken ct = default) =>
            Answer();

        public static readonly FrameLanding Landing = new(FrameLandingOutcome.Shown, TimeSpan.FromSeconds(1), TimelineId.Next());

        public Task<Result<FrameLanding>> SeekToFrameAsync(TimeSpan position, CancellationToken ct = default) =>
            Task.FromResult(Failure is null ? Result<FrameLanding>.Ok(Landing) : Result<FrameLanding>.Fail(Failure));

        public Task<Result<FrameLanding>> StepAsync(StepDirection direction, CancellationToken ct = default) =>
            SeekToFrameAsync(TimeSpan.Zero, ct);

        public Task<Result> SetRepeatModeAsync(RepeatMode mode, CancellationToken ct = default) =>
            Answer();

        public PlaybackState State => PlaybackState.Idle;
        public SeekState SeekingState => SeekState.NotSeeking;
        public RepeatMode RepeatMode => RepeatMode.Off;
        public bool IsActivelyPresenting => false;
        public TimeSpan Position => TimeSpan.Zero;
        public TimeSpan Duration => TimeSpan.Zero;
        public MediaInfo? MediaInfo => null;

        public IObservable<StateTransition<PlaybackState>> PlaybackStateChanged { get; } =
            new NeverObservable<StateTransition<PlaybackState>>();
        public IObservable<StateTransition<SeekState>> SeekStateChanged { get; } =
            new NeverObservable<StateTransition<SeekState>>();
        public IObservable<StateTransition<RepeatMode>> RepeatModeChanged { get; } =
            new NeverObservable<StateTransition<RepeatMode>>();
        public IObservable<LoopRestarted> LoopRestarted { get; } =
            new NeverObservable<LoopRestarted>();
        public IObservable<PlaylistItemFailed> ItemFailed { get; } =
            new NeverObservable<PlaylistItemFailed>();
        public IObservable<PlaylistItemLooped> ItemLooped { get; } =
            new NeverObservable<PlaylistItemLooped>();
        public IObservable<PlaylistItemStalled> ItemStalled { get; } =
            new NeverObservable<PlaylistItemStalled>();
        public IObservable<LoopStalled> LoopStalled { get; } = new NeverObservable<LoopStalled>();
        public IObservable<TimeSpan> PositionTick { get; } = new NeverObservable<TimeSpan>();

        public IObservable<PlaybackError> ErrorOccurred => _errors;

        public PlaybackDiagnosticsSnapshot GetDiagnostics() => PlaybackDiagnosticsSnapshot.Empty;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A minimal hot observable: enough to prove the forward.</summary>
    private sealed class SubjectObservable<T> : IObservable<T>
    {
        private readonly List<IObserver<T>> _observers = [];

        public IDisposable Subscribe(IObserver<T> observer)
        {
            _observers.Add(observer);
            return new Unsubscribe(() => _observers.Remove(observer));
        }

        public void Push(T value)
        {
            foreach (var o in _observers.ToArray())
                o.OnNext(value);
        }

        private sealed class Unsubscribe(Action onDispose) : IDisposable
        {
            public void Dispose() => onDispose();
        }
    }

    /// <summary>An observable that never produces and never completes.</summary>
    private sealed class NeverObservable<T> : IObservable<T>
    {
        public IDisposable Subscribe(IObserver<T> observer) => NoopDisposable.Instance;

        private sealed class NoopDisposable : IDisposable
        {
            public static readonly NoopDisposable Instance = new();

            public void Dispose() { }
        }
    }
}

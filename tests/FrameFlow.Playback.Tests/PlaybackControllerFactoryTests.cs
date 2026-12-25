using Microsoft.Extensions.Time.Testing;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// Smoke tests for the <see cref="PlaybackController.Create"/>
/// factory — verifies the facade returns a working
/// <see cref="IPlaybackController"/> with the expected initial state.
/// No FFmpeg dependency.
/// </summary>
public sealed class PlaybackControllerFactoryTests
{
    [Fact]
    public async Task Create_NoSinks_ReturnsIdleController()
    {
        await using var controller = PlaybackController.Create();

        Assert.Equal(PlaybackState.Idle, controller.State);
        Assert.Equal(SeekState.NotSeeking, controller.SeekingState);
        Assert.Equal(RepeatMode.Off, controller.RepeatMode);
        Assert.Equal(TimeSpan.Zero, controller.Position);
        Assert.Equal(TimeSpan.Zero, controller.Duration);
        Assert.Null(controller.MediaInfo);
    }

    [Fact]
    public async Task Create_InitialRepeatModeOne_StartsInOne()
    {
        await using var controller = PlaybackController.Create(
            initialRepeatMode: RepeatMode.One
        );

        Assert.Equal(RepeatMode.One, controller.RepeatMode);
    }

    [Fact]
    public async Task Create_ObservablesAreLive()
    {
        await using var controller = PlaybackController.Create();

        // Subscribing to each observable should not throw and should
        // return a real subscription.
        var sub1 = controller.PlaybackStateChanged.Subscribe(
            new RelayObserver<StateTransition<PlaybackState>>()
        );
        var sub2 = controller.SeekStateChanged.Subscribe(
            new RelayObserver<StateTransition<SeekState>>()
        );
        var sub3 = controller.RepeatModeChanged.Subscribe(
            new RelayObserver<StateTransition<RepeatMode>>()
        );
        var sub4 = controller.LoopRestarted.Subscribe(new RelayObserver<LoopRestarted>());
        var sub5 = controller.ErrorOccurred.Subscribe(new RelayObserver<PlaybackError>());
        var sub6 = controller.PositionTick.Subscribe(new RelayObserver<TimeSpan>());

        Assert.NotNull(sub1);
        Assert.NotNull(sub2);
        Assert.NotNull(sub3);
        Assert.NotNull(sub4);
        Assert.NotNull(sub5);
        Assert.NotNull(sub6);

        sub1.Dispose();
        sub2.Dispose();
        sub3.Dispose();
        sub4.Dispose();
        sub5.Dispose();
        sub6.Dispose();
    }

    [Fact]
    public async Task PlayBeforeLoad_FailsWithInvalidOperation()
    {
        await using var controller = PlaybackController.Create();

        var result = await controller.PlayAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, result.Error?.Category);
    }

    [Fact]
    public async Task SetRepeatMode_TogglesBetweenOffAndOne()
    {
        await using var controller = PlaybackController.Create();

        var to1 = await controller.SetRepeatModeAsync(RepeatMode.One);
        Assert.True(to1.IsSuccess);
        Assert.Equal(RepeatMode.One, controller.RepeatMode);

        var to0 = await controller.SetRepeatModeAsync(RepeatMode.Off);
        Assert.True(to0.IsSuccess);
        Assert.Equal(RepeatMode.Off, controller.RepeatMode);
    }

    [Fact]
    public async Task SetRepeatMode_ReachesTheQueueTheControllerPlays()
    {
        // The controller plays a queue of one, and the queue runs the repeat mode. It is told at
        // construction and on every change (the one-player-type record, decision 1).
        var controller = PlaybackController.Create(initialRepeatMode: RepeatMode.One);
        await using var _ = controller;
        var coordinator = Coordinator(controller);

        Assert.Equal(RepeatMode.One, coordinator.RepeatMode);

        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.All)).IsSuccess);
        Assert.Equal(RepeatMode.All, coordinator.RepeatMode);
    }

    [Fact]
    public async Task Dispose_DisposesTheCoordinatorTheControllerBuilt()
    {
        // Nothing else owns it, so nothing else can dispose it (decision 7). A playlist player's
        // coordinator outlives its controller and is disposed by the player instead.
        var controller = PlaybackController.Create();
        var coordinator = Coordinator(controller);

        await controller.DisposeAsync();

        // A disposed transition subject accepts no more subscribers.
        Assert.Throws<ObjectDisposedException>(
            () => coordinator.SourceTransitioned.Subscribe(new RelayObserver<PlaylistTransition>())
        );
    }

    [Fact]
    public async Task CreatePlaylist_LatenessRecovery_ReachesTheItemFactory()
    {
        // CreatePlaylist took no lateness-recovery parameter until #319, so a caller's options
        // were dropped between the controller and the sessions that would have used them.
        var options = new LatenessRecoveryOptions
        {
            Enabled = true,
            EscalateAbove = TimeSpan.FromMilliseconds(400),
            RelaxBelow = TimeSpan.FromMilliseconds(120),
        };

        await using var controller = PlaybackController.CreatePlaylist(
            new PlaylistCoordinator(RepeatMode.Off),
            latenessRecovery: options
        );

        Assert.Same(options, SessionFactory(controller).LatenessRecovery);
    }

    [Fact]
    public async Task CreatePlaylist_NoLatenessRecovery_LeavesTheWalkOff()
    {
        await using var controller = PlaybackController.CreatePlaylist(
            new PlaylistCoordinator(RepeatMode.Off)
        );

        Assert.Null(SessionFactory(controller).LatenessRecovery);
    }

    [Fact]
    public async Task Create_PreferredBackends_ReachTheItemFactory()
    {
        // #532: the player opened every decoder with a mode and no order, so a caller's order
        // never reached one.
        HardwareDecodeBackendKind[] order = [HardwareDecodeBackendKind.Vulkan, HardwareDecodeBackendKind.VaApi];

        await using var controller = PlaybackController.Create(preferredBackends: order);

        Assert.Equal(order, SessionFactory(controller).PreferredBackends);
    }

    [Fact]
    public async Task Create_PreferredBackends_AreCopied_SoALaterChangeDoesNotReachTheItems()
    {
        HardwareDecodeBackendKind[] order = [HardwareDecodeBackendKind.Vulkan];

        await using var controller = PlaybackController.Create(preferredBackends: order);
        order[0] = HardwareDecodeBackendKind.Cuda;

        Assert.Equal([HardwareDecodeBackendKind.Vulkan], SessionFactory(controller).PreferredBackends);
    }

    [Fact]
    public async Task CreatePlaylist_PreferredBackends_ReachTheItemFactory()
    {
        HardwareDecodeBackendKind[] order = [HardwareDecodeBackendKind.Cuda];

        await using var controller = PlaybackController.CreatePlaylist(
            new PlaylistCoordinator(RepeatMode.Off),
            preferredBackends: order
        );

        Assert.Equal(order, SessionFactory(controller).PreferredBackends);
    }

    [Fact]
    public async Task Create_ExcludedCodecs_ReachTheItemFactory()
    {
        // A caller's exclusions must reach every item's decoder options, as #532 had to for the
        // backend order.
        string[] excluded = ["av1", "mjpeg"];

        await using var controller = PlaybackController.Create(excludedCodecs: excluded);

        Assert.Equal(excluded, SessionFactory(controller).ExcludedCodecs);
    }

    [Fact]
    public async Task Create_ExcludedCodecs_AreCopied_SoALaterChangeDoesNotReachTheItems()
    {
        string[] excluded = ["av1"];

        await using var controller = PlaybackController.Create(excludedCodecs: excluded);
        excluded[0] = "h264";

        Assert.Equal(["av1"], SessionFactory(controller).ExcludedCodecs);
    }

    [Fact]
    public async Task Create_NoExcludedCodecs_ExcludesNone()
    {
        await using var controller = PlaybackController.Create();

        Assert.Empty(SessionFactory(controller).ExcludedCodecs!);
    }

    [Fact]
    public async Task CreatePlaylist_ExcludedCodecs_ReachTheItemFactory()
    {
        string[] excluded = ["av1"];

        await using var controller = PlaybackController.CreatePlaylist(
            new PlaylistCoordinator(RepeatMode.Off),
            excludedCodecs: excluded
        );

        Assert.Equal(excluded, SessionFactory(controller).ExcludedCodecs);
    }

    [Fact]
    public async Task Create_DecoderThreads_ReachTheItemFactory()
    {
        await using var controller = PlaybackController.Create(decoderThreads: 3);

        Assert.Equal(3, SessionFactory(controller).DecoderThreads);
    }

    [Fact]
    public async Task Create_NoDecoderThreads_LetsTheDecoderChoose()
    {
        await using var controller = PlaybackController.Create();

        Assert.Equal(0, SessionFactory(controller).DecoderThreads);
    }

    [Fact]
    public async Task CreatePlaylist_DecoderThreads_ReachTheItemFactory()
    {
        await using var controller = PlaybackController.CreatePlaylist(
            new PlaylistCoordinator(RepeatMode.Off),
            decoderThreads: 1
        );

        Assert.Equal(1, SessionFactory(controller).DecoderThreads);
    }

    [Fact]
    public async Task ThePausedFrameCache_ReachesTheItemFactory_AndIsOnWhenNotSaid()
    {
        await using var said = PlaybackController.Create(pausedFrameCacheBytes: 1000);
        await using var off = PlaybackController.Create(pausedFrameCacheBytes: 0);
        await using var unsaid = PlaybackController.Create();
        await using var playlist = PlaybackController.CreatePlaylist(
            new PlaylistCoordinator(RepeatMode.Off),
            pausedFrameCacheBytes: 2000
        );
        await using var playlistUnsaid = PlaybackController.CreatePlaylist(new PlaylistCoordinator(RepeatMode.Off));

        Assert.Equal(1000, SessionFactory(said).PausedFrameCacheBytes);
        Assert.Equal(0, SessionFactory(off).PausedFrameCacheBytes);
        Assert.Equal(PlaybackController.DefaultPausedFrameCacheBytes, SessionFactory(unsaid).PausedFrameCacheBytes);
        Assert.Equal(2000, SessionFactory(playlist).PausedFrameCacheBytes);
        Assert.Equal(PlaybackController.DefaultPausedFrameCacheBytes, SessionFactory(playlistUnsaid).PausedFrameCacheBytes);
    }

    [Fact]
    public void ANegativePausedFrameCache_IsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PlaybackController.Create(pausedFrameCacheBytes: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PlaybackController.CreatePlaylist(new PlaylistCoordinator(RepeatMode.Off), pausedFrameCacheBytes: -1)
        );
    }

    [Fact]
    public async Task Create_ColorMatrix_ReachesTheItemFactory()
    {
        await using var controller = PlaybackController.Create(colorMatrix: ColorMatrix.Bt601);

        Assert.Equal(ColorMatrix.Bt601, SessionFactory(controller).ColorMatrix);
    }

    [Fact]
    public async Task Create_NoColorMatrix_IsAuto()
    {
        await using var controller = PlaybackController.Create();

        Assert.Equal(ColorMatrix.Auto, SessionFactory(controller).ColorMatrix);
    }

    [Fact]
    public async Task CreatePlaylist_ColorMatrix_ReachesTheItemFactory()
    {
        await using var controller = PlaybackController.CreatePlaylist(
            new PlaylistCoordinator(RepeatMode.Off),
            colorMatrix: ColorMatrix.Bt2020
        );

        Assert.Equal(ColorMatrix.Bt2020, SessionFactory(controller).ColorMatrix);
    }

    [Fact]
    public void AnUndefinedColorMatrix_IsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PlaybackController.Create(colorMatrix: (ColorMatrix)99));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PlaybackController.CreatePlaylist(new PlaylistCoordinator(RepeatMode.Off), colorMatrix: (ColorMatrix)99)
        );
    }

    [Fact]
    public void NegativeDecoderThreads_AreRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PlaybackController.Create(decoderThreads: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PlaybackController.CreatePlaylist(new PlaylistCoordinator(RepeatMode.Off), decoderThreads: -1)
        );
    }

    [Fact]
    public void CreatePlaylist_InvertedHysteresis_ThrowsNamingTheParameter()
    {
        var inverted = new LatenessRecoveryOptions
        {
            EscalateAbove = TimeSpan.FromMilliseconds(100),
            RelaxBelow = TimeSpan.FromMilliseconds(400),
        };

        var ex = Assert.Throws<ArgumentException>(() =>
            PlaybackController.CreatePlaylist(
                new PlaylistCoordinator(RepeatMode.Off),
                latenessRecovery: inverted
            )
        );

        Assert.Equal("RelaxBelow", ex.ParamName);
    }

    [Fact]
    public async Task Create_TimeProvider_AlsoDrivesTheClockItBuilds()
    {
        // #323: a caller on simulated time used to get a deterministic clock only if they built
        // one themselves, and a wall-clock stall watchdog regardless. One provider now covers both.
        var fake = new FakeTimeProvider();

        await using var controller = PlaybackController.Create(timeProvider: fake);

        var clock = ((PlaybackControllerCore)controller).Clock;
        clock.Start(TimeSpan.Zero);

        fake.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(TimeSpan.FromSeconds(2), ((IReadOnlyPlaybackClock)clock).Position);
    }

    [Fact]
    public async Task Create_ExplicitClock_IsNotReplacedByTheTimeProvider()
    {
        // The provider only supplies the clock the controller would otherwise build itself.
        var mine = new PlaybackClock(new FakeTimeProvider());

        await using var controller = PlaybackController.Create(
            clock: mine,
            timeProvider: new FakeTimeProvider()
        );

        Assert.Same(mine, ((PlaybackControllerCore)controller).Clock);
    }

    private static PlaylistSessionFactory SessionFactory(IPlaybackController controller) =>
        (PlaylistSessionFactory)((PlaybackControllerCore)controller).SessionFactory;

    private static PlaylistCoordinator Coordinator(IPlaybackController controller) =>
        ((PlaylistSessionFactory)((PlaybackControllerCore)controller).SessionFactory).Coordinator;

    private sealed class RelayObserver<T> : IObserver<T>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(T value) { }
    }
}

using Microsoft.Extensions.Time.Testing;
using System.Collections.Concurrent;
using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Core;
using FrameFlow.Playback.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// Drives the <b>real</b> <see cref="PlaybackControllerCore"/> dispatch loop through the
/// load-bearing transition branches the architecture review (§2.1) flagged — load /
/// play / loop-vs-end / replay-from-Ended / error routing / unload — using a fully
/// in-memory fake session and clock, with <b>no FFmpeg</b>.
///
/// <para>
/// This is the coverage gap the review named: before the pure <see cref="PlaybackProtocol"/>
/// wiring, every one of these branches was exercised <i>only</i> end-to-end under
/// <c>[RequiresFfmpegAndCorpusFact]</c>. These tests run the same dispatch loop those
/// integration tests do, but against a scriptable fake, so (a) the controller's observable
/// behaviour on each branch is regression-locked FFmpeg-free, and (b) the per-trigger
/// <c>PlaybackProtocol.Advance</c> ↔ Stateless parity assertion
/// (<c>PlaybackControllerCore.AssertProtocolParity</c>, active in this Debug test build)
/// is exercised on the real decision paths — a drift between the lifted table and the live
/// config would throw here.
/// </para>
/// </summary>
public sealed class PlaybackDispatchProtocolTests
{
    private static (
        PlaybackControllerCore Controller,
        FakeSession Session,
        FakeSessionFactory Factory
    ) NewControllerWithFactory(FakeSession session)
    {
        var factory = new FakeSessionFactory(session);
        var clock = new PlaybackClock(new FakeTimeProvider());
        var options = Microsoft.Extensions.Options.Options.Create(new FrameFlowPlaybackOptions());
        var controller = new PlaybackControllerCore(
            NullLogger<PlaybackControllerCore>.Instance,
            factory,
            clock,
            options
        );
        return (controller, session, factory);
    }

    [Fact]
    public async Task PlayAtIdle_LoadsTheItemTheFactoryReserves()
    {
        // A player built with an empty queue sits at Idle. Play asks the factory what a session
        // would start with, loads it, and plays it.
        var (controller, _, factory) = NewControllerWithFactory(new FakeSession());
        await using var _d = controller;
        factory.Reservable = new FakeSource();

        var play = await controller.PlayAsync();

        Assert.True(play.IsSuccess, $"Play failed: {play.Error?.Message}");
        Assert.Equal(PlaybackState.Playing, controller.State);
        Assert.Equal(1, factory.Reserved);
        Assert.Equal(0, factory.Released);
    }

    [Fact]
    public async Task PlayAtIdle_GivesTheReservationBack_WhenTheLoadFails()
    {
        // The reservation marks the queue for the load that follows. A load that fails must give
        // it back, or the queue stays marked for a load that never comes.
        var session = new FakeSession { InitializeThrows = new InvalidOperationException("nope") };
        var (controller, _, factory) = NewControllerWithFactory(session);
        await using var _d = controller;
        factory.Reservable = new FakeSource();

        var play = await controller.PlayAsync();

        Assert.False(play.IsSuccess);
        Assert.Equal(1, factory.Reserved);
        Assert.Equal(1, factory.Released);
    }

    [Fact]
    public async Task PlayAtIdle_IsRefused_WhenTheFactoryReservesNothing()
    {
        var (controller, _, factory) = NewControllerWithFactory(new FakeSession());
        await using var _d = controller;

        var play = await controller.PlayAsync();

        Assert.False(play.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, play.Error.Category);
        Assert.Equal(PlaybackState.Idle, controller.State);
        Assert.Equal(0, factory.Released);
    }

    private static (PlaybackControllerCore Controller, FakeSession Session) NewController(
        RepeatMode initialRepeat = RepeatMode.Off,
        FakeTimeProvider? time = null
    )
    {
        var session = new FakeSession();
        var factory = new FakeSessionFactory(session);
        // One provider drives the clock's position, the ticker's cadence and the stall fold's
        // timestamps, so advancing it moves all three coherently.
        var provider = time ?? new FakeTimeProvider();
        var clock = new PlaybackClock(provider);
        var options = Microsoft.Extensions.Options.Options.Create(
            new FrameFlowPlaybackOptions { InitialRepeatMode = initialRepeat }
        );
        var controller = new PlaybackControllerCore(
            NullLogger<PlaybackControllerCore>.Instance,
            factory,
            clock,
            options,
            provider
        );
        return (controller, session);
    }

    [Fact]
    public async Task SessionGeneration_StartsAtZero_AndIncrementsOnEveryLoad()
    {
        // The counter that tells a diagnostics consumer whether two polls straddle a load.
        // Nothing else in the snapshot reveals it: a load restarts the demux and decoder
        // counters at zero while the consumer's long-lived sink keeps climbing.
        var (controller, _) = NewController();
        await using var _d = controller;

        Assert.Equal(0, controller.GetDiagnostics().SessionGeneration);

        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);
        Assert.Equal(1, controller.GetDiagnostics().SessionGeneration);

        // Load is accepted only from Idle and Unloaded, so a reload goes through unload --
        // and the teardown advances the generation in its own right, because it zeroes every
        // counter in the snapshot.
        Assert.True((await controller.UnloadAsync()).IsSuccess);
        var unloaded = controller.GetDiagnostics();
        Assert.Equal(2, unloaded.SessionGeneration);
        Assert.Same(PipelineDiagnosticsSnapshot.Empty, unloaded.Pipeline);

        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);
        Assert.Equal(3, controller.GetDiagnostics().SessionGeneration);
    }

    [Fact]
    public async Task SnapshotsStraddlingAnUnload_CompareAsReset()
    {
        // The teardown case, which the create-only generation missed. Unload serves
        // PipelineDiagnosticsSnapshot.Empty, so every counter drops to zero at once. Holding
        // the generation across that would make the pair look subtractable, every counter
        // would read as having gone backwards, and Compare ignores backwards movement -- so a
        // torn-down pipeline would report as an unremarkable interval.
        var (controller, _) = NewController();
        await using var _d = controller;

        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);
        var loaded = controller.GetDiagnostics();

        Assert.True((await controller.UnloadAsync()).IsSuccess);
        var afterUnload = controller.GetDiagnostics();

        Assert.Same(PipelineDiagnosticsSnapshot.Empty, afterUnload.Pipeline);
        Assert.True(
            Diagnostics.DiagnosticsInterpreter.Compare(loaded, afterUnload).IsReset
        );
    }

    [Fact]
    public async Task SnapshotsStraddlingAFatalError_CompareAsReset()
    {
        // Same teardown, reached the other way. A load failure disposes the session and lands
        // in Error, which is the path a diagnostics consumer most needs to see honestly.
        var session = new FakeSession { WarmUpThrows = new InvalidOperationException("cold") };
        var clock = new PlaybackClock(new FakeTimeProvider());
        await using var controller = new PlaybackControllerCore(
            NullLogger<PlaybackControllerCore>.Instance,
            new FakeSessionFactory(session),
            clock,
            Microsoft.Extensions.Options.Options.Create(new FrameFlowPlaybackOptions())
        );

        var before = controller.GetDiagnostics();

        Assert.False((await controller.LoadAsync(new FakeSource())).IsSuccess);
        Assert.Equal(PlaybackState.Error, controller.State);

        var after = controller.GetDiagnostics();

        // Create bumped it, the teardown bumped it again.
        Assert.Equal(0, before.SessionGeneration);
        Assert.Equal(2, after.SessionGeneration);
        Assert.True(Diagnostics.DiagnosticsInterpreter.Compare(before, after).IsReset);
    }

    [Fact]
    public async Task FailedDisposal_StillPublishesTheTeardownBoundary()
    {
        // The boundary is published before the disposal is awaited, so a throwing
        // DisposeAsync cannot leave the controller serving a dead session's counters under
        // the pre-teardown generation. Publishing afterwards would skip the write entirely.
        var session = new FakeSession { DisposeThrows = new InvalidOperationException("stuck") };
        var clock = new PlaybackClock(new FakeTimeProvider());
        await using var controller = new PlaybackControllerCore(
            NullLogger<PlaybackControllerCore>.Instance,
            new FakeSessionFactory(session),
            clock,
            Microsoft.Extensions.Options.Options.Create(new FrameFlowPlaybackOptions())
        );

        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);
        var loaded = controller.GetDiagnostics();
        Assert.Equal(1, loaded.SessionGeneration);

        // Unload drives the throwing disposal. However the controller reports that, the
        // diagnostics boundary must have moved.
        try
        {
            await controller.UnloadAsync();
        }
        catch (InvalidOperationException)
        {
            // The disposal fault is the controller's business; this test is about the boundary.
        }

        var after = controller.GetDiagnostics();

        Assert.Equal(2, after.SessionGeneration);
        Assert.Same(PipelineDiagnosticsSnapshot.Empty, after.Pipeline);
        Assert.True(Diagnostics.DiagnosticsInterpreter.Compare(loaded, after).IsReset);
    }

    [Fact]
    public async Task SnapshotsStraddlingALoad_CompareAsReset()
    {
        // The end-to-end shape of Decision 5: the generation the controller stamps is what
        // makes DiagnosticsInterpreter refuse to subtract across a session change. Asserted
        // here rather than only in DiagnosticsInterpreterTests, which supplies the generation
        // by hand and so cannot catch the controller failing to increment it.
        var (controller, _) = NewController();
        await using var _d = controller;

        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);
        var before = controller.GetDiagnostics();

        var within = Diagnostics.DiagnosticsInterpreter.Compare(before, controller.GetDiagnostics());
        Assert.False(within.IsReset);

        Assert.True((await controller.UnloadAsync()).IsSuccess);
        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);
        var across = Diagnostics.DiagnosticsInterpreter.Compare(before, controller.GetDiagnostics());

        Assert.True(across.IsReset);
        Assert.Equal(1, across.FromGeneration);
        // 1 -> 2 on the unload's teardown, 2 -> 3 on the new session.
        Assert.Equal(3, across.ToGeneration);
    }

    [Fact]
    public async Task Load_AutoChainsThroughLoadingToPaused_AndCreatesWarmsSession()
    {
        var (controller, session) = NewController();
        await using var _ = controller;

        var states = new ConcurrentQueue<PlaybackState>();
        using var sub = controller.PlaybackStateChanged.Subscribe(
            new Relay<StateTransition<PlaybackState>>(t => states.Enqueue(t.Current))
        );

        var result = await controller.LoadAsync(new FakeSource());

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(PlaybackState.Paused, controller.State);
        // The shell performed the lifted action list: create → initialize → warm.
        Assert.Equal(1, session.InitializeCalls);
        Assert.Equal(1, session.WarmUpCalls);
        // Public projection collapses the loading substates: Idle observers see a single
        // Loading then Paused (no redundant Loading→Loading).
        Assert.Equal(new[] { PlaybackState.Loading, PlaybackState.Paused }, states.ToArray());
    }

    [Fact]
    public async Task Play_FromPaused_PlaysSession_AndEntersPlaying()
    {
        var (controller, session) = NewController();
        await using var _ = controller;

        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);
        Assert.True((await controller.PlayAsync()).IsSuccess);

        Assert.Equal(PlaybackState.Playing, controller.State);
        Assert.Equal(1, session.PlayCalls);
    }

    // #809. Both reports are posted before the loop handles the first, so a handler of the failure
    // that ended the queue runs while the end still waits behind it. A replace there records a jump.
    private static IDisposable ReplaceOnFailure(IPlaybackController controller, FakeSession session) =>
        controller.ErrorOccurred.Subscribe(new Relay<PlaybackError>(_ => session.HasStartWaiting = true));

    private static readonly PlaybackError ItemFailure = new(ErrorCategory.System, "item failed");

    [Fact]
    public async Task AnItemRecordedByTheHandlerOfTheFailureThatEndedTheQueue_PlaysInsteadOfEnding()
    {
        var (controller, session) = NewController();
        await using var _ = controller;
        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        var states = new ConcurrentQueue<PlaybackState>();
        var playingAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = controller.PlaybackStateChanged.Subscribe(
            new Relay<StateTransition<PlaybackState>>(t =>
            {
                states.Enqueue(t.Current);
                if (t.Current == PlaybackState.Playing)
                    playingAgain.TrySetResult();
            })
        );
        using var replace = ReplaceOnFailure(controller, session);

        session.RaiseRecoverableError(ItemFailure);
        session.RaiseEndOfStream();
        await playingAgain.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // Projection fires before destination entry actions (#901): drain the dispatch loop.
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.DoesNotContain(PlaybackState.Ended, states);
        Assert.DoesNotContain(PlaybackState.Error, states);
        Assert.Equal(PlaybackState.Playing, controller.State);
        Assert.Equal(2, Volatile.Read(ref session.PlayCalls));
    }

    [Fact]
    public async Task AnItemRecordedWhilePaused_IsLeftPaused_InsteadOfEnding()
    {
        var (controller, session) = NewController();
        await using var _ = controller;
        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();
        await controller.PauseAsync();
        var initialized = session.InitializeCalls;

        var states = new ConcurrentQueue<PlaybackState>();
        var pausedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = controller.PlaybackStateChanged.Subscribe(
            new Relay<StateTransition<PlaybackState>>(t =>
            {
                states.Enqueue(t.Current);
                if (t.Current == PlaybackState.Paused)
                    pausedAgain.TrySetResult();
            })
        );
        using var replace = ReplaceOnFailure(controller, session);

        session.RaiseRecoverableError(ItemFailure);
        session.RaiseEndOfStream();
        await pausedAgain.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // Projection fires before destination entry actions (#901): drain the dispatch loop.
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.DoesNotContain(PlaybackState.Ended, states);
        Assert.Equal(PlaybackState.Paused, controller.State);
        Assert.Equal(initialized + 1, Volatile.Read(ref session.InitializeCalls));
        Assert.Equal(1, Volatile.Read(ref session.PlayCalls));
    }

    [Fact]
    public async Task AnEndWithNothingWaiting_Ends_AfterTheFailureIsReported()
    {
        var (controller, session) = NewController();
        await using var _ = controller;
        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = controller.PlaybackStateChanged.Subscribe(
            new Relay<StateTransition<PlaybackState>>(t =>
            {
                if (t.Current == PlaybackState.Ended)
                    ended.TrySetResult();
            })
        );

        session.RaiseRecoverableError(ItemFailure);
        session.RaiseEndOfStream();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, session.InitializeCalls);
    }

    [Fact]
    public async Task LastFrameRendered_RepeatOff_ReachesEnded()
    {
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        var endedTcs = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var sub = controller.PlaybackStateChanged.Subscribe(
            new Relay<StateTransition<PlaybackState>>(t =>
            {
                if (t.Current == PlaybackState.Ended)
                    endedTcs.TrySetResult();
            })
        );

        // The pipeline reports end-of-stream — the loop-vs-end branch with repeat Off
        // routes to Ended (stop ticker + freeze clock).
        session.RaiseEndOfStream();

        await endedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PlaybackState.Ended, controller.State);
    }

    [Theory]
    [InlineData(RepeatMode.Off)]
    [InlineData(RepeatMode.One)]
    [InlineData(RepeatMode.All)]
    public async Task LastFrameRendered_EndsPlayback_WhateverTheRepeatMode(RepeatMode repeat)
    {
        // The session runs the repeat mode and rewinds its own item, so an end-of-stream it
        // reports means it has finished. The controller ends and runs no rewind of its own
        // (the one-player-type record, decision 5).
        var (controller, session) = NewController(repeat);
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        var endedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = controller.PlaybackStateChanged.Subscribe(
            new Relay<StateTransition<PlaybackState>>(t =>
            {
                if (t.Current == PlaybackState.Ended)
                    endedTcs.TrySetResult();
            })
        );

        session.RaiseEndOfStream();

        await CompletesWithin(endedTcs.Task, TimeSpan.FromSeconds(5));
        Assert.Equal(PlaybackState.Ended, controller.State);
        Assert.Equal(0, Volatile.Read(ref session.SeekCalls));
    }

    [Fact]
    public async Task WorkerFault_RoutesToError_AndDisposesSession()
    {
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        var errorTcs = new TaskCompletionSource<PlaybackError>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var sub = controller.ErrorOccurred.Subscribe(
            new Relay<PlaybackError>(e => errorTcs.TrySetResult(e))
        );

        // A worker fault is the error-routing branch: FatalError from Playing → Error
        // (dispose session + raise error), regardless of current state.
        session.RaiseWorkerFault(new InvalidOperationException("boom"));

        var error = await errorTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PlaybackState.Error, controller.State);
        Assert.Contains("boom", error.Message);
        Assert.True(session.Disposed, "Error entry did not dispose the session.");
    }

    [Fact]
    public async Task RecoverableError_IsRaised_AndPlaybackCarriesOn()
    {
        // A playlist item that fails and is skipped (#180): the error reaches ErrorOccurred,
        // and the controller neither leaves Playing nor disposes the session.
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        var errors = new ConcurrentQueue<PlaybackError>();
        using var sub = controller.ErrorOccurred.Subscribe(
            new Relay<PlaybackError>(errors.Enqueue)
        );

        var reported = new PlaybackError(ErrorCategory.System, "item failed");
        session.RaiseRecoverableError(reported);

        // The error is dispatched in order with commands, so a no-op command posted after it
        // completes only once it has been handled.
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.Same(reported, Assert.Single(errors));
        Assert.Equal(PlaybackState.Playing, controller.State);
        Assert.False(session.Disposed, "A recoverable error disposed the session.");
    }

    [Fact]
    public async Task RecoverableError_FromAnUnloadedSession_IsDropped()
    {
        // The playlist reports from the thread pool, so a report can arrive after the
        // controller has unloaded the session that made it and loaded another.
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        var unloaded = session.Callbacks;
        Assert.True((await controller.UnloadAsync()).IsSuccess);
        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);

        var errors = new ConcurrentQueue<PlaybackError>();
        using var sub = controller.ErrorOccurred.Subscribe(
            new Relay<PlaybackError>(errors.Enqueue)
        );

        unloaded.OnRecoverableError(new PlaybackError(ErrorCategory.System, "stale"));
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.Empty(errors);

        // The loaded session's own reports still get through.
        session.RaiseRecoverableError(new PlaybackError(ErrorCategory.System, "current"));
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.Equal("current", Assert.Single(errors).Message);
    }

    [Fact]
    public async Task LoopRestarted_FromTheSession_IsPublished_WithItsCount()
    {
        // The looping record's decision 5: the session counts its own loops and reports each one.
        // The controller publishes the session's count with the loaded duration, in order, and
        // runs no loop of its own.
        var (controller, session) = NewController(RepeatMode.All);
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        var loops = new ConcurrentQueue<LoopRestarted>();
        using var sub = controller.LoopRestarted.Subscribe(new Relay<LoopRestarted>(loops.Enqueue));

        session.RaiseLoopRestarted(1);
        session.RaiseLoopRestarted(2);
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.All)).IsSuccess);

        Assert.Equal(
            new[] { new LoopRestarted(1, TimeSpan.FromSeconds(10)), new LoopRestarted(2, TimeSpan.FromSeconds(10)) },
            loops
        );
        Assert.Equal(PlaybackState.Playing, controller.State);
        Assert.Equal(0, Volatile.Read(ref session.SeekCalls));
    }

    [Fact]
    public async Task LoopRestarted_FromAnUnloadedSession_IsDropped()
    {
        var (controller, session) = NewController(RepeatMode.All);
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        var unloaded = session.Callbacks;
        Assert.True((await controller.UnloadAsync()).IsSuccess);
        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);

        var loops = new ConcurrentQueue<LoopRestarted>();
        using var sub = controller.LoopRestarted.Subscribe(new Relay<LoopRestarted>(loops.Enqueue));

        unloaded.OnLoopRestarted(7, new PlaylistItem(new FakeSource()), TimelineId.None);
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.All)).IsSuccess);
        Assert.Empty(loops);

        session.RaiseLoopRestarted(1);
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.All)).IsSuccess);
        Assert.Equal(1, Assert.Single(loops).LoopCount);
    }

    [Fact]
    public async Task AnItemFailure_RaisesBothEvents_ItemFailedFirst_SharingOnePayload()
    {
        // The record's rows 4 and 5. One report is fanned out to two subjects on one pass of the
        // dispatch loop, which is what makes "both once, in order" a property of the path rather
        // than a rule two producers have to keep. The shared reference is what lets a consumer
        // subscribed to both discard the second sighting.
        var (controller, session) = NewController();
        await using var _ = controller;
        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);

        var seen = new ConcurrentQueue<object>();
        using var itemSub = controller.ItemFailed.Subscribe(
            new Relay<PlaylistItemFailed>(f => seen.Enqueue(f))
        );
        using var errSub = controller.ErrorOccurred.Subscribe(
            new Relay<PlaybackError>(e => seen.Enqueue(e))
        );

        var error = new PlaybackError(ErrorCategory.System, "item 'b' could not be started");
        session.RaiseItemFailed(error);

        // A no-op command queued behind the notification: it cannot complete until the dispatch
        // loop has taken the report ahead of it, so this is a signal and not a wait.
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.All)).IsSuccess);

        var observed = seen.ToArray();
        Assert.Equal(2, observed.Length);
        var failed = Assert.IsType<PlaylistItemFailed>(observed[0]);
        Assert.Same(error, observed[1]);
        Assert.Same(error, failed.Error);
        Assert.Equal(PlaylistItemFailure.CouldNotStart, failed.Failure);
    }

    [Fact]
    public async Task AnErrorWithNoItem_RaisesOnlyErrorOccurred()
    {
        // ErrorOccurred also carries the controller's own errors and faults an item runtime
        // reports that belong to no item — a lateness-recovery fault is one. Those must not
        // manufacture an ItemFailed, which is why the item travels on its own callback.
        var (controller, session) = NewController();
        await using var _ = controller;
        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);

        var items = new ConcurrentQueue<PlaylistItemFailed>();
        var errors = new ConcurrentQueue<PlaybackError>();
        using var itemSub = controller.ItemFailed.Subscribe(new Relay<PlaylistItemFailed>(items.Enqueue));
        using var errSub = controller.ErrorOccurred.Subscribe(new Relay<PlaybackError>(errors.Enqueue));

        session.Callbacks.OnRecoverableError(
            new PlaybackError(ErrorCategory.System, "Lateness recovery stopped after a fault")
        );
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.All)).IsSuccess);

        Assert.Single(errors);
        Assert.Empty(items);
    }

    [Fact]
    public async Task ALoop_RaisesBothEvents_ItemLoopedFirst_SharingOnePayload()
    {
        // Row 7. The loop pair takes the failure pair's contract verbatim.
        var (controller, session) = NewController(RepeatMode.All);
        await using var _ = controller;
        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);

        var seen = new ConcurrentQueue<object>();
        using var itemSub = controller.ItemLooped.Subscribe(
            new Relay<PlaylistItemLooped>(l => seen.Enqueue(l))
        );
        using var loopSub = controller.LoopRestarted.Subscribe(
            new Relay<LoopRestarted>(l => seen.Enqueue(l))
        );

        session.RaiseLoopRestarted(4);
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.All)).IsSuccess);

        var observed = seen.ToArray();
        Assert.Equal(2, observed.Length);
        var looped = Assert.IsType<PlaylistItemLooped>(observed[0]);
        var restarted = Assert.IsType<LoopRestarted>(observed[1]);
        Assert.Same(restarted, looped.Loop);
        Assert.Equal(4, restarted.LoopCount);
    }

    [Fact]
    public async Task ALoop_CarriesTheTimelineTheSessionNamed()
    {
        // ADR-0084, decision 7: a loop starts a timeline, and its event names it.
        var (controller, session) = NewController(RepeatMode.All);
        await using var _ = controller;
        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);
        var loops = new ConcurrentQueue<LoopRestarted>();
        using var sub = controller.LoopRestarted.Subscribe(new Relay<LoopRestarted>(loops.Enqueue));

        var timeline = TimelineId.Next();
        session.RaiseLoopRestarted(1, timeline);
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.All)).IsSuccess);

        Assert.Equal(timeline, Assert.Single(loops).Timeline);
    }

    [Fact]
    public async Task CurrentItemChanged_ReplacesDurationAndMediaInfo()
    {
        // A playlist session reports each new item (#183); the controller's snapshot follows.
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        var next = new MediaInfo(
            ContainerName: "next",
            Duration: TimeSpan.FromSeconds(42),
            VideoStreams: [],
            AudioStreams: []
        );
        session.RaiseCurrentItemChanged(next);
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.Same(next, controller.MediaInfo);
        Assert.Equal(TimeSpan.FromSeconds(42), controller.Duration);
        Assert.Equal(TimeSpan.FromSeconds(42), controller.GetDiagnostics().Duration);
        Assert.Equal(PlaybackState.Playing, controller.State);
    }

    [Fact]
    public async Task CurrentItemChanged_WhileTheCommandChannelIsFull_IsStillApplied()
    {
        // The update is state, not an event: a notification dropped for want of room in the
        // bounded command channel would leave Duration describing the previous item.
        var (controller, session) = NewController();
        await using var _ = controller;
        await controller.LoadAsync(new FakeSource());

        // Hold the dispatch loop inside Play, then fill the channel behind it. A buffer-ready
        // trigger is dropped as stale when it reaches Playing, so the filler changes nothing.
        session.PlayBlocker = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var play = controller.PlayAsync();
        await session.PlayEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < CommandChannelCapacity; i++)
            session.RaiseBufferReady();

        var next = new MediaInfo(
            "next",
            TimeSpan.FromSeconds(42),
            VideoStreams: [],
            AudioStreams: []
        );
        session.RaiseCurrentItemChanged(next);

        session.PlayBlocker.SetResult();
        Assert.True((await play).IsSuccess);
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.Same(next, controller.MediaInfo);
        Assert.Equal(TimeSpan.FromSeconds(42), controller.Duration);
    }

    // PlaybackControllerCore's bounded command channel.
    private const int CommandChannelCapacity = 64;

    [Fact]
    public async Task CurrentItemChanged_FromAnUnloadedSession_DoesNotDisplaceTheLoadedSessionsUpdate()
    {
        // The controller keeps one pending update. A late report from a session it has
        // unloaded, arriving after the loaded session's and before the dispatch loop applies
        // it, must not replace it.
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        var unloaded = session.Callbacks;
        Assert.True((await controller.UnloadAsync()).IsSuccess);
        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);

        // Hold the dispatch loop so neither report is applied until both are in.
        session.PlayBlocker = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var play = controller.PlayAsync();
        await session.PlayEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var next = new MediaInfo(
            "next",
            TimeSpan.FromSeconds(42),
            VideoStreams: [],
            AudioStreams: []
        );
        session.RaiseCurrentItemChanged(next);
        unloaded.OnCurrentItemChanged(
            new MediaInfo("stale", TimeSpan.FromSeconds(99), VideoStreams: [], AudioStreams: [])
        );

        session.PlayBlocker.SetResult();
        Assert.True((await play).IsSuccess);
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.Same(next, controller.MediaInfo);
    }

    [Fact]
    public async Task CurrentItemChanged_FromAnUnloadedSession_IsDropped()
    {
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        var unloaded = session.Callbacks;
        Assert.True((await controller.UnloadAsync()).IsSuccess);
        Assert.True((await controller.LoadAsync(new FakeSource())).IsSuccess);
        var loadedDuration = controller.Duration;

        unloaded.OnCurrentItemChanged(
            new MediaInfo("stale", TimeSpan.FromSeconds(99), VideoStreams: [], AudioStreams: [])
        );
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.Equal(loadedDuration, controller.Duration);
    }

    [Fact]
    public async Task EndOfStream_WhilePaused_EndsPlayback()
    {
        // A playlist skip on its last item while paused reports end-of-stream to a paused
        // controller (#182), and so does an end-of-stream posted just before a pause.
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();
        Assert.True((await controller.PauseAsync()).IsSuccess);

        session.RaiseEndOfStream();
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.Equal(PlaybackState.Ended, controller.State);
    }

    [Fact]
    public async Task WorkerFault_FromTheSessionReplayReplaced_DoesNotFaultTheNewSession()
    {
        // Replay from Ended unloads and reloads inside one dispatch command. A fatal error the
        // old session posts while it is torn down waits in the channel until that command has
        // loaded the new session, so it must be recognised as the old session's.
        var (controller, session) = NewController();
        await using var _ = controller;

        var ended = await PlayToEndedAsync(controller, session);
        Assert.True((await controller.PlayAsync()).IsSuccess);
        Assert.Equal(PlaybackState.Playing, controller.State);

        ended.OnWorkerFaulted(new InvalidOperationException("stale"));
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.Equal(PlaybackState.Playing, controller.State);
        Assert.False(session.Disposed, "A stale fault disposed the new session.");
    }

    [Fact]
    public async Task EndOfStream_FromTheSessionReplayReplaced_DoesNotEndTheNewSession()
    {
        var (controller, session) = NewController();
        await using var _ = controller;

        var ended = await PlayToEndedAsync(controller, session);
        Assert.True((await controller.PlayAsync()).IsSuccess);

        ended.OnEndOfStream();
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.Equal(PlaybackState.Playing, controller.State);
    }

    [Fact]
    public async Task EndOfStream_FromARunASeekReplaced_DoesNotEndPlayback()
    {
        // A seek keeps the session and starts a new run. An end-of-stream the old run raised,
        // dispatched once the new run has started, must not end playback (#195).
        var (controller, session) = NewController();
        await using var _ = controller;
        await controller.LoadAsync(new FakeSource());
        session.RunNumber = 1;

        // Hold the dispatch loop inside Play so the end-of-stream waits in the channel.
        session.PlayBlocker = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var play = controller.PlayAsync();
        await session.PlayEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        session.RaiseEndOfStream();
        session.RunNumber = 2;

        session.PlayBlocker.SetResult();
        Assert.True((await play).IsSuccess);
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.Equal(PlaybackState.Playing, controller.State);
    }

    [Fact]
    public async Task EndOfStream_FromTheRunASeekStarted_EndsPlayback()
    {
        var (controller, session) = NewController();
        await using var _ = controller;
        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();
        session.RunNumber = 2;

        session.RaiseEndOfStream();
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.Equal(PlaybackState.Ended, controller.State);
    }

    // Loads, plays and ends the fake session, and returns the callbacks it was created with.
    private static async Task<SessionCallbacks> PlayToEndedAsync(
        PlaybackControllerCore controller,
        FakeSession session
    )
    {
        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();
        var callbacks = session.Callbacks;

        var endedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (
            controller.PlaybackStateChanged.Subscribe(
                new Relay<StateTransition<PlaybackState>>(t =>
                {
                    if (t.Current == PlaybackState.Ended)
                        endedTcs.TrySetResult();
                })
            )
        )
        {
            session.RaiseEndOfStream();
            await CompletesWithin(endedTcs.Task, TimeSpan.FromSeconds(5));
        }

        Assert.Equal(PlaybackState.Ended, controller.State);
        return callbacks;
    }

    [Fact]
    public async Task Play_FromEnded_RunsReplayRecovery_BackToPlaying()
    {
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        var endedTcs = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using (
            controller.PlaybackStateChanged.Subscribe(
                new Relay<StateTransition<PlaybackState>>(t =>
                {
                    if (t.Current == PlaybackState.Ended)
                        endedTcs.TrySetResult();
                })
            )
        )
        {
            session.RaiseEndOfStream();
            await endedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(PlaybackState.Ended, controller.State);

        // Play from Ended is the replay-from-Ended path: the shell unloads + reloads +
        // plays. With a live source this recovers to Playing.
        var replay = await controller.PlayAsync();

        Assert.True(replay.IsSuccess, replay.Error?.Message);
        Assert.Equal(PlaybackState.Playing, controller.State);
    }

    [Fact]
    public async Task Play_FromEnded_WhenTheSessionHasNothingToReplay_IsRefused_WithoutUnloading()
    {
        // A playlist whose queue has run out has nothing to replay (#170). The replay used to
        // unload it and load a new one over the empty queue, which failed and entered Error.
        var (controller, session) = NewController();
        await using var _ = controller;
        await PlayToEndedAsync(controller, session);
        var initializeCalls = Volatile.Read(ref session.InitializeCalls);
        session.ReplayAvailable = false;

        var play = await controller.PlayAsync();

        Assert.False(play.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, play.Error!.Category);
        Assert.Equal(PlaybackState.Ended, controller.State);
        Assert.False(session.Disposed);
        Assert.Equal(initializeCalls, Volatile.Read(ref session.InitializeCalls));
    }

    // #857. A reload of a player that has started an item, which finds no item it could open, ends
    // the player as a live session does at the same failure, rather than failing it into Error.
    private static NoItemCouldStartException NoItemOpens() =>
        new(new IOException("gone"));

    [Fact]
    public async Task Play_FromEnded_WhenTheReloadOpensNoItem_EndsAgain_WithoutError()
    {
        var (controller, session, _) = NewControllerWithFactory(new FakeSession());
        await using var _d = controller;
        await PlayToEndedAsync(controller, session);
        var states = new ConcurrentQueue<PlaybackState>();
        var errors = new ConcurrentQueue<PlaybackError>();
        using var watch = controller.PlaybackStateChanged.Subscribe(
            new Relay<StateTransition<PlaybackState>>(t => states.Enqueue(t.Current))
        );
        using var errorWatch = controller.ErrorOccurred.Subscribe(new Relay<PlaybackError>(errors.Enqueue));
        session.InitializeThrows = NoItemOpens();

        var play = await controller.PlayAsync();

        // The play reports why nothing opened, and the player is back where it was.
        Assert.False(play.IsSuccess);
        Assert.Equal(ErrorCategory.Io, play.Error!.Category);
        Assert.Equal(PlaybackState.Ended, controller.State);
        Assert.DoesNotContain(PlaybackState.Error, states);
        Assert.Empty(errors);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task Play_FromAnEndWithNoSession_StartsTheQueue_AndIsRefusedWhenItHasNothing()
    {
        var (controller, session, factory) = NewControllerWithFactory(new FakeSession());
        await using var _d = controller;
        await PlayToEndedAsync(controller, session);
        session.InitializeThrows = NoItemOpens();
        Assert.False((await controller.PlayAsync()).IsSuccess);
        Assert.Equal(PlaybackState.Ended, controller.State);

        // Every item has failed to start: the queue reserves nothing, and Play is refused.
        var refused = await controller.PlayAsync();
        Assert.False(refused.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, refused.Error!.Category);
        Assert.Equal(PlaybackState.Ended, controller.State);

        // A jump or an enqueue gives the queue an item to start, and Play starts it.
        session.InitializeThrows = null;
        factory.Reservable = new FakeSource();
        var play = await controller.PlayAsync();

        Assert.True(play.IsSuccess, $"Play failed: {play.Error?.Message}");
        Assert.Equal(PlaybackState.Playing, controller.State);
        Assert.Equal(1, factory.Reserved);
        Assert.Equal(0, factory.Released);
    }

    [Fact]
    public async Task AnItemRecordedByTheHandlerOfTheFailureThatEndedTheQueue_ThatOpensNoItem_Ends()
    {
        var (controller, session) = NewController();
        await using var _ = controller;
        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        var states = new ConcurrentQueue<PlaybackState>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = controller.PlaybackStateChanged.Subscribe(
            new Relay<StateTransition<PlaybackState>>(t =>
            {
                states.Enqueue(t.Current);
                if (t.Current is PlaybackState.Ended or PlaybackState.Error)
                    ended.TrySetResult();
            })
        );
        using var replace = ReplaceOnFailure(controller, session);
        session.InitializeThrows = NoItemOpens();

        session.RaiseRecoverableError(ItemFailure);
        session.RaiseEndOfStream();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // Projection fires before destination entry actions (#901): drain the dispatch loop.
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.Off)).IsSuccess);

        Assert.DoesNotContain(PlaybackState.Error, states);
        Assert.Equal(PlaybackState.Ended, controller.State);
        Assert.Equal(2, Volatile.Read(ref session.InitializeCalls));
    }

    [Fact]
    public async Task Seek_FromEnded_WhenTheSessionHoldsNothingToSeek_IsRefused_AndStaysEnded()
    {
        // A playlist whose last item faulted keeps nothing at Ended (#170). The seek used to
        // succeed into Paused, and a Play after it reported Playing with nothing current.
        var (controller, session) = NewController();
        await using var _ = controller;
        await PlayToEndedAsync(controller, session);
        var warmUpCalls = Volatile.Read(ref session.WarmUpCalls);
        session.CanSeekFromEnded = false;

        var seek = await controller.SeekAsync(TimeSpan.Zero);

        Assert.False(seek.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, seek.Error!.Category);
        Assert.Equal(PlaybackState.Ended, controller.State);
        Assert.Equal(warmUpCalls, Volatile.Read(ref session.WarmUpCalls));
        Assert.Equal(0, Volatile.Read(ref session.SeekCalls));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndOfStream_UnderRepeatOne_EndsPlayback_PlayingOrPaused(bool paused)
    {
        // The controller used to run its loop rewind on an end-of-stream under One and stay
        // Playing, or drop the trigger while Paused. Its session reports one only once it has
        // finished, whatever the mode, so both end.
        var (controller, session) = NewController(RepeatMode.One);
        await using var _ = controller;
        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();
        if (paused)
            Assert.True((await controller.PauseAsync()).IsSuccess);

        var endedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (
            controller.PlaybackStateChanged.Subscribe(
                new Relay<StateTransition<PlaybackState>>(t =>
                {
                    if (t.Current == PlaybackState.Ended)
                        endedTcs.TrySetResult();
                })
            )
        )
        {
            session.RaiseEndOfStream();
            await CompletesWithin(endedTcs.Task, TimeSpan.FromSeconds(5));
        }

        Assert.Equal(PlaybackState.Ended, controller.State);
        Assert.Equal(0, Volatile.Read(ref session.SeekCalls));
    }

    [Fact]
    public async Task Unload_FromPlaying_DisposesSession_AndReachesUnloaded()
    {
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        var unload = await controller.UnloadAsync();

        Assert.True(unload.IsSuccess);
        Assert.Equal(PlaybackState.Unloaded, controller.State);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task PlayBeforeLoad_IsRejected_InvalidOperation()
    {
        // The stale/invalid-trigger drop branch routed through CanFirePlayback: Play from
        // Idle is not handled by the pure core (and not permitted by Stateless) → fail.
        var (controller, _) = NewController();
        await using var _disp = controller;

        var result = await controller.PlayAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCategory.InvalidOperation, result.Error?.Category);
        Assert.Equal(PlaybackState.Idle, controller.State);
    }

    [Fact]
    public async Task LoadFailure_RoutesToError()
    {
        // InitializeSession faults → the shell routes FatalError as a load failure and
        // LoadAsync surfaces it; the machine lands in Error.
        var session = new FakeSession { InitializeThrows = new InvalidOperationException("nope") };
        var clock = new PlaybackClock(new FakeTimeProvider());
        await using var controller = new PlaybackControllerCore(
            NullLogger<PlaybackControllerCore>.Instance,
            new FakeSessionFactory(session),
            clock,
            Microsoft.Extensions.Options.Options.Create(new FrameFlowPlaybackOptions())
        );

        var result = await controller.LoadAsync(new FakeSource());

        Assert.False(result.IsSuccess);
        Assert.Equal(PlaybackState.Error, controller.State);
    }

    [Fact]
    public async Task LoadFromError_ResetsAndLoads()
    {
        // #758: Error accepted only Reset, which nothing fired, so a controller there could only
        // be disposed. A load now leaves it.
        var session = new FakeSession { InitializeThrows = new InvalidOperationException("nope") };
        var clock = new PlaybackClock(new FakeTimeProvider());
        await using var controller = new PlaybackControllerCore(
            NullLogger<PlaybackControllerCore>.Instance,
            new FakeSessionFactory(session),
            clock,
            Microsoft.Extensions.Options.Options.Create(new FrameFlowPlaybackOptions())
        );
        Assert.False((await controller.LoadAsync(new FakeSource())).IsSuccess);
        Assert.Equal(PlaybackState.Error, controller.State);

        session.InitializeThrows = null;
        var result = await controller.LoadAsync(new FakeSource());

        Assert.True(result.IsSuccess);
        Assert.Equal(PlaybackState.Paused, controller.State);
        Assert.Equal(2, session.InitializeCalls);
    }

    [Fact]
    public async Task WarmUpFailure_RoutesToError_AsLoadFailure()
    {
        // The second loading-fault path (distinct from InitializeSession): WarmUp faults
        // during InitialBuffering → the interpreter abandons the BufferReady auto-chain and
        // routes FatalError from InitialBuffering, so LoadAsync surfaces the failure and the
        // machine lands in Error.
        var session = new FakeSession { WarmUpThrows = new InvalidOperationException("cold") };
        var clock = new PlaybackClock(new FakeTimeProvider());
        await using var controller = new PlaybackControllerCore(
            NullLogger<PlaybackControllerCore>.Instance,
            new FakeSessionFactory(session),
            clock,
            Microsoft.Extensions.Options.Options.Create(new FrameFlowPlaybackOptions())
        );

        var result = await controller.LoadAsync(new FakeSource());

        Assert.False(result.IsSuccess);
        Assert.Equal(PlaybackState.Error, controller.State);
        // InitializeAsync succeeded; the fault came from WarmUpAsync.
        Assert.Equal(1, session.InitializeCalls);
        Assert.Equal(1, session.WarmUpCalls);
        // The Error entry disposed the session.
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task Pause_FromPlaying_StopsTickerThenPausesSession_AndReachesPaused()
    {
        // The Pause cell is [StopTicker (Playing OnExit), PauseSession (Paused OnEntry)] —
        // the one transition with both an exit and an entry effect. Exercises that the
        // interpreter runs the session pause and lands the public projection at Paused.
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();
        Assert.Equal(PlaybackState.Playing, controller.State);

        var pause = await controller.PauseAsync();

        Assert.True(pause.IsSuccess, pause.Error?.Message);
        Assert.Equal(PlaybackState.Paused, controller.State);
        Assert.Equal(1, session.PauseCalls);
    }

    [Fact]
    public async Task Pause_Projection_FiresAtExitEntryBoundary_BeforeEntryEffect()
    {
        // Locks the OnTransitioned projection point: Stateless raised OnTransitioned after
        // OnExit and BEFORE OnEntry (ExitAsync → State=dest → OnTransitioned → EnterStateAsync).
        // So a subscriber observing the Playing→Paused public event must see the session NOT
        // yet paused (PauseSession is the destination's OnEntry effect, which runs after the
        // projection). This is the exit→entry ordering the action interpreter preserves.
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        int pauseCallsAtProjection = -1;
        using var sub = controller.PlaybackStateChanged.Subscribe(
            new Relay<StateTransition<PlaybackState>>(t =>
            {
                if (t.Current == PlaybackState.Paused)
                    pauseCallsAtProjection = Volatile.Read(ref session.PauseCalls);
            })
        );

        await controller.PauseAsync();

        Assert.Equal(PlaybackState.Paused, controller.State);
        // The projection fired before the PauseSession entry effect.
        Assert.Equal(0, pauseCallsAtProjection);
        // ...and the entry effect did run, after the projection.
        Assert.Equal(1, Volatile.Read(ref session.PauseCalls));
    }

    [Fact]
    public async Task BufferUnderrunThenReady_ReturnsToPlaying_WithoutReplayingSession()
    {
        // Rebuffering × BufferReady → Playing is [StartTicker] only — BufferReady is NOT the
        // Play trigger, so the session is not re-played (PlaySession does not run). Locks the
        // "BufferReady restarts the ticker but not playback" cell through the real dispatch.
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();
        Assert.Equal(1, session.PlayCalls);

        var rebufferingTcs = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var playingAgainTcs = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var sub = controller.PlaybackStateChanged.Subscribe(
            new Relay<StateTransition<PlaybackState>>(t =>
            {
                if (t.Current == PlaybackState.Rebuffering)
                    rebufferingTcs.TrySetResult();
                else if (t.Current == PlaybackState.Playing)
                    playingAgainTcs.TrySetResult();
            })
        );

        // Underrun: Playing → Rebuffering (stop ticker).
        session.RaiseBufferUnderrun();
        await rebufferingTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PlaybackState.Rebuffering, controller.State);

        // Refill: Rebuffering → Playing (start ticker only).
        session.RaiseBufferReady();
        await playingAgainTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PlaybackState.Playing, controller.State);

        // The session was played exactly once (the original Play) — the rebuffer recovery
        // did NOT issue a second PlayAsync.
        Assert.Equal(1, Volatile.Read(ref session.PlayCalls));
    }

    [Fact]
    public async Task Seek_FromEnded_RoutesThroughPlaybackReWarm_AndLaunchesSeek()
    {
        // Seek from Ended is the parameterized-trigger + auto-chain path: the playback
        // machine routes Ended → InitialBuffering → (WarmUp) → Paused (re-warm), and the
        // shell then launches the real seek to the requested position via the seek runner.
        var (controller, session) = NewController();
        await using var _ = controller;

        await controller.LoadAsync(new FakeSource());
        await controller.PlayAsync();

        var endedTcs = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using (
            controller.PlaybackStateChanged.Subscribe(
                new Relay<StateTransition<PlaybackState>>(t =>
                {
                    if (t.Current == PlaybackState.Ended)
                        endedTcs.TrySetResult();
                })
            )
        )
        {
            session.RaiseEndOfStream();
            await endedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(PlaybackState.Ended, controller.State);
        var warmUpsBeforeSeek = Volatile.Read(ref session.WarmUpCalls);

        var seek = await controller.SeekAsync(TimeSpan.FromSeconds(3));

        Assert.True(seek.IsSuccess, seek.Error?.Message);
        // The Ended-seek re-warmed (a second WarmUp via the InitialBuffering re-entry) and
        // settled back at Paused.
        Assert.Equal(PlaybackState.Paused, controller.State);
        Assert.True(
            Volatile.Read(ref session.WarmUpCalls) > warmUpsBeforeSeek,
            "Ended-seek did not re-warm through the InitialBuffering re-entry."
        );

        // The real seek to the requested position reached the session.
        await CompletesWithin(session.FirstSeek.Task, TimeSpan.FromSeconds(5));
        Assert.True(
            Volatile.Read(ref session.SeekCalls) >= 1,
            "Ended-seek did not launch the session seek runner."
        );
    }

    // ── The order commands reach the session in ─────────────────────────────

    [Fact]
    public async Task ASeek_HasReachedTheSession_WhenItIsAccepted_SoWhatFollowsCannotOvertakeIt()
    {
        var (controller, session) = NewController();
        await using var _ = controller;
        await controller.LoadAsync(new FakeSource());

        // Nothing is waited for but the acceptance, after which a pool thread may still have to start.
        Assert.True((await controller.SeekAsync(TimeSpan.FromSeconds(3))).IsSuccess);
        Assert.Equal(["seek 3"], session.Calls);

        var play = controller.PlayAsync();
        var second = controller.SeekAsync(TimeSpan.FromSeconds(4));
        var pause = controller.PauseAsync();
        foreach (var command in new[] { play, second, pause })
            Assert.True((await command.WaitAsync(TimeSpan.FromSeconds(30))).IsSuccess);
        Assert.Equal(["seek 3", "play", "seek 4", "pause"], session.Calls);
    }

    [Fact]
    public async Task AStepReachesTheSession_AfterTheSeekBeforeIt_AndBeforeThePlayAfterIt()
    {
        var (controller, session) = NewController();
        await using var _ = controller;
        await controller.LoadAsync(new FakeSource());

        // Each is sent without waiting for the one before.
        var seek = controller.SeekAsync(TimeSpan.FromSeconds(3));
        var step = controller.StepAsync(StepDirection.Forward);
        var play = controller.PlayAsync();
        await Task.WhenAll(seek, step, play).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["seek 3", "step Forward", "play"], session.Calls);
    }

    [Fact]
    public async Task AStepTheSessionThrowsOnAtOnce_FailsItsCall_AndThePlayer_AndTheDispatchLoopGoesOn()
    {
        var thrown = new InvalidOperationException("Refused before any await.");
        var session = new FakeSession { StepThrows = thrown };
        var (controller, _, _) = NewControllerWithFactory(session);
        await using var _d = controller;
        var raised = new TaskCompletionSource<PlaybackError>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var errors = controller.ErrorOccurred.Subscribe(new Relay<PlaybackError>(e => raised.TrySetResult(e)));
        await controller.LoadAsync(new FakeSource());

        var step = await controller.StepAsync(StepDirection.Backward).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Same(thrown, step.Error?.Inner);
        Assert.Same(thrown, (await raised.Task.WaitAsync(TimeSpan.FromSeconds(30))).Inner);
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.One).WaitAsync(TimeSpan.FromSeconds(30))).IsSuccess);
        Assert.Equal(PlaybackState.Error, controller.State);
    }

    [Fact]
    public async Task ASeekTheSessionThrowsOnAtOnce_FailsThePlayer_AndTheDispatchLoopGoesOn()
    {
        var thrown = new InvalidOperationException("Refused before any await.");
        var session = new FakeSession { SeekThrows = thrown };
        var (controller, _, _) = NewControllerWithFactory(session);
        await using var _d = controller;
        var raised = new TaskCompletionSource<PlaybackError>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var errors = controller.ErrorOccurred.Subscribe(new Relay<PlaybackError>(e => raised.TrySetResult(e)));
        await controller.LoadAsync(new FakeSource());

        // Accepted, as any seek is: the failure is its outcome.
        Assert.True((await controller.SeekAsync(TimeSpan.FromSeconds(3))).IsSuccess);

        Assert.Same(thrown, (await raised.Task.WaitAsync(TimeSpan.FromSeconds(30))).Inner);
        Assert.True((await controller.SetRepeatModeAsync(RepeatMode.One).WaitAsync(TimeSpan.FromSeconds(30))).IsSuccess);
        Assert.Equal(PlaybackState.Error, controller.State);
        Assert.Equal(SeekState.NotSeeking, controller.SeekingState);
    }

    [Fact]
    public async Task AnOutcomeThatIsThereAtOnce_DoesNotHoldTheDispatchLoop_WhenItsQueueIsFull()
    {
        var session = new FakeSession
        {
            PlayBlocker = new(TaskCreationOptions.RunContinuationsAsynchronously),
            SeekThrows = new InvalidOperationException("Refused before any await."),
        };
        var (controller, _, _) = NewControllerWithFactory(session);
        await using var _d = controller;
        await controller.LoadAsync(new FakeSource());

        // The loop is inside a play while a seek and more commands than the queue holds pile up. The
        // seek's outcome then finds no room until the loop makes some.
        var commands = new List<Task<Result>> { controller.PlayAsync() };
        await session.PlayEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        commands.Add(controller.SeekAsync(TimeSpan.FromSeconds(3)));
        for (var i = 0; i < 200; i++)
            commands.Add(controller.SetRepeatModeAsync(i % 2 == 0 ? RepeatMode.One : RepeatMode.Off));
        session.PlayBlocker.SetResult();

        foreach (var result in await Task.WhenAll(commands).WaitAsync(TimeSpan.FromSeconds(30)))
            Assert.True(result.IsSuccess, result.Error?.Message);
    }

    // Waits for a signal without throwing when it does not come, so the assertion that follows
    // reports what went wrong instead of a bare TimeoutException. The bound is a safety net: the
    // signal arrives in microseconds when the behaviour is right (ADR-0072).
    private static async Task CompletesWithin(Task signal, TimeSpan bound)
    {
        try
        {
            await signal.WaitAsync(bound);
        }
        catch (TimeoutException)
        {
            // The assertion after the call names the failure.
        }
    }

    // ── Fakes ───────────────────────────────────────────────────────────

    private sealed class FakeSource : IMediaSource
    {
        public string DisplayName => "fake";
        public Uri? Uri => null;
        public string? FilePath => null;
        public bool IsSeekable => true;
    }

    private sealed class FakeSessionFactory(FakeSession session) : IPlaybackSessionFactory
    {
        private readonly FakeSession _session = session;

        /// <summary>What a queue-backed factory would start a controller at Idle with.</summary>
        public IMediaSource? Reservable;

        public int Reserved;
        public int Released;

        public IPlaybackSession CreateSession(IPlaybackClock clock, SessionCallbacks callbacks)
        {
            _session.Bind(callbacks);
            return _session;
        }

        public IMediaSource? ReserveStart()
        {
            if (Reservable is null)
                return null;
            Reserved++;
            return Reservable;
        }

        public void ReleaseStart() => Released++;
    }

    /// <summary>
    /// A scriptable in-memory <see cref="IPlaybackSession"/>: counts lifecycle calls,
    /// can raise the session→controller callbacks on demand (end-of-stream, worker
    /// fault), and can be told to throw from <c>InitializeAsync</c>. No FFmpeg, no real
    /// pipeline. The same instance is handed back on every <c>CreateSession</c> so a
    /// replay (which disposes + recreates) can be observed through one object.
    /// </summary>
    private sealed class FakeSession : IPlaybackSession
    {
        private SessionCallbacks _callbacks;

        public int InitializeCalls;
        public int WarmUpCalls;
        public int PlayCalls;
        public int PauseCalls;
        public int SeekCalls;
        public bool Disposed;
        public Exception? InitializeThrows;
        public Exception? WarmUpThrows;

        /// <summary>When set, <see cref="SeekAsync"/> throws it before it returns a task.</summary>
        public Exception? SeekThrows;

        private readonly ConcurrentQueue<string> _calls = new();

        /// <summary>The plays, pauses, seeks and steps, in the order they came.</summary>
        public string[] Calls => [.. _calls];

        /// <summary>The run the session reports. A test advances it to stand for a seek.</summary>
        public int RunNumber { get; set; }

        /// <summary>What this session reports it is presenting. Settable for the stall tests.</summary>
        public SessionPresentation Presentation { get; set; } = SessionPresentation.Empty;

        private static readonly MediaInfo Info = new(
            ContainerName: "fake",
            Duration: TimeSpan.FromSeconds(10),
            VideoStreams: [],
            AudioStreams: []
        );

        public void Bind(SessionCallbacks callbacks)
        {
            _callbacks = callbacks;
            // A fresh CreateSession (initial load or replay) re-arms the session.
            Disposed = false;
        }

        public void RaiseEndOfStream() => _callbacks.OnEndOfStream();

        public void RaiseWorkerFault(Exception ex) => _callbacks.OnWorkerFaulted(ex);

        public void RaiseRecoverableError(PlaybackError error) =>
            _callbacks.OnRecoverableError(error);

        public void RaiseCurrentItemChanged(MediaInfo info) =>
            _callbacks.OnCurrentItemChanged(info);

        public void RaiseLoopRestarted(int loopCount, TimelineId timeline = default) =>
            _callbacks.OnLoopRestarted(loopCount, TestItem, timeline);

        public void RaiseItemFailed(PlaybackError error) =>
            _callbacks.OnItemFailed(TestItem, PlaylistItemFailure.CouldNotStart, error);

        /// <summary>A stand-in item: these tests assert on dispatch, not on which item it was.</summary>
        private static readonly PlaylistItem TestItem = new(new FakeSource());

        /// <summary>The callbacks from the most recent <c>CreateSession</c>.</summary>
        public SessionCallbacks Callbacks => _callbacks;

        public void RaiseBufferUnderrun() => _callbacks.OnBufferUnderrun();

        public void RaiseBufferReady() => _callbacks.OnBufferReady();

        public MediaInfo? MediaInfo => Info;
        public TimeSpan Duration => Info.Duration;

        public bool ReplayAvailable { get; set; } = true;

        public bool TryBeginReplay() => ReplayAvailable;

        /// <summary>Stands for a jump recorded after this session reported its end.</summary>
        public bool HasStartWaiting { get; set; }

        public bool CanSeekFromEnded { get; set; } = true;

        public ValueTask InitializeAsync(
            IMediaSource source,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref InitializeCalls);
            if (InitializeThrows is { } ex)
                throw ex;
            return ValueTask.CompletedTask;
        }

        public ValueTask WarmUpAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref WarmUpCalls);
            if (WarmUpThrows is { } ex)
                throw ex;
            return ValueTask.CompletedTask;
        }

        public ValueTask PlayAsync(CancellationToken cancellationToken = default)
        {
            _calls.Enqueue("play");
            Interlocked.Increment(ref PlayCalls);
            if (PlayBlocker is { } blocker)
            {
                PlayEntered.TrySetResult();
                return new ValueTask(blocker.Task);
            }
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// When set, <see cref="PlayAsync"/> completes <see cref="PlayEntered"/> and then waits
        /// for this, holding the controller's dispatch loop inside the play.
        /// </summary>
        public TaskCompletionSource? PlayBlocker;

        public TaskCompletionSource PlayEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask PauseAsync(CancellationToken cancellationToken = default)
        {
            _calls.Enqueue("pause");
            Interlocked.Increment(ref PauseCalls);
            return ValueTask.CompletedTask;
        }

        public ValueTask SeekToFrameAsync(TimeSpan position, long request, CancellationToken cancellationToken) =>
            SeekAsync(position, cancellationToken);

        /// <summary>When set, <see cref="StepAsync"/> throws it before it returns a task.</summary>
        public Exception? StepThrows;

        public ValueTask StepAsync(StepDirection direction, long request, CancellationToken cancellationToken)
        {
            _calls.Enqueue($"step {direction}");
            _callbacks.OnStillFrameLanded(
                request,
                StepThrows is { } failure ? StillFrameLanding.Failed(failure) : StillFrameLanding.Superseded,
                TimelineId.None
            );
            if (StepThrows is { } ex)
                throw ex;
            return ValueTask.CompletedTask;
        }

        public ValueTask SeekAsync(
            TimeSpan position,
            CancellationToken cancellationToken = default
        )
        {
            _calls.Enqueue($"seek {position.TotalSeconds}");
            Interlocked.Increment(ref SeekCalls);
            FirstSeek.TrySetResult();
            if (SeekThrows is { } ex)
                throw ex;
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Completes on the first <see cref="SeekAsync"/>.
        /// </summary>
        public TaskCompletionSource FirstSeek { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, <see cref="DisposeAsync"/> throws it.</summary>
        public Exception? DisposeThrows;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            if (DisposeThrows is { } ex)
                throw ex;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Seek_ExposesSeekPendingDuringFirstTransition_AndSeekInProgressDuringSecond()
    {
        var session = new FakeSession();
        var (controller, _, _) = NewControllerWithFactory(session);
        await using var _d = controller;
        await controller.LoadAsync(new FakeSource());

        var observed = new List<(SeekState From, SeekState To, SeekState Current)>();
        using var sub = controller.SeekStateChanged.Subscribe(
            new Relay<StateTransition<SeekState>>(t =>
                observed.Add((t.Previous, t.Current, controller.SeekingState))
            )
        );

        var result = await controller.SeekAsync(TimeSpan.FromSeconds(1));
        Assert.True(result.IsSuccess);
        Assert.True(observed.Count >= 2);
        Assert.Equal((SeekState.NotSeeking, SeekState.SeekPending, SeekState.SeekPending), observed[0]);
        Assert.Equal((SeekState.SeekPending, SeekState.SeekInProgress, SeekState.SeekInProgress), observed[1]);
    }

    [Fact]
    public async Task Seek_WhenDisposedDuringSeekPendingTransition_DoesNotAdvanceOrStartSeek()
    {
        var session = new FakeSession();
        var (controller, _, _) = NewControllerWithFactory(session);
        await controller.LoadAsync(new FakeSource());

        var observed = new List<SeekState>();
        Task? disposeTask = null;
        using var sub = controller.SeekStateChanged.Subscribe(
            new Relay<StateTransition<SeekState>>(t =>
            {
                observed.Add(t.Current);
                if (t.Current == SeekState.SeekPending)
                    disposeTask = controller.DisposeAsync().AsTask();
            })
        );

        var result = await controller.SeekAsync(TimeSpan.FromSeconds(1));
        Assert.NotNull(disposeTask);
        await disposeTask;

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain(SeekState.SeekInProgress, observed);
        Assert.Equal(SeekState.NotSeeking, controller.SeekingState);
        Assert.Equal(0, Volatile.Read(ref session.SeekCalls));
    }

    [Fact]
    public async Task Seek_WhenDisposedDuringSeekInProgressTransition_DoesNotStartSeekAndResetsSeekState()
    {
        var session = new FakeSession();
        var (controller, _, _) = NewControllerWithFactory(session);
        await controller.LoadAsync(new FakeSource());

        Task? disposeTask = null;
        using var sub = controller.SeekStateChanged.Subscribe(
            new Relay<StateTransition<SeekState>>(t =>
            {
                if (t.Current == SeekState.SeekInProgress)
                    disposeTask = controller.DisposeAsync().AsTask();
            })
        );

        var result = await controller.SeekAsync(TimeSpan.FromSeconds(1));
        Assert.NotNull(disposeTask);
        await disposeTask;

        Assert.False(result.IsSuccess);
        Assert.Equal(SeekState.NotSeeking, controller.SeekingState);
        Assert.Equal(0, Volatile.Read(ref session.SeekCalls));
    }

    private sealed class Relay<T>(Action<T> onNext) : IObserver<T>
    {
        private readonly Action<T> _onNext = onNext;

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(T value) => _onNext(value);
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Media.Core;
using FrameFlow.Playback.Commands;
using FrameFlow.Playback.Core;
using FrameFlow.Playback.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FrameFlow.Playback;

/// <summary>
/// Core playback controller managing three orthogonal state machines (primary playback,
/// seeking, repeat) with channel-serialized command dispatch. All public commands are
/// thin wrappers around <see cref="PostAndWaitAsync"/> that serialize through a bounded
/// channel and are processed sequentially on the dispatch loop.
/// </summary>
/// <remarks>
/// <para>
/// The primary playback machine is the pure <see cref="PlaybackProtocol"/> fold executed
/// by the shell's action interpreter (<see cref="RunPlaybackAsync"/>); the seeking phase,
/// repeat mode, seek supersession, pending drain commands, and pre-protocol command routes
/// are decided by the pure <see cref="PlaybackCoordinationProtocol"/> (#752).
/// </para>
/// <para>
/// The machine is driven against the internal fine-grained
/// <see cref="InternalPlaybackState"/> enum so that loading substates remain available
/// for dispatch logic and diagnostics. Consumers observe the collapsed public
/// <see cref="PlaybackState"/> surface — loading substates project to
/// <see cref="PlaybackState.Loading"/> and are emitted only on the first entry so
/// observers do not see redundant <c>Loading → Loading</c> transitions.
/// </para>
/// </remarks>
internal sealed partial class PlaybackControllerCore : IPlaybackController, IAsyncDisposable
{
    // ── Primary playback state ─────────────────────────────────────────
    // The primary playback machine is no longer a Stateless StateMachine: the
    // pure PlaybackProtocol.Advance fold is the DECISION authority and the
    // dispatch shell's action interpreter (RunPlaybackAsync) is the EXECUTOR
    // (architecture review §2.1; ADR-0055's sibling pattern one layer up). The
    // single source of truth for the current internal state is this field,
    // mutated only on the dispatch loop thread (the OnTransitioned projection
    // point). The seeking and repeat regions remain Stateless — they were never
    // part of the lifted transition table.
    private InternalPlaybackState _state = InternalPlaybackState.Idle;
    private PlaybackCoordinationState _coordination = PlaybackCoordinationState.Initial();

    // ── Command channel ────────────────────────────────────────────────
    private readonly Channel<IPlayerCommand> _commandChannel =
        Channel.CreateBounded<IPlayerCommand>(
            new BoundedChannelOptions(64)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait,
            }
        );

    // Holds the dispatch loop until it ends (ADR-0086, decision 1). The dispose stops it first
    // thing, which cancels the token the loop passes to the session operations it awaits. That
    // interrupts an open or a play waiting on a stalled source (#709), so the dispose's wait for
    // the loop ends (#719). The loop goes on draining the channel until the dispose completes it.
    private readonly WorkScope _loop = new();

    // The dispatch loop's token, from _loop: written as the loop starts, and read only on it.
    private CancellationToken _loopToken;

    /// <summary>The factory this controller creates its sessions with.</summary>
    internal IPlaybackSessionFactory SessionFactory => _sessionFactory;

    // ── Observable subjects ────────────────────────────────────────────
    private readonly PlaybackSubject<StateTransition<PlaybackState>> _playbackStateSubject = new();
    private readonly PlaybackSubject<StateTransition<SeekState>> _seekStateSubject = new();
    private readonly PlaybackSubject<StateTransition<RepeatMode>> _repeatModeSubject = new();
    private readonly PlaybackSubject<LoopRestarted> _loopRestartedSubject = new();
    private readonly PlaybackSubject<PlaylistItemFailed> _itemFailedSubject = new();
    private readonly PlaybackSubject<PlaylistItemLooped> _itemLoopedSubject = new();
    private readonly PlaybackSubject<LoopStalled> _loopStalledSubject = new();
    private readonly PlaybackSubject<PlaylistItemStalled> _itemStalledSubject = new();
    private readonly PlaybackSubject<PlaybackError> _errorSubject = new();
    private readonly PlaybackSubject<TimeSpan> _positionTickSubject = new();

    // ── Loop-stall watchdog ────────────────────────────────────────────
    // Folds each position tick through the pure LoopStallEvaluator to catch a
    // failed RepeatMode.One restart (position overruns duration while the clock
    // keeps advancing — the "frozen frame, seeker still moving" failure). The
    // evaluator + edge flag are mutated only on the position-tick callback (a
    // single producer), so they need no lock. The current verdict is mirrored
    // into volatile fields so GetDiagnostics can surface it as level-triggered
    // state (ADR-0034), alongside the edge-triggered LoopStalled observable and
    // the LoopStallMetrics counter.
    // Built in the constructor rather than inline, because its timeout has to be converted with
    // the frequency of the clock whose timestamps it will be fed.
    private LoopStallEvaluator _loopStallEvaluator;

    /// <summary>How long an overrun must persist before it counts as a stall.</summary>
    internal static readonly TimeSpan LoopStallTimeout = TimeSpan.FromSeconds(2);
    private bool _loopWasStalled;
    private volatile bool _loopStalledNow;

    private long _loopOverrunTicks;
    private IDisposable? _loopStallSubscription;

    // ── Session ────────────────────────────────────────────────────────
    private readonly IPlaybackSessionFactory _sessionFactory;
    private IPlaybackSession? _session;

    /// <summary>
    /// The session a diagnostics poll reads, paired with the generation that identifies it.
    /// </summary>
    /// <remarks>
    /// One field, not two, and that is the whole point. <c>GetDiagnostics</c> runs on the
    /// caller's thread while <c>CreateSession</c> runs on the action pump, so reading the
    /// session and the generation separately lets a load land between them. Both orderings
    /// are silently wrong: old counters stamped with the new generation, or new counters
    /// stamped with the old one. Either way the next poll matches generations, is treated as
    /// comparable, and the reset that <see cref="PlaybackDiagnosticsSnapshot.SessionGeneration"/>
    /// exists to force never fires -- the counters went backwards instead, and
    /// <c>DiagnosticsInterpreter</c> swallows that. Publishing both in a single reference
    /// makes reading them apart impossible rather than merely discouraged.
    /// </remarks>
    private sealed record SessionBinding(IPlaybackSession? Session, int Generation)
    {
        /// <summary>No session loaded. Generation 0 is the never-loaded seed.</summary>
        public static SessionBinding Unloaded { get; } = new(null, 0);
    }

    // Written only on the action pump (CreateSession / DisposeSessionAsync), read from any
    // thread by GetDiagnostics. Volatile on both sides so the record's fields are visible
    // before the reference is.
    private SessionBinding _sessionBinding = SessionBinding.Unloaded;
    private IMediaSource? _loadedSource;

    // ── Loaded-media snapshot (captured after InitializeAsync succeeds) ──
    // Per ADR-0028 §6, Duration and MediaInfo are captured when loading
    // completes, so the controller caches them directly rather than delegating
    // through the session on every consumer access. A playlist session replaces
    // them at each item boundary through OnCurrentItemChanged (ADR-0062), which
    // the dispatch loop applies. Both are cleared when the session is disposed.
    private MediaInfo? _loadedMediaInfo;
    private TimeSpan _loadedDuration;

    // The latest current item a playlist session reported and the dispatch loop has not yet
    // applied. See PostCurrentItemChanged.
    private sealed record CurrentItemUpdate(MediaInfo? Info, int SessionGeneration);

    private CurrentItemUpdate? _pendingCurrentItem;

    // ── Active seek orchestration ──────────────────────────────────────

    // Holds each seek runner until it ends, also once a later seek has cancelled it (ADR-0086,
    // decision 1). The dispose stops it once the dispatch loop, which starts every runner, has
    // ended, and waits for the runners before the session goes.
    private readonly WorkScope _seekRunners = new();
    private CancellationTokenSource? _activeSeekCancellation;
    private readonly Dictionary<long, FireTriggerCommand> _pendingDrainCommands = [];
    private long _nextDrainCommandId;

    // Shared by the steps taken since the last seek, which the next seek cancels. The dispatch loop's.
    private CancellationTokenSource? _stepCancellation;

    // The callers waiting for a seek's or a step's frame, by the number that goes down with the command and
    // comes back with the answer. A caller that stops waiting takes its own out, and the answer is then dropped.
    // [[frame-step-adr/D6]]
    private readonly ConcurrentDictionary<long, FrameRequest> _frameRequests = new();
    private long _nextFrameRequest;

    private sealed class FrameRequest
    {
        // Answered on the runtime's step loop or the pacer's thread, where no caller may run on.
        public TaskCompletionSource<Result<FrameLanding>> Landed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Whether a session was given it, which then answers it. The dispatch loop's.
        public bool Given { get; set; }
    }

    // ── Position ticker worker ─────────────────────────────────────────
    private readonly HoldingPlaybackClock _clock;
    private readonly IPlaybackClock _givenClock;

    /// <summary>
    /// The clock pacing playback: the one the caller injected, or the one the controller built for
    /// itself. Exposed for the tests that check a caller's clock is kept and that an injected
    /// TimeProvider drives the one it builds (#323).
    /// </summary>
    internal IPlaybackClock Clock => _givenClock;
    private readonly WorkerBinding<PositionTickerWorker> _tickerBinding;

    /// <summary>Whether a position ticker is running or stopping. For tests.</summary>
    internal bool TickerRunning => _tickerBinding.IsRunning;

    // ── Internal bookkeeping ───────────────────────────────────────────
    private readonly ILogger<PlaybackControllerCore> _logger;
    private PlaybackError? _pendingLoadFailure;

    // Every loop observed, from this controller's own loop or a session that loops internally. The
    // loop-stall watchdog reads it as its loop-count gate, so it only rises. A single source's
    // LoopRestarted carries it; a playlist's carries the session's per-item count instead.
    private int _loopCount;
    private readonly TimeProvider _timeProvider;

    // Runs the teardown once and has every other dispose wait for it (ADR-0086, decision 3). Its
    // HasBegun is the controller's disposed flag, read on the ticker's thread, on the session's
    // threads through the callbacks, and on callers' threads, so it is a volatile read.
    private readonly DisposeOnce _dispose = new();

    // The claims on the sinks the controller was built with (ADR-0085, decision 6). Released once
    // DisposeAsync has completed, which is after the last frame the controller sends has reached
    // its sink.
    private readonly IDisposable? _sinkClaims;

    private const string DisposeFailureMessage = "PlaybackController is disposing.";

    /// <summary>
    /// Initializes a new <see cref="PlaybackControllerCore"/> with all three state machines
    /// configured, a session factory for creating pipeline sessions, and the dispatch
    /// loop started. <c>sinkClaims</c> are the claims on the sinks the factory drives, which the
    /// controller now holds and releases at the end of <see cref="DisposeAsync"/>; null when
    /// nothing was claimed.
    /// </summary>
    public PlaybackControllerCore(
        ILogger<PlaybackControllerCore> logger,
        IPlaybackSessionFactory sessionFactory,
        IPlaybackClock clock,
        IOptions<FrameFlowPlaybackOptions>? playbackOptions = null,
        TimeProvider? timeProvider = null,
        IDisposable? sinkClaims = null
    )
    {
        // Wall time, not media time. IPlaybackClock above carries a position on the presentation
        // timeline, which seeks and pauses; the loop-stall watchdog needs elapsed real time and the
        // tick cadence that samples it. Both were read straight off Stopwatch and PeriodicTimer,
        // which is why no test could drive the stall path (#314).
        _timeProvider = timeProvider ?? TimeProvider.System;
        _loopStallEvaluator = LoopStallEvaluator.Create(
            LoopStallTimeout,
            _timeProvider.TimestampFrequency
        );
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _givenClock = clock ?? throw new ArgumentNullException(nameof(clock));
        _clock = new HoldingPlaybackClock(_givenClock);
        _sinkClaims = sinkClaims;
        _tickerBinding = new WorkerBinding<PositionTickerWorker>(
            () =>
                new PositionTickerWorker(
                    _clock,
                    _positionTickSubject,
                    _timeProvider,
                    () => PositionTickProcessed?.Invoke(),
                    _logger
                ),
            onError: null,
            timeProvider: _timeProvider,
            logger: _logger
        );

        // Initialize pure coordination state. The repeat region starts at the configured
        // initial mode (default: Off) so consumers can establish a starting repeat
        // preference via options without an imperative SetRepeatModeAsync call.
        var initialRepeatMode = playbackOptions?.Value?.InitialRepeatMode ?? RepeatMode.Off;
        Volatile.Write(ref _coordination, PlaybackCoordinationState.Initial(initialRepeatMode));
        _sessionFactory.RepeatModeChanged(initialRepeatMode);

        // Start the single-threaded dispatch loop.
        _loop.TryStart(
            "dispatch loop",
            ct =>
            {
                _loopToken = ct;
                return DispatchLoopAsync();
            }
        );

        // Loop-stall watchdog. The position ticker is alive precisely when this
        // failure manifests (state stays Playing and the clock keeps advancing),
        // so its 250ms cadence is the right sampling source — no extra timer.
        _loopStallSubscription = _positionTickSubject.Subscribe(OnPositionTickForLoopStall);
    }

    /// <summary>
    /// Folds one position tick through <see cref="LoopStallEvaluator"/> and raises
    /// <see cref="LoopStalled"/> once on the rising edge of a detected stall.
    /// Runs on the position ticker's loop (single producer of the evaluator state).
    /// </summary>
    private void OnPositionTickForLoopStall(TimeSpan position)
    {
        if (_dispose.HasBegun)
            return;

        // One read, before the fold, of one value. The session answers the repeat expectation and
        // the item from a single read of its queue, so the verdict below and the item the event
        // names describe the same instant. Two property reads would let an advance land between
        // them and attribute a stall to the item that started after the one that wedged.
        var presentation = Volatile.Read(ref _sessionBinding).Session?.Presentation
            ?? SessionPresentation.Empty;

        var effectiveEnd = presentation.ResolveEffectiveEnd(_loadedDuration);
        var sample = new LoopStallSample(
            NowTicks: _timeProvider.GetTimestamp(),
            PositionTicks: position.Ticks,
            DurationTicks: effectiveEnd.Ticks,
            ExpectsRepeat: presentation.ExpectsRepeat,
            Playing: IsActivelyPresenting,
            LoopCount: Volatile.Read(ref _loopCount)
        );

        var outcome = _loopStallEvaluator.Observe(in sample);
        _loopStallEvaluator = outcome.Next;

        // Mirror the current verdict into the level-triggered state that
        // GetDiagnostics reads (ADR-0034 poll surface).
        _loopStalledNow = outcome.Stalled;
        Volatile.Write(ref _loopOverrunTicks, outcome.Stalled ? outcome.OverrunTicks : 0);

        if (outcome.Stalled && !_loopWasStalled)
        {
            _loopWasStalled = true;
            var overrun = TimeSpan.FromSeconds(
                (double)outcome.OverrunTicks / _timeProvider.TimestampFrequency
            );
            LoopStallMetrics.RecordLoopStall();
            LogLoopStalled(
                sample.LoopCount,
                position.TotalSeconds,
                effectiveEnd.TotalSeconds,
                overrun.TotalSeconds
            );
            // Constructed once and fanned out, item event first, as a failure and a loop are.
            // This one is raised on the position ticker's loop rather than the dispatch loop, so
            // the order is kept here rather than by a command carrying both.
            var stalled = new LoopStalled(sample.LoopCount, position, effectiveEnd, overrun);
            if (presentation.CurrentItem is { } stalledItem)
                _itemStalledSubject.OnNext(new PlaylistItemStalled(stalledItem, stalled));
            _loopStalledSubject.OnNext(stalled);
        }
        else if (!outcome.Stalled)
        {
            _loopWasStalled = false;
        }

    }

    /// <summary>
    /// Raised by the position ticker after a tick's observers have all run and before it waits for
    /// the next one, on the ticker's thread.
    /// </summary>
    /// <remarks>
    /// A test barrier, and deliberately not the <c>PositionTick</c> stream nor a signal raised from
    /// inside the fold. A subject calls its observers in no promised order and a signal raised from
    /// within one of them releases a caller while the others may still be running, so neither says
    /// what a test driving a fake clock needs to know: that the worker is done with this tick and
    /// ready for the next interval. This does. Same shape as the completion signals the camera
    /// pipeline exposes for its own shell tests.
    /// </remarks>
    internal event Action? PositionTickProcessed;

    // ── IPlaybackController — Commands ─────────────────────────────────

    /// <inheritdoc />
    public Task<Result> LoadAsync(
        IMediaSource source,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        return PostAndWaitAsync(
            new LoadCommand(source) { CancellationToken = cancellationToken },
            cancellationToken
        );
    }

    /// <inheritdoc />
    public Task<Result> UnloadAsync(CancellationToken cancellationToken = default) =>
        PostAndWaitAsync(
            new FireTriggerCommand(PlaybackTrigger.Unload)
            {
                CancellationToken = cancellationToken,
            },
            cancellationToken
        );

    /// <inheritdoc />
    public Task<Result> PlayAsync(CancellationToken cancellationToken = default) =>
        PostAndWaitAsync(
            new FireTriggerCommand(PlaybackTrigger.Play) { CancellationToken = cancellationToken },
            cancellationToken
        );

    /// <inheritdoc />
    public Task<Result> PauseAsync(CancellationToken cancellationToken = default) =>
        PostAndWaitAsync(
            new FireTriggerCommand(PlaybackTrigger.Pause) { CancellationToken = cancellationToken },
            cancellationToken
        );

    /// <inheritdoc />
    public Task<Result> SeekAsync(
        TimeSpan position,
        CancellationToken cancellationToken = default
    ) =>
        PostAndWaitAsync(
            new SeekCommand(position) { CancellationToken = cancellationToken },
            cancellationToken
        );

    /// <inheritdoc />
    public Task<Result<FrameLanding>> SeekToFrameAsync(
        TimeSpan position,
        CancellationToken cancellationToken = default
    ) =>
        PostAndWaitForFrameAsync(
            number => new SeekCommand(position, number) { CancellationToken = cancellationToken },
            cancellationToken
        );

    /// <inheritdoc />
    public Task<Result<FrameLanding>> StepAsync(
        StepDirection direction,
        CancellationToken cancellationToken = default
    ) =>
        PostAndWaitForFrameAsync(
            number => new StepCommand(direction, number) { CancellationToken = cancellationToken },
            cancellationToken
        );

    // The wait holds neither the command queue nor a lock: the command completes as any seek's does, and
    // the frame's answer completes this call's task off the thread it comes on. [[frame-step-adr/D6]]
    private async Task<Result<FrameLanding>> PostAndWaitForFrameAsync(
        Func<long, IPlayerCommand> create,
        CancellationToken cancellationToken
    )
    {
        var number = Interlocked.Increment(ref _nextFrameRequest);
        var request = new FrameRequest();
        _frameRequests[number] = request;
        try
        {
            var accepted = await PostAndWaitAsync(create(number), cancellationToken).ConfigureAwait(false);
            if (accepted.IsSuccess)
                return await request.Landed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

            // A dispose ends this call as it ends one whose seek or step had started.
            return _dispose.HasBegun ? FrameLandingResult.Superseded : Result<FrameLanding>.Fail(accepted.Error);
        }
        finally
        {
            _frameRequests.TryRemove(number, out _);
        }
    }

    /// <inheritdoc />
    public Task<Result> SetRepeatModeAsync(
        RepeatMode mode,
        CancellationToken cancellationToken = default
    ) =>
        PostAndWaitAsync(
            new SetRepeatCommand(mode) { CancellationToken = cancellationToken },
            cancellationToken
        );

    // ── IPlaybackController — State (read-only) ────────────────────────

    /// <inheritdoc />
    public PlaybackState State => _state.ToPublicState();

    /// <inheritdoc />
    public SeekState SeekingState => Volatile.Read(ref _coordination).SeekState;

    /// <inheritdoc />
    public RepeatMode RepeatMode => Volatile.Read(ref _coordination).RepeatMode;

    /// <inheritdoc />
    public bool IsActivelyPresenting =>
        _state == InternalPlaybackState.Playing
        && Volatile.Read(ref _coordination).SeekState == SeekState.NotSeeking;

    /// <inheritdoc />
    public TimeSpan Position
    {
        get
        {
            var position = _clock.Position;
            var duration = _loadedDuration;

            // Ended now fires when the last frame has finished being on screen, and the clock
            // is paused a command hop after that. Reporting the few milliseconds it ran in
            // between puts Position past the end of the media, which a progress bar cannot
            // draw and a caller cannot use. Before the last frame carried a display interval
            // the hop was hidden inside the margin Ended arrived early by, so this reads the
            // same as it always did anywhere but the end (#249).
            return _state == InternalPlaybackState.Ended
                && duration > TimeSpan.Zero
                && position > duration
                ? duration
                : position;
        }
    }

    /// <inheritdoc />
    public TimeSpan Duration => _loadedDuration;

    /// <inheritdoc />
    public MediaInfo? MediaInfo => _loadedMediaInfo;

    /// <inheritdoc />
    /// <remarks>
    /// ADR-0034: composes the pipeline snapshot from the live session (or
    /// <see cref="PipelineDiagnosticsSnapshot.Empty"/> when unloaded) with
    /// controller-owned state. Computes A/V drift from the audio sink's
    /// presentation time and the video sink's last-presented PTS — both
    /// fields ride out of the same <c>GetPipelineDiagnostics</c> call so
    /// the drift is computed against a coherent snapshot.
    /// </remarks>
    public PlaybackDiagnosticsSnapshot GetDiagnostics()
    {
        // One read: the counters below and the generation they are stamped with must
        // describe the same session. See SessionBinding.
        var binding = Volatile.Read(ref _sessionBinding);
        var pipeline =
            binding.Session?.GetPipelineDiagnostics() ?? PipelineDiagnosticsSnapshot.Empty;

        // A/V drift: positive = video ahead of audio. Null when either side
        // hasn't produced timed data yet. Computed from the snapshot fields
        // (no fresh subsystem read), so it inherits the snapshot's coherence.
        TimeSpan? avSyncDrift = null;
        var audioPts = pipeline.AudioSink.PresentationTime;
        var videoPts = pipeline.VideoSink.LastPresentedPresentationTime;
        if (videoPts is { } v && audioPts != TimeSpan.Zero && pipeline.AudioSink.IsActive)
        {
            avSyncDrift = v - audioPts;
        }

        var loopStalled = _loopStalledNow;
        TimeSpan? loopOverrun = loopStalled
            ? TimeSpan.FromSeconds(
                (double)Volatile.Read(ref _loopOverrunTicks) / _timeProvider.TimestampFrequency
            )
            : null;

        return new PlaybackDiagnosticsSnapshot(
            State: State,
            SeekingState: SeekingState,
            RepeatMode: RepeatMode,
            Position: Position,
            Duration: Duration,
            MediaInfo: MediaInfo,
            Pipeline: pipeline,
            AvSyncDrift: avSyncDrift,
            LoopStalled: loopStalled,
            LoopOverrun: loopOverrun,
            SessionGeneration: binding.Generation
        );
    }

    // ── IPlaybackController — Observable events ────────────────────────

    /// <inheritdoc />
    public IObservable<StateTransition<PlaybackState>> PlaybackStateChanged =>
        _playbackStateSubject;

    /// <inheritdoc />
    public IObservable<StateTransition<SeekState>> SeekStateChanged => _seekStateSubject;

    /// <inheritdoc />
    public IObservable<StateTransition<RepeatMode>> RepeatModeChanged => _repeatModeSubject;

    /// <inheritdoc />
    public IObservable<LoopRestarted> LoopRestarted => _loopRestartedSubject;

    /// <inheritdoc />
    public IObservable<PlaylistItemFailed> ItemFailed => _itemFailedSubject;

    /// <inheritdoc />
    public IObservable<PlaylistItemLooped> ItemLooped => _itemLoopedSubject;

    /// <inheritdoc />
    public IObservable<LoopStalled> LoopStalled => _loopStalledSubject;

    /// <inheritdoc />
    public IObservable<PlaylistItemStalled> ItemStalled => _itemStalledSubject;

    /// <inheritdoc />
    public IObservable<PlaybackError> ErrorOccurred => _errorSubject;

    /// <inheritdoc />
    public IObservable<TimeSpan> PositionTick => _positionTickSubject;

    // ── Internal trigger posting ───────────────────────────────────────

    /// <summary>
    /// Posts an <see cref="InternalTriggerCommand"/> to the command channel without
    /// blocking. Used by session callbacks to route triggers back through the
    /// single-threaded dispatch loop.
    /// </summary>
    /// <remarks>
    /// Failures (channel full or closed) are swallowed and logged — pipeline worker
    /// threads must never block or throw on callback invocation.
    /// </remarks>
    private void PostInternalAsync(
        PlaybackTrigger trigger,
        int sessionGeneration,
        Exception? error = null,
        int run = 0
    )
    {
        if (_dispose.HasBegun)
        {
            LogInternalTriggerIgnoredAfterDisposal(trigger.ToString());
            return;
        }

        var cmd = new InternalTriggerCommand(trigger)
        {
            Error = error,
            SessionGeneration = sessionGeneration,
            Run = run,
        };
        if (!_commandChannel.Writer.TryWrite(cmd))
        {
            LogInternalTriggerDropped(trigger.ToString());
        }
        else
        {
            LogInternalTriggerPosted(trigger.ToString());
        }
    }

    /// <summary>
    /// Posts an error a session carried on from to the command channel without blocking,
    /// so it reaches <see cref="ErrorOccurred"/> in order with the session's other
    /// notifications. Failures are swallowed and logged, as for
    /// <see cref="PostInternalAsync"/>.
    /// </summary>
    private void PostRecoverableError(
        PlaybackError error,
        int sessionGeneration,
        PlaylistItem? item = null,
        PlaylistItemFailure failure = PlaylistItemFailure.CouldNotStart
    )
    {
        if (_dispose.HasBegun)
            return;

        var cmd = new RecoverableErrorCommand(error, sessionGeneration, item, failure);
        if (!_commandChannel.Writer.TryWrite(cmd))
            LogRecoverableErrorDropped(error.Message);
    }

    /// <summary>
    /// Posts a loop a session that loops internally reported to the command channel without
    /// blocking, so it reaches <see cref="LoopRestarted"/> in order with the session's other
    /// notifications. Failures are swallowed and logged, as for <see cref="PostInternalAsync"/>.
    /// </summary>
    private void PostLoopRestarted(
        int loopCount,
        int sessionGeneration,
        PlaylistItem? item,
        TimelineId timeline
    )
    {
        if (_dispose.HasBegun)
            return;

        if (
            !_commandChannel.Writer.TryWrite(
                new LoopRestartedCommand(loopCount, sessionGeneration, item, timeline)
            )
        )
            LogLoopRestartedDropped(loopCount);
    }

    /// <summary>
    /// Stores a playlist session's new current item and wakes the dispatch loop to apply it.
    /// </summary>
    /// <remarks>
    /// The update is state, and only the latest one matters, so it is stored rather than
    /// queued: a later item's replaces an earlier one's still waiting. The session calls this
    /// under its transition gate, so one session's updates are stored in hand-off order. The
    /// dispatch loop takes the stored update at the top of every iteration
    /// (<see cref="ApplyPendingCurrentItem"/>), so if the wake-up finds the command channel
    /// full, the update is applied before the next command the loop dispatches.
    /// </remarks>
    private void PostCurrentItemChanged(MediaInfo? info, int sessionGeneration)
    {
        if (_dispose.HasBegun)
            return;

        // A report from a session the controller has replaced is dropped here, before it can
        // take the slot. Generations only rise, so one that slips past this read is still never
        // allowed to replace a newer session's update waiting in the slot.
        var currentGeneration = Volatile.Read(ref _sessionBinding).Generation;
        if (sessionGeneration != currentGeneration)
        {
            LogStaleCurrentItemChange(sessionGeneration, currentGeneration);
            return;
        }

        var update = new CurrentItemUpdate(info, sessionGeneration);
        while (true)
        {
            var pending = Volatile.Read(ref _pendingCurrentItem);
            if (pending is not null && pending.SessionGeneration > sessionGeneration)
                return;
            if (Interlocked.CompareExchange(ref _pendingCurrentItem, update, pending) == pending)
                break;
        }

        if (!_commandChannel.Writer.TryWrite(new CurrentItemChangedCommand()))
            LogCurrentItemChangeWakeDropped();
    }

    /// <summary>
    /// Applies the latest stored current-item update, if any, to <see cref="Duration"/> and
    /// <see cref="MediaInfo"/>. Runs on the dispatch loop. An update from a session disposed
    /// since is dropped by generation.
    /// </summary>
    private void ApplyPendingCurrentItem()
    {
        if (Interlocked.Exchange(ref _pendingCurrentItem, null) is not { } update)
            return;

        if (update.SessionGeneration != _sessionBinding.Generation)
        {
            LogStaleCurrentItemChange(update.SessionGeneration, _sessionBinding.Generation);
            return;
        }

        _loadedMediaInfo = update.Info;
        _loadedDuration = update.Info?.Duration ?? TimeSpan.Zero;
    }

    /// <summary>
    /// Hands a seek to the session, waits for it on a background task and records it as the active
    /// controller-owned operation. Completion, cancellation, and faults are serialized back through the
    /// command channel via <see cref="SeekOutcomeCommand"/>.
    /// </summary>
    /// <remarks>
    /// The session gets the seek here, on the dispatch loop, as it gets every play and pause, so commands
    /// reach it in the order the controller took them. The loop goes on at the session's first await and
    /// never waits for the seek.
    /// </remarks>
    /// <param name="session">The loaded session the seek runs against.</param>
    /// <param name="position">Target position in media time.</param>
    /// <param name="frameRequest">The number of the request for its frame, or null.</param>
    /// <param name="operationId">The operation ID allocated by <see cref="PlaybackCoordinationProtocol"/>.</param>
    /// <param name="cancelPreviousSeek">Whether an earlier active seek runner must be cancelled.</param>
    private void StartSeekRunner(
        IPlaybackSession session,
        TimeSpan position,
        long? frameRequest,
        long operationId,
        bool cancelPreviousSeek
    )
    {
        if (frameRequest is { } number)
            GiveFrameRequest(number);

        var seekCancellation = new CancellationTokenSource();
        var previousSeekCancellation = _activeSeekCancellation;

        _activeSeekCancellation = seekCancellation;
        if (_dispose.HasBegun)
            CancelSeek(seekCancellation);

        var seeking = SeekSessionAsync(session, position, frameRequest, seekCancellation.Token);
        var held = _seekRunners.TryStart(
            "seek",
            stopping => RunSeekAsync(seeking, operationId, seekCancellation, stopping)
        );
        Debug.Assert(held, "The seek runners are stopped only once the dispatch loop, which starts them, has ended.");

        if (cancelPreviousSeek)
            CancelSeek(previousSeekCancellation);
        CancelSeek(_stepCancellation);
        _stepCancellation = null;
        LogSeekAccepted(operationId, position.TotalSeconds);
    }

    // From here the session answers it.
    private void GiveFrameRequest(long number)
    {
        if (_frameRequests.TryGetValue(number, out var request))
            request.Given = true;
    }

    /// <summary>
    /// Carries a step out, from wherever the player is. The command completes without waiting for the
    /// session, and the step's own answer says what became of it.
    /// </summary>
    /// <returns>Whether the step was accepted. The command has been completed when it was not.</returns>
    // [[frame-step-adr/D9]]
    private async Task<bool> TryStepAsync(StepCommand command)
    {
        var refusal = _session?.StepRefusal ?? ItemRefusal.CannotStep;
        var route = PlaybackProtocol.RouteStep(_state, command.Direction, hasSession: _session is not null, refusal);
        switch (route)
        {
            case StepRoute.Refused:
                AnswerFrameRequest(command.FrameRequest, FrameLandingResult.Refused(refusal));
                return true;
            case StepRoute.NoFrame:
                AnswerFrameRequest(command.FrameRequest, FrameLandingResult.NoFrame);
                return true;
            case StepRoute.SessionOutOfEnded:
                // As for a seek from Ended. The player stays paused, also when there is no earlier frame.
                await RunPlaybackAsync(PlaybackTrigger.Seek).ConfigureAwait(false);
                break;
        }

        // Leaving Ended warms the session up, which can fail and take it away.
        if (route == StepRoute.InvalidState || _state != InternalPlaybackState.Paused || _session is not { } session)
        {
            LogInvalidOperation("Step", _state.ToString());
            command.Completion.TrySetResult(
                Result.Fail(ErrorCategory.InvalidOperation, $"Cannot Step from {_state}")
            );
            return false;
        }

        StartStepRunner(session, command);
        return true;
    }

    // Handed over on the dispatch loop and waited for on a pool thread, as a seek is. It is no seek to the
    // seeking state, which a caller would see change with every step.
    private void StartStepRunner(IPlaybackSession session, StepCommand command)
    {
        GiveFrameRequest(command.FrameRequest);

        // It has no timer and no linked source, so it needs no dispose.
        var cancellation = _stepCancellation ??= new CancellationTokenSource();
        var generation = _sessionBinding.Generation;
        var stepping = StepSessionAsync(session, command, cancellation.Token);
        var held = _seekRunners.TryStart("step", stopping => RunStepAsync(stepping, generation, cancellation, stopping));
        Debug.Assert(held, "The runners are stopped only once the dispatch loop, which starts them, has ended.");
    }

    private static async Task StepSessionAsync(IPlaybackSession session, StepCommand command, CancellationToken ct) =>
        await session.StepAsync(command.Direction, command.FrameRequest, ct).ConfigureAwait(false);

    private async Task RunStepAsync(
        Task stepping,
        int sessionGeneration,
        CancellationTokenSource cancellation,
        CancellationToken stopping
    )
    {
        var stop = stopping.Register(() => CancelSeek(cancellation));
        try
        {
            await stepping.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // The session has answered it as superseded.
        }
        catch (Exception ex)
        {
            // As after a seek that failed, the source may refuse to be read, so the player cannot go on.
            await PostStepFailureAsync(ex, sessionGeneration).ConfigureAwait(false);
        }
        finally
        {
            stop.Unregister(); // which does not wait for it, as in RunSeekAsync
        }
    }

    // Waits for room in the command queue, as a seek's outcome does.
    private async Task PostStepFailureAsync(Exception error, int sessionGeneration)
    {
        try
        {
            await _commandChannel
                .Writer.WriteAsync(
                    new InternalTriggerCommand(PlaybackTrigger.FatalError)
                    {
                        Error = error,
                        SessionGeneration = sessionGeneration,
                    }
                )
                .ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            LogInternalTriggerIgnoredAfterDisposal(nameof(PlaybackTrigger.FatalError));
        }
    }

    // What the session throws at once is in the task too, so it becomes the seek's outcome and does not
    // reach the dispatch loop.
    private static async Task SeekSessionAsync(
        IPlaybackSession session,
        TimeSpan position,
        long? frameRequest,
        CancellationToken ct
    )
    {
        if (frameRequest is { } number)
            await session.SeekToFrameAsync(position, number, ct).ConfigureAwait(false);
        else
            await session.SeekAsync(position, ct).ConfigureAwait(false);
    }

    // Always on a pool thread: the outcome it posts waits for room in the command queue, which the
    // dispatch loop makes.
    private async Task RunSeekAsync(
        Task seeking,
        long operationId,
        CancellationTokenSource seekCancellation,
        CancellationToken stopping
    )
    {
        // A later seek cancels this one through seekCancellation, and so does the dispose's stop of the
        // runners. That callback runs through the end of this seek, so nothing here waits for it: the wait
        // is a spin that costs a timer tick (#785). It can then find seekCancellation disposed.
        var stop = stopping.Register(() => CancelSeek(seekCancellation));
        try
        {
            await seeking.ConfigureAwait(false);
            await PostSeekOutcomeAsync(new SeekOutcomeCommand(operationId)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (seekCancellation.IsCancellationRequested)
        {
            await PostSeekOutcomeAsync(new SeekOutcomeCommand(operationId) { WasCanceled = true })
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await PostSeekOutcomeAsync(new SeekOutcomeCommand(operationId) { Error = ex })
                .ConfigureAwait(false);
        }
        finally
        {
            stop.Unregister();
            seekCancellation.Dispose();
        }
    }

    private async Task PostSeekOutcomeAsync(SeekOutcomeCommand outcome)
    {
        try
        {
            await _commandChannel.Writer.WriteAsync(outcome).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            LogSeekOutcomeIgnoredAfterDisposal(
                outcome.OperationId,
                outcome.WasCanceled,
                outcome.Error is not null
            );
        }
    }

    private static void CancelSeek(CancellationTokenSource? seekCancellation)
    {
        if (seekCancellation is null)
        {
            return;
        }

        try
        {
            seekCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The runner already cleaned it up.
        }
    }

    private void HandleDisposedCommand(IPlayerCommand command)
    {
        switch (command)
        {
            case InternalTriggerCommand internalTrigger:
                LogInternalTriggerIgnoredAfterDisposal(internalTrigger.Trigger.ToString());
                command.Completion.TrySetResult(Result.Ok());
                break;
            case RecoverableErrorCommand:
            case CurrentItemChangedCommand:
            case LoopRestartedCommand:
                command.Completion.TrySetResult(Result.Ok());
                break;
            case SeekOutcomeCommand seekOutcome:
                LogSeekOutcomeIgnoredAfterDisposal(
                    seekOutcome.OperationId,
                    seekOutcome.WasCanceled,
                    seekOutcome.Error is not null
                );
                command.Completion.TrySetResult(Result.Ok());
                break;
            default:
                command.Completion.TrySetResult(
                    Result.Fail(ErrorCategory.System, DisposeFailureMessage)
                );
                break;
        }
    }

    /// <summary>
    /// Normalizes seek coordination state, fails commands queued behind the active seek as
    /// disposed, and cancels and disposes the active seek token source. Changes state only the
    /// dispatch loop changes, so disposal calls it once the loop has ended.
    /// </summary>
    private void DisposeCoordination()
    {
        var decision = PlaybackCoordinationProtocol.PrepareDispose(Volatile.Read(ref _coordination));
        Volatile.Write(ref _coordination, decision.Next);

        FailPendingSeekDrainCommands(decision.DrainedCommands, DisposeFailureMessage);
        if (_pendingDrainCommands.Count > 0)
        {
            foreach (var orphaned in _pendingDrainCommands.Values)
                orphaned.Completion.TrySetResult(Result.Fail(ErrorCategory.System, DisposeFailureMessage));
            _pendingDrainCommands.Clear();
        }

        var activeSeekCancellation = _activeSeekCancellation;
        _activeSeekCancellation = null;

        if (decision.CancelledOperationId > 0)
        {
            LogSeekCancelRequested(decision.CancelledOperationId, nameof(DisposeAsync));
        }

        CancelSeek(activeSeekCancellation);
        activeSeekCancellation?.Dispose();

        if (decision.SeekTransition is { } transition)
            EmitSeekTransition(transition);
    }

    /// <summary>
    /// Builds the immutable callback channel that the controller injects into
    /// every session it creates. Each callback posts through the command channel
    /// so the dispatch loop processes session notifications against the state
    /// machines sequentially.
    /// </summary>
    /// <param name="sessionGeneration">
    /// The generation the session will be published under. Every notification carries
    /// it, so one from a session disposed since is dropped rather than applied to the
    /// session loaded after it.
    /// </param>
    private SessionCallbacks CreateSessionCallbacks(int sessionGeneration) =>
        new(
            OnEndOfStream: () =>
                PostInternalAsync(
                    PlaybackTrigger.LastFrameRendered,
                    sessionGeneration,
                    run: RunOf(sessionGeneration)
                ),
            OnWorkerFaulted: ex =>
                PostInternalAsync(PlaybackTrigger.FatalError, sessionGeneration, ex),
            OnBufferReady: () => PostInternalAsync(PlaybackTrigger.BufferReady, sessionGeneration),
            OnBufferUnderrun: () =>
                PostInternalAsync(PlaybackTrigger.BufferUnderrun, sessionGeneration),
            OnRecoverableError: error => PostRecoverableError(error, sessionGeneration),
            OnCurrentItemChanged: info => PostCurrentItemChanged(info, sessionGeneration),
            OnLoopRestarted: (loopCount, item, timeline) =>
                PostLoopRestarted(loopCount, sessionGeneration, item, timeline),
            OnItemFailed: (item, failure, error) =>
                PostRecoverableError(error, sessionGeneration, item, failure),
            // Not posted: a wait for a frame does not go through the command queue. [[frame-step-adr/D6]]
            OnStillFrameLanded: (request, landing, timeline) =>
            {
                if (request is { } number)
                    AnswerFrameRequest(number, FrameLandingResult.From(landing, timeline));
            }
        );

    // The first answer counts. None is wanted by a caller that has gone.
    private void AnswerFrameRequest(long number, Result<FrameLanding> landing)
    {
        if (_frameRequests.TryRemove(number, out var request))
            request.Landed.TrySetResult(landing);
    }

    /// <summary>
    /// The current run of the session published under <paramref name="sessionGeneration"/>, read
    /// when that session raises end-of-stream. The session raises it while the run is current, so
    /// this is the run that ended. Zero when another session is published; the dispatch loop
    /// drops that trigger by its generation.
    /// </summary>
    private int RunOf(int sessionGeneration)
    {
        var binding = Volatile.Read(ref _sessionBinding);
        return binding.Generation == sessionGeneration ? binding.Session?.RunNumber ?? 0 : 0;
    }

    // ── Pure-core EXECUTOR (architecture review §2.1, ADR-0055 sibling) ─────────
    //
    // The primary-playback machine is now driven end-to-end by the pure
    // PlaybackProtocol.Advance fold: it is both the DECISION authority (next state +
    // ordered action list) and — via RunPlaybackAsync below — the script the dispatch
    // shell EXECUTES. The Stateless OnEntry/OnExit/InternalTransition executor it
    // replaced is gone; the 40 cell-by-cell PlaybackProtocolTests plus the dispatch
    // PlaybackDispatchProtocolTests are the authority for the table, exactly as
    // ADR-0055 left the decoder one layer down. The channel-dispatch shell (ADR-0023)
    // is unchanged — this purifies only what it dispatches, not how commands are
    // serialized.
    //
    // RunPlaybackAsync is the imperative half of the Mealy split (DecodeDriver's
    // counterpart): it folds the current state through Advance, performs the effect
    // each PlaybackAction names in order, emits the OnTransitioned public-state
    // projection at the exit→entry boundary (the point Stateless flipped State and
    // raised OnTransitioned), threads the parameterized payloads (Load's source,
    // FatalError's error), and follows every FireTrigger auto-chain to the settled
    // state — the same loop PlaybackProtocolTests.Drive runs against the pure core.

    /// <summary>
    /// Snapshots the orthogonal guard inputs the pure <see cref="PlaybackProtocol"/>
    /// reads (the repeat region's mode). <see cref="PlaybackInputs.HasSession"/> is
    /// reported <see langword="true"/> here so the protocol's <c>Handled</c> verdict
    /// matches the structural permitted-trigger set exactly — the session-existence
    /// guard on the replay-from-<c>Ended</c> path is applied separately by the shell
    /// (<see cref="ReplayFromEndedAsync"/> / the <see cref="SeekCommand"/> arm),
    /// not by the <c>CanFire</c> gate.
    /// </summary>
    /// <remarks>
    /// The repeat mode is not among them: the session runs it, and reports end-of-stream only
    /// once it has finished (the one-player-type record, decision 5).
    /// </remarks>
    private static PlaybackInputs CurrentPlaybackInputs() => new(HasSession: true);

    /// <summary>
    /// The pure-core authority for "is <paramref name="trigger"/> permitted from the
    /// current primary-playback state". Consults <see cref="PlaybackProtocol.Advance"/>;
    /// behaviour is identical to the previous Stateless <c>CanFire</c> call.
    /// </summary>
    private bool CanFirePlayback(PlaybackTrigger trigger) =>
        PlaybackProtocol.Advance(_state, trigger, CurrentPlaybackInputs()).Handled;

    /// <summary>
    /// The action interpreter — the imperative shell that executes a
    /// <see cref="PlaybackProtocol"/> decision and follows its auto-chain. Drives the
    /// machine from <see cref="_state"/> on <paramref name="trigger"/>: folds through
    /// <see cref="PlaybackProtocol.Advance"/>, performs each <see cref="PlaybackAction"/>
    /// in order, and re-enters on every <see cref="PlaybackActionKind.FireTrigger"/>
    /// until the chain settles — the runtime twin of <c>PlaybackProtocolTests.Drive</c>.
    /// </summary>
    /// <param name="trigger">The trigger to fire from the current state.</param>
    /// <param name="source">
    /// The media source carried by a <see cref="PlaybackTrigger.Load"/> — consumed by the
    /// <see cref="PlaybackActionKind.CreateSession"/> / <see cref="PlaybackActionKind.InitializeSession"/>
    /// actions. Null for every other trigger.
    /// </param>
    /// <param name="error">
    /// The error carried by a <see cref="PlaybackTrigger.FatalError"/> — consumed by the
    /// <see cref="PlaybackActionKind.RaiseError"/> action (and the <c>Error</c>-entry
    /// disposal). Null for every other trigger.
    /// </param>
    /// <remarks>
    /// A not-handled decision is a no-op (the caller's <see cref="CanFirePlayback"/>
    /// gate already decided whether an unpermitted trigger is a silent stale-drop or an
    /// <see cref="ErrorCategory.InvalidOperation"/> failure). When an
    /// <see cref="PlaybackActionKind.InitializeSession"/> or
    /// <see cref="PlaybackActionKind.WarmUp"/> action faults, the remaining actions
    /// (including any trailing auto-chain) are abandoned and the loop re-enters with
    /// <see cref="PlaybackTrigger.FatalError"/> from the destination state — exactly the
    /// in-handler error re-fire the Stateless loading entries performed.
    /// </remarks>
    private async Task RunPlaybackAsync(
        PlaybackTrigger trigger,
        IMediaSource? source = null,
        PlaybackError? error = null
    )
    {
        // The auto-chain follow-ups (HeadersReceived / MetadataParsed / BufferReady)
        // never carry a payload; only the initially-fired trigger does. Capture the
        // payloads once and let them ride the first iteration.
        PlaybackTrigger? next = trigger;
        var pendingSource = source;
        var pendingError = error;

        while (next is { } current)
        {
            next = null;

            var sourceState = _state;
            var decision = PlaybackProtocol.Advance(
                sourceState,
                current,
                CurrentPlaybackInputs()
            );
            if (!decision.Handled)
                return;

            var destination = decision.NextState;
            var changesState = destination != sourceState;
            var projectionEmitted = false;

            // Emit the OnTransitioned projection (log + public-state event) and the
            // destination-entry log at the exit→entry boundary: after the source's
            // OnExit actions, before the destination's OnEntry actions, with _state
            // already flipped — the exact ordering Stateless's HandleTransitioningTrigger
            // used (ExitAsync → State = dest → OnTransitioned → EnterStateAsync). A
            // decision whose destination is its source never crosses the boundary, so it
            // raises no projection — matching Stateless, which does not fire
            // OnTransitioned for an internal transition.
            void EmitTransitionBoundary()
            {
                if (projectionEmitted)
                    return;
                projectionEmitted = true;
                if (!changesState)
                    return;
                _state = destination;
                EmitPlaybackTransition(sourceState, destination, current);
                LogStateEntry(destination, current, pendingSource, pendingError);
            }

            var faulted = false;
            foreach (var action in decision.Actions)
            {
                if (action.Kind == PlaybackActionKind.FireTrigger)
                {
                    // The auto-chain is always the terminal action of a cell; run the
                    // boundary first (e.g. WarmUp's entry preceded BufferReady) then
                    // queue the follow-up for the next loop iteration.
                    EmitTransitionBoundary();
                    next = action.FollowUp;
                    continue;
                }

                // The sole OnExit effect in the whole machine is StopTicker (Playing's
                // OnExit). It must run while _state is still the source, before the
                // projection. Every other action is destination-entry work and runs
                // after the boundary.
                if (!IsExitPhaseAction(action.Kind))
                    EmitTransitionBoundary();

                var fault = await ExecuteActionAsync(
                    action.Kind,
                    pendingSource,
                    pendingError
                )
                    .ConfigureAwait(false);
                if (fault is { } f)
                {
                    // InitializeSession / WarmUp faulted: abandon the rest of this
                    // decision (including any trailing auto-chain) and route the fault's
                    // trigger from the destination, carrying the load/buffering failure.
                    // That is FatalError, or NothingToPlay for a reload that found no item
                    // it could open (#857).
                    faulted = true;
                    next = f.Route;
                    pendingError = f.Error;
                    break;
                }
            }

            // A decision with no entry actions (or an all-exit decision) still has to
            // flip the state and project — flush the boundary if no action did.
            if (!faulted)
                EmitTransitionBoundary();

            // Payloads are spent once the decision that consumed them has run; the
            // auto-chain that follows carries none (except a fault's error we just set
            // above, which the next iteration's RaiseError or entry log consumes).
            if (!faulted)
                pendingError = null;
            pendingSource = null;
        }
    }

    /// <summary>
    /// Whether <paramref name="kind"/> is a source-state <c>OnExit</c> effect (runs
    /// before the state flips) rather than a destination <c>OnEntry</c> effect. In this
    /// machine the only configured <c>OnExit</c> is <see cref="InternalPlaybackState.Playing"/>'s
    /// ticker stop, so <see cref="PlaybackActionKind.StopTicker"/> is the lone exit-phase
    /// action; every other action is entry-phase. Keeping it a named predicate documents
    /// the one place the lifted action list distinguishes the two halves of a transition.
    /// </summary>
    private static bool IsExitPhaseAction(PlaybackActionKind kind) =>
        kind == PlaybackActionKind.StopTicker;

    /// <summary>
    /// An action's failure: the trigger that routes the machine on from it, and the error the
    /// trigger carries.
    /// </summary>
    private readonly record struct ActionFault(PlaybackTrigger Route, PlaybackError Error);

    /// <summary>
    /// Performs the single effect <paramref name="kind"/> names, returning a non-null
    /// <see cref="ActionFault"/> when the effect faulted in a way that must route the
    /// machine on (an <see cref="PlaybackActionKind.InitializeSession"/> or
    /// <see cref="PlaybackActionKind.WarmUp"/> failure), or <see langword="null"/> on
    /// success. This is the one-action-per-call effect surface the pure decision drives.
    /// </summary>
    private async Task<ActionFault?> ExecuteActionAsync(
        PlaybackActionKind kind,
        IMediaSource? source,
        PlaybackError? error
    )
    {
        switch (kind)
        {
            case PlaybackActionKind.CreateSession:
                {
                    // Per ADR-0028 §4, callbacks are injected at construction time so the
                    // callback channel is never partially wired.
                    var generation = _sessionBinding.Generation + 1;
                    _session = _sessionFactory.CreateSession(
                        _clock,
                        CreateSessionCallbacks(generation)
                    );
                    // Publish the new session and its generation as one reference, after the
                    // session is fully constructed. See SessionBinding.
                    Volatile.Write(ref _sessionBinding, new SessionBinding(_session, generation));
                }
                LogSessionCreated();
                break;

            case PlaybackActionKind.InitializeSession:
                try
                {
                    await _session!.InitializeAsync(source!, _loopToken).ConfigureAwait(false);
                    // Capture the loaded media snapshot for direct controller reads
                    // (ADR-0028 §6). Cleared in DisposeSessionAsync.
                    _loadedMediaInfo = _session.MediaInfo;
                    _loadedDuration = _session.MediaInfo?.Duration ?? TimeSpan.Zero;
                }
                catch (OperationCanceledException) when (_loopToken.IsCancellationRequested)
                {
                    // The dispose cancelled the open (#719). That is not a load failure, and the
                    // session goes with the dispose.
                    throw;
                }
                catch (Exception ex)
                {
                    LogSessionInitializationFailed(ex.Message);
                    // Match the Stateless Initializing entry: dispose before routing the
                    // fault (the Error entry's DisposeSession is then a no-op).
                    await DisposeSessionAsync().ConfigureAwait(false);
                    var loadFailure = new PlaybackError(
                        MediaErrorClassification.Categorize(ex, ErrorCategory.System),
                        "Session initialization failed",
                        ex
                    );
                    _pendingLoadFailure = loadFailure;
                    // A reload that found no item it could open ends the player rather than
                    // failing it, as a live session ends at the same failure (#857).
                    return new ActionFault(
                        ex is NoItemCouldStartException
                            ? PlaybackTrigger.NothingToPlay
                            : PlaybackTrigger.FatalError,
                        loadFailure
                    );
                }
                break;

            case PlaybackActionKind.WarmUp:
                // Pre-warm so a video frame is at the gate before Play opens it; without
                // it hardware decoders pay cold-start on the first Play and audio runs
                // ahead of video. A no-op for audio-only sources.
                {
                    var session = _session;
                    if (session is not null)
                    {
                        try
                        {
                            await session.WarmUpAsync(_loopToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (_loopToken.IsCancellationRequested)
                        {
                            // The dispose cancelled the warm-up (#719), as for the open.
                            throw;
                        }
                        catch (Exception ex)
                        {
                            LogSessionInitializationFailed(ex.Message);
                            var bufferingFailure = new PlaybackError(
                                MediaErrorClassification.Categorize(ex, ErrorCategory.System),
                                "Initial buffering failed",
                                ex
                            );
                            _pendingLoadFailure = bufferingFailure;
                            return new ActionFault(PlaybackTrigger.FatalError, bufferingFailure);
                        }
                    }
                }
                break;

            case PlaybackActionKind.PlaySession:
                await EnterPlayingFromPlayAsync().ConfigureAwait(false);
                break;

            case PlaybackActionKind.PauseSession:
                {
                    var session = _session;
                    if (session is not null)
                        await session.PauseAsync(_loopToken).ConfigureAwait(false);
                }
                break;

            case PlaybackActionKind.StartTicker:
                await _tickerBinding.StartAsync().ConfigureAwait(false);
                break;

            case PlaybackActionKind.StopTicker:
                await _tickerBinding.StopAsync().ConfigureAwait(false);
                break;

            case PlaybackActionKind.FreezeClock:
                // Freeze the clock so reported Position stops climbing past Duration. The
                // documented ADR-0028 §1 exception to session-only clock mutation: at
                // end-of-stream the session takes no further action, and Play/Seek out of
                // Ended both route through session.PlayAsync / SeekAsync which resume the
                // clock, so no resume is needed here.
                _clock.Pause();
                break;

            case PlaybackActionKind.DisposeSession:
                await DisposeSessionAsync().ConfigureAwait(false);
                break;

            case PlaybackActionKind.RaiseError:
                if (error is not null)
                    _errorSubject.OnNext(error);
                break;
        }

        return null;
    }

    /// <summary>
    /// Emits the public <see cref="PlaybackState"/> projection for a real state change —
    /// the body of the former <c>OnTransitionedAsync</c> handler. Logs every internal-state
    /// transition, but raises the observable only when the collapsed public projection
    /// actually changes, so observers never see a redundant <c>Loading → Loading</c> as the
    /// loading substates advance.
    /// </summary>
    private void EmitPlaybackTransition(
        InternalPlaybackState source,
        InternalPlaybackState destination,
        PlaybackTrigger trigger
    )
    {
        LogPlaybackStateTransition(source.ToString(), destination.ToString(), trigger.ToString());
        var previous = source.ToPublicState();
        var current = destination.ToPublicState();
        if (!EqualityComparer<PlaybackState>.Default.Equals(previous, current))
        {
            _playbackStateSubject.OnNext(new StateTransition<PlaybackState>(previous, current));
        }
    }

    /// <summary>
    /// Emits the destination state's entry log — the leading <c>Log…Entry</c> call each
    /// Stateless <c>OnEntry</c> handler made, preserved at the same point (right after the
    /// projection, before the entry effects). Keyed on the destination so the entry trace
    /// is unchanged from the configured machine.
    /// </summary>
    private void LogStateEntry(
        InternalPlaybackState destination,
        PlaybackTrigger trigger,
        IMediaSource? source,
        PlaybackError? error
    )
    {
        switch (destination)
        {
            case InternalPlaybackState.Initializing:
                LogInitializingEntry(source?.DisplayName ?? string.Empty);
                break;
            case InternalPlaybackState.Preparing:
                LogPreparingEntry();
                break;
            case InternalPlaybackState.InitialBuffering:
                LogInitialBufferingEntry();
                break;
            case InternalPlaybackState.Paused:
                LogPausedEntry();
                break;
            case InternalPlaybackState.Playing:
                LogPlayingEntry();
                break;
            case InternalPlaybackState.Rebuffering:
                LogRebufferingEntry();
                break;
            case InternalPlaybackState.Ended:
                LogEndedEntry();
                break;
            case InternalPlaybackState.Unloaded:
                LogUnloadedEntry();
                break;
            case InternalPlaybackState.Error:
                if (error is not null)
                    LogErrorEntry(error.Category.ToString(), error.Message);
                break;
        }
    }

    private async Task<bool> TryFirePlaybackTriggerAsync(
        IPlayerCommand command,
        PlaybackTrigger trigger
    )
    {
        if (!CanFirePlayback(trigger))
        {
            var msg = $"Cannot {trigger} from {_state}";
            LogInvalidOperation(trigger.ToString(), _state.ToString());
            command.Completion.TrySetResult(Result.Fail(ErrorCategory.InvalidOperation, msg));
            return false;
        }

        await RunPlaybackAsync(trigger);
        return true;
    }

    /// <summary>
    /// Loads <paramref name="start"/> (already reserved from the session factory) and plays it.
    /// </summary>
    private async Task StartFromQueueAsync(FireTriggerCommand command, IMediaSource start)
    {
        LogPlayStartsQueue(start.DisplayName);

        // The reservation was for this load. Give it back rather than leave the queue marked for
        // a load that will not come, also when a dispose cancels the open (#719).
        Result loadResult;
        try
        {
            loadResult = await LoadSourceAsync(start).ConfigureAwait(false);
        }
        catch
        {
            _sessionFactory.ReleaseStart();
            throw;
        }
        if (!loadResult.IsSuccess)
        {
            _sessionFactory.ReleaseStart();
            command.Completion.TrySetResult(loadResult);
            return;
        }

        await RunPlaybackAsync(PlaybackTrigger.Play);
        command.Completion.TrySetResult(Result.Ok());
    }

    private async Task ReplayFromEndedAsync(FireTriggerCommand command)
    {
        var source = _loadedSource!;
        LogReplayRecoveryStarted(source.DisplayName);
        await RunPlaybackAsync(PlaybackTrigger.Unload);

        var loadResult = await LoadSourceAsync(source).ConfigureAwait(false);
        if (!loadResult.IsSuccess)
        {
            command.Completion.TrySetResult(loadResult);
            return;
        }

        await RunPlaybackAsync(PlaybackTrigger.Play);
        command.Completion.TrySetResult(Result.Ok());
    }

    /// <summary>
    /// Starts an item recorded after the session reported its end, rather than entering
    /// <c>Ended</c> with it waiting. A session reports its end as it decides it, and a handler of the
    /// failure that ended it runs on this loop before the end is handled here, so a replace from
    /// that handler is one this reaches (#809). The item plays if the player was playing, and is
    /// left paused if it was paused, as a jump on a live session is.
    /// </summary>
    private async Task<bool> TryStartWaitingItemInsteadOfEndingAsync(PlaybackTrigger trigger)
    {
        if (
            trigger != PlaybackTrigger.LastFrameRendered
            || !CanFirePlayback(trigger)
            || _loadedSource is not { } source
            || _session is not { HasStartWaiting: true } session
            || !session.TryBeginReplay()
        )
        {
            return false;
        }

        var wasPaused = _state == InternalPlaybackState.Paused;
        await RunPlaybackAsync(PlaybackTrigger.Unload);

        var loadResult = await LoadSourceAsync(source).ConfigureAwait(false);
        if (loadResult.IsSuccess && !wasPaused)
        {
            await RunPlaybackAsync(PlaybackTrigger.Play);
        }

        return true;
    }

    private async Task CompletePendingSeekDrainCommandsAsync(
        System.Collections.Immutable.ImmutableArray<PendingDrainEntry> drained,
        long operationId
    )
    {
        foreach (var entry in drained)
        {
            if (!_pendingDrainCommands.Remove(entry.CommandId, out var command))
                continue;

            LogPlaybackTriggerAfterSeekDrain(command.Trigger.ToString(), operationId);

            try
            {
                if (!await TryFirePlaybackTriggerAsync(command, command.Trigger))
                {
                    continue;
                }

                command.Completion.TrySetResult(Result.Ok());
            }
            catch (Exception ex)
            {
                command.Completion.TrySetException(ex);
            }
        }
    }

    private void FailPendingSeekDrainCommands(
        System.Collections.Immutable.ImmutableArray<PendingDrainEntry> drained,
        string message
    )
    {
        foreach (var entry in drained)
        {
            if (_pendingDrainCommands.Remove(entry.CommandId, out var command))
                command.Completion.TrySetResult(Result.Fail(ErrorCategory.System, message));
        }
    }

    private async Task HandleSeekOutcomeAsync(SeekOutcomeCommand outcome)
    {
        var decision = PlaybackCoordinationProtocol.HandleSeekOutcome(
            Volatile.Read(ref _coordination),
            outcome.OperationId,
            outcome.WasCanceled,
            outcome.Error is not null
        );

        switch (decision.Kind)
        {
            case SeekOutcomeKind.IgnoreMalformed:
                LogMalformedSeekOutcome(
                    outcome.OperationId,
                    outcome.WasCanceled,
                    outcome.Error is not null
                );
                return;

            case SeekOutcomeKind.IgnoreStale:
                LogStaleSeekOutcome(outcome.OperationId, decision.StaleActiveOperationId);
                return;
        }

        var activeSeekCancellation = _activeSeekCancellation;
        _activeSeekCancellation = null;
        Volatile.Write(ref _coordination, decision.Next);
        activeSeekCancellation?.Dispose();

        if (decision.SeekTransition is { } transition)
        {
            try
            {
                EmitSeekTransition(transition);
            }
            catch
            {
                FailPendingSeekDrainCommands(decision.DrainedCommands, "Seek state transition observer threw.");
                throw;
            }
        }

        switch (decision.Kind)
        {
            case SeekOutcomeKind.Canceled:
                LogSeekCancelled(outcome.OperationId);
                await CompletePendingSeekDrainCommandsAsync(decision.DrainedCommands, outcome.OperationId);
                break;

            case SeekOutcomeKind.Faulted:
                var seekError = outcome.Error!;
                LogSeekFaulted(outcome.OperationId, seekError.Message);
                if (CanFirePlayback(PlaybackTrigger.FatalError))
                {
                    var error = new PlaybackError(
                        MediaErrorClassification.Categorize(seekError, ErrorCategory.System),
                        seekError.Message,
                        seekError
                    );
                    await RunPlaybackAsync(PlaybackTrigger.FatalError, error: error);
                }

                FailPendingSeekDrainCommands(decision.DrainedCommands, seekError.Message);
                break;

            case SeekOutcomeKind.Completed:
                LogSeekCompleted(outcome.OperationId);
                await CompletePendingSeekDrainCommandsAsync(decision.DrainedCommands, outcome.OperationId);
                break;
        }
    }

    private void EmitSeekTransition(SeekTransitionRecord transition)
    {
        LogSeekStateTransition(
            transition.Source.ToString(),
            transition.Destination.ToString(),
            transition.Trigger.ToString()
        );
        _seekStateSubject.OnNext(
            new StateTransition<SeekState>(transition.Source, transition.Destination)
        );
    }

    // ── Dispatch Loop ──────────────────────────────────────────────────

    /// <summary>
    /// Runs every command in turn until the channel is completed. <see cref="_loopToken"/> is
    /// cancelled as the dispose begins. The loop passes it to the session operations it awaits,
    /// and reads on without it, so every command posted completes.
    /// </summary>
    private async Task DispatchLoopAsync()
    {
        await foreach (var cmd in _commandChannel.Reader.ReadAllAsync())
        {
            try
            {
                cmd.CancellationToken.ThrowIfCancellationRequested();
                LogDispatchCommand(cmd.GetType().Name);

                if (_dispose.HasBegun)
                {
                    HandleDisposedCommand(cmd);
                    continue;
                }

                // Before every command, not only the wake-up: a wake-up that found the channel
                // full was never queued, and this is how its update still lands.
                ApplyPendingCurrentItem();

                switch (cmd)
                {
                    case InternalTriggerCommand itc:
                        // A trigger from a session disposed since is dropped. The state
                        // alone cannot tell: replay from Ended unloads and reloads inside one
                        // command, so a fault or end-of-stream the old session posted during
                        // its teardown is dispatched while the new session is loaded.
                        // An end-of-stream from a run a seek has replaced is dropped too, or it
                        // ends playback at the position the seek moved to (#195).
                        var current = new TriggerOrigin(
                            _sessionBinding.Generation,
                            _sessionBinding.Session?.RunNumber ?? 0
                        );
                        var freshness = PlaybackProtocol.Freshness(
                            itc.Trigger,
                            new TriggerOrigin(itc.SessionGeneration, itc.Run),
                            current
                        );
                        if (freshness == TriggerFreshness.StaleSession)
                        {
                            LogStaleSessionTrigger(
                                itc.Trigger.ToString(),
                                itc.SessionGeneration,
                                current.Generation
                            );
                            break;
                        }
                        if (freshness == TriggerFreshness.StaleRun)
                        {
                            LogStaleRunTrigger(itc.Trigger.ToString(), itc.Run, current.Run);
                            break;
                        }

                        // Error triggers carry exception context that must reach the error
                        // state from any state that permits FatalError. RunPlaybackAsync
                        // routes it (DisposeSession + RaiseError) for every permitting state
                        // and no-ops for Idle / Unloaded / Error — where a worker-fault
                        // callback can only be a stale notification from an already-disposed
                        // session, and the machine's outcome is the same drop the protocol
                        // table prescribes (PlaybackProtocolTests.FatalError_RoutesToError_…).
                        if (itc.Trigger == PlaybackTrigger.FatalError && itc.Error is not null)
                        {
                            var error = new PlaybackError(
                                MediaErrorClassification.Categorize(itc.Error, ErrorCategory.System),
                                itc.Error.Message,
                                itc.Error
                            );
                            await RunPlaybackAsync(PlaybackTrigger.FatalError, error: error);
                        }
                        else if (await TryStartWaitingItemInsteadOfEndingAsync(itc.Trigger))
                        {
                            // Nothing more: the end of the session led to the item, not to Ended.
                        }
                        else if (CanFirePlayback(itc.Trigger))
                        {
                            // Handled includes the RepeatMode.One LastFrameRendered
                            // internal transition (loop-vs-end): the pure core returns
                            // a handled internal decision (RunLoopRewind) that the
                            // interpreter performs without leaving Playing.
                            await RunPlaybackAsync(itc.Trigger);
                        }
                        else
                        {
                            // Not permitted from this state — e.g. LastFrameRendered after
                            // the user unloaded, or while paused under RepeatMode.One. Drop it.
                            // (An end-of-stream that reaches Paused otherwise ends playback.
                            // One raised before a later seek was dropped above, by its run.)
                            LogStaleInternalTrigger(itc.Trigger.ToString(), _state.ToString());
                        }
                        break;

                    case RecoverableErrorCommand rec:
                        // The session carried on, so no trigger fires and the state stands.
                        // DisposeSessionAsync moves the generation before it awaits disposal,
                        // so an error a session reports while or after it is torn down is
                        // dropped here rather than raised against whatever was loaded next.
                        if (rec.SessionGeneration == _sessionBinding.Generation)
                        {
                            // One report, two events. ItemFailed goes first and carries the same
                            // PlaybackError instance, so a consumer subscribed to both discards the
                            // second sighting by reference. An error with no item — the lateness
                            // fault an item runtime reports — raises only ErrorOccurred.
                            if (rec.Item is { } failedItem)
                                _itemFailedSubject.OnNext(
                                    new PlaylistItemFailed(failedItem, rec.Error, rec.Failure)
                                );
                            _errorSubject.OnNext(rec.Error);
                        }
                        else
                        {
                            LogStaleRecoverableError(
                                rec.SessionGeneration,
                                _sessionBinding.Generation,
                                rec.Error.Message
                            );
                        }
                        break;

                    case CurrentItemChangedCommand:
                        // A playlist moved to a new item (ADR-0062), and the update was applied
                        // above. This command only woke the loop to do it.
                        break;

                    case LoopRestartedCommand loop:
                        // A playlist put its current item back at its start (decision 5 of
                        // ADR-0075-looping-on-both-players.md). A report from a session disposed since is
                        // dropped, as that session's other notifications are.
                        if (loop.SessionGeneration == _sessionBinding.Generation)
                        {
                            Interlocked.Increment(ref _loopCount);
                            LogLoopRestarted(loop.LoopCount, "session");
                            // Constructed once and fanned out, the same way a failure is.
                            var restarted = new LoopRestarted(loop.LoopCount, SessionPresentation.ResolveItemDuration(loop.Item, Duration)) { Timeline = loop.Timeline };
                            if (loop.Item is { } loopedItem)
                                _itemLoopedSubject.OnNext(
                                    new PlaylistItemLooped(loopedItem, restarted)
                                );
                            _loopRestartedSubject.OnNext(restarted);
                        }
                        else
                        {
                            LogStaleLoopRestarted(
                                loop.SessionGeneration,
                                _sessionBinding.Generation,
                                loop.LoopCount
                            );
                        }
                        break;

                    case SeekOutcomeCommand soc:
                        await HandleSeekOutcomeAsync(soc);
                        break;

                    case FireTriggerCommand ftc:
                        IMediaSource? reservedStart = null;
                        if (
                            ftc.Trigger == PlaybackTrigger.Play
                            && (
                                _state == InternalPlaybackState.Idle
                                || (_state == InternalPlaybackState.Ended && _session is null)
                            )
                        )
                        {
                            reservedStart = _sessionFactory.ReserveStart();
                        }

                        var canBeginReplay =
                            ftc.Trigger == PlaybackTrigger.Play
                            && _state == InternalPlaybackState.Ended
                            && _session is not null
                            && _loadedSource is not null
                            && _session.TryBeginReplay();

                        var commandId = ++_nextDrainCommandId;
                        var triggerDecision = PlaybackCoordinationProtocol.RouteUserTrigger(
                            Volatile.Read(ref _coordination),
                            _state,
                            ftc.Trigger,
                            commandId,
                            hasSession: _session is not null,
                            hasLoadedSource: _loadedSource is not null,
                            hasQueueStart: reservedStart is not null,
                            canBeginReplay: canBeginReplay
                        );

                        switch (triggerDecision.Route)
                        {
                            case UserTriggerRoute.ReplayFromEnded:
                                await ReplayFromEndedAsync(ftc).ConfigureAwait(false);
                                continue;

                            case UserTriggerRoute.StartFromQueue:
                                await StartFromQueueAsync(ftc, reservedStart!).ConfigureAwait(false);
                                continue;

                            case UserTriggerRoute.RejectInvalidOperation:
                                var invalidMsg = $"Cannot {ftc.Trigger} from {_state}";
                                LogInvalidOperation(ftc.Trigger.ToString(), _state.ToString());
                                ftc.Completion.TrySetResult(
                                    Result.Fail(ErrorCategory.InvalidOperation, invalidMsg)
                                );
                                continue;

                            case UserTriggerRoute.QueueBehindSeek:
                                _pendingDrainCommands[commandId] = ftc;
                                Volatile.Write(ref _coordination, triggerDecision.Next);
                                if (triggerDecision.ShouldLogCancel)
                                {
                                    LogSeekCancelRequested(
                                        triggerDecision.CancelledOperationId,
                                        ftc.Trigger.ToString()
                                    );
                                }
                                if (triggerDecision.ShouldCancelActiveSeek)
                                    CancelSeek(_activeSeekCancellation);
                                continue;

                            case UserTriggerRoute.FirePlaybackTrigger:
                                if (!await TryFirePlaybackTriggerAsync(ftc, ftc.Trigger))
                                    continue;
                                break;
                        }
                        break;

                    case LoadCommand lc:
                        if (!CanFirePlayback(PlaybackTrigger.Load))
                        {
                            var msg = $"Cannot Load from {_state}";
                            LogInvalidOperation("Load", _state.ToString());
                            cmd.Completion.TrySetResult(
                                Result.Fail(ErrorCategory.InvalidOperation, msg)
                            );
                            continue;
                        }

                        var loadResult = await LoadSourceAsync(lc.Source).ConfigureAwait(false);
                        if (!loadResult.IsSuccess)
                        {
                            cmd.Completion.TrySetResult(loadResult);
                            continue;
                        }
                        break;

                    case SeekCommand sc:
                        var seekDecision = PlaybackCoordinationProtocol.EvaluateSeekRequest(
                            Volatile.Read(ref _coordination),
                            _state,
                            hasSession: _session is not null,
                            canFireSeekFromEnded: CanFirePlayback(PlaybackTrigger.Seek),
                            canSeekFromEnded: _session is not { CanSeekFromEnded: false }
                        );

                        switch (seekDecision.Outcome)
                        {
                            case SeekRequestOutcome.RejectNoSession:
                                var noSessionMsg = "Cannot Seek — no active session";
                                LogInvalidOperation("Seek", _state.ToString());
                                cmd.Completion.TrySetResult(
                                    Result.Fail(ErrorCategory.InvalidOperation, noSessionMsg)
                                );
                                continue;

                            case SeekRequestOutcome.RejectInvalidFromEnded:
                                var endedMsg = $"Cannot Seek from {_state}";
                                LogInvalidOperation("Seek", _state.ToString());
                                cmd.Completion.TrySetResult(
                                    Result.Fail(ErrorCategory.InvalidOperation, endedMsg)
                                );
                                continue;

                            case SeekRequestOutcome.RouteEndedThenSeek:
                                // Drives Ended -> InitialBuffering -> (warm) -> Paused before starting the seek runner.
                                await RunPlaybackAsync(PlaybackTrigger.Seek);
                                seekDecision = PlaybackCoordinationProtocol.BeginSeek(
                                    Volatile.Read(ref _coordination),
                                    hasSession: _session is not null
                                );
                                if (seekDecision.Outcome != SeekRequestOutcome.StartSeek)
                                {
                                    var lostSessionMsg = "Cannot Seek — no active session";
                                    LogInvalidOperation("Seek", _state.ToString());
                                    cmd.Completion.TrySetResult(
                                        Result.Fail(ErrorCategory.InvalidOperation, lostSessionMsg)
                                    );
                                    continue;
                                }
                                break;
                        }

                        // DispatchLoopAsync is the sole writer of _coordination until TearDownAsync
                        // finishes awaiting loopStopped; only then does DisposeCoordination() run.
                        // The _dispose.HasBegun checks below short-circuit reentrant or already-started
                        // disposal; a concurrent DisposeAsync() racing past a check is accepted because
                        // TearDownAsync awaits loopStopped, cancels and awaits _seekRunners, and then
                        // calls DisposeCoordination() to return SeekingState to NotSeeking before
                        // disposing the session (same contract as the loop-entry check above).
                        if (seekDecision.FirstTransition is { } firstSeekTransition)
                        {
                            // Expose the intermediate SeekPending state to observers before advancing to SeekInProgress.
                            Volatile.Write(
                                ref _coordination,
                                seekDecision.Next with { SeekState = firstSeekTransition.Destination }
                            );
                            EmitSeekTransition(firstSeekTransition);
                            if (_dispose.HasBegun)
                            {
                                cmd.Completion.TrySetResult(
                                    Result.Fail(ErrorCategory.System, DisposeFailureMessage)
                                );
                                continue;
                            }
                        }

                        Volatile.Write(ref _coordination, seekDecision.Next);
                        if (seekDecision.SecondTransition is { } secondSeekTransition)
                        {
                            EmitSeekTransition(secondSeekTransition);
                            if (_dispose.HasBegun)
                            {
                                cmd.Completion.TrySetResult(
                                    Result.Fail(ErrorCategory.System, DisposeFailureMessage)
                                );
                                continue;
                            }
                        }
                        StartSeekRunner(
                            _session!,
                            sc.Position,
                            sc.FrameRequest,
                            seekDecision.OperationId,
                            seekDecision.CancelPreviousSeek
                        );
                        break;

                    case StepCommand step:
                        if (!await TryStepAsync(step))
                        {
                            continue;
                        }
                        break;

                    case SetRepeatCommand src:
                        var repeatDecision = PlaybackCoordinationProtocol.SelectRepeatMode(
                            Volatile.Read(ref _coordination),
                            src.Mode
                        );
                        if (!repeatDecision.Changed)
                        {
                            // Already in this mode — treat as success.
                            cmd.Completion.TrySetResult(Result.Ok());
                            continue;
                        }

                        Volatile.Write(ref _coordination, repeatDecision.Next);
                        LogRepeatModeTransition(
                            repeatDecision.Source.ToString(),
                            repeatDecision.Destination.ToString(),
                            repeatDecision.Trigger.ToString()
                        );
                        _sessionFactory.RepeatModeChanged(repeatDecision.Destination);
                        _repeatModeSubject.OnNext(
                            new StateTransition<RepeatMode>(repeatDecision.Source, repeatDecision.Destination)
                        );
                        break;
                }

                cmd.Completion.TrySetResult(Result.Ok());
            }
            catch (OperationCanceledException) when (_loopToken.IsCancellationRequested)
            {
                // The dispose cancelled the session operation the command was waiting on (#719).
                cmd.Completion.TrySetResult(Result.Fail(ErrorCategory.System, DisposeFailureMessage));
            }
            catch (OperationCanceledException)
            {
                cmd.Completion.TrySetCanceled();
            }
            catch (Exception ex)
            {
                LogDispatchException(ex.Message);
                cmd.Completion.TrySetException(ex);
            }
        }
    }

    // ── PostAndWaitAsync ───────────────────────────────────────────────

    private async Task<Result> PostAndWaitAsync(
        IPlayerCommand command,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_dispose.HasBegun, this);
        ct.ThrowIfCancellationRequested();

        await using var reg = ct.Register(() => command.Completion.TrySetCanceled(ct));

        await _commandChannel.Writer.WriteAsync(command, ct);
        return await command.Completion.Task;
    }

    // ── Session lifecycle helpers ──────────────────────────────────────

    /// <summary>
    /// Disposes the current session and nulls the field. Safe to call when
    /// <see cref="_session"/> is already null.
    /// </summary>
    private async ValueTask DisposeSessionAsync()
    {
        var session = _session;

        // Publish the teardown boundary BEFORE awaiting disposal, not after. Two reasons,
        // and the second is the one that bites:
        //
        //  - During the await, a poll on another thread would otherwise still read the old
        //    binding and call GetPipelineDiagnostics on a session that is being torn down.
        //    Whatever that returns gets stamped with the pre-teardown generation, so the pair
        //    compares as subtractable across a boundary it straddles.
        //  - If DisposeAsync throws, the publish never happens at all. The controller would go
        //    on serving a dead session's counters under the old generation indefinitely.
        //
        // Publishing first makes the boundary hold whatever the disposal does. Every counter
        // reads zero from here (GetDiagnostics serves PipelineDiagnosticsSnapshot.Empty once
        // the binding has no session), and the new generation says so.
        _session = null;
        _loadedMediaInfo = null;
        _loadedDuration = TimeSpan.Zero;

        if (session is null)
            return;

        Volatile.Write(
            ref _sessionBinding,
            new SessionBinding(null, _sessionBinding.Generation + 1)
        );

        LogSessionDisposing();
        try
        {
            await session.DisposeAsync();
        }
        finally
        {
            // A session answers what it was given. One whose dispose broke off may not have, and its
            // callers would wait for good.
            foreach (var (number, request) in _frameRequests)
            {
                if (request.Given)
                    AnswerFrameRequest(number, FrameLandingResult.Superseded);
            }
        }
    }

    private async Task<Result> LoadSourceAsync(IMediaSource source)
    {
        _pendingLoadFailure = null;
        await RunPlaybackAsync(PlaybackTrigger.Load, source: source).ConfigureAwait(false);

        if (_pendingLoadFailure is { } loadFailure)
        {
            _pendingLoadFailure = null;
            return Result.Fail(loadFailure);
        }

        _loadedSource = source;
        return Result.Ok();
    }

    private async Task EnterPlayingFromPlayAsync()
    {
        // Per ADR-0028 §3, the session tracks first-play vs resume internally.
        // PlayAsync takes the appropriate path without controller-side state.
        var session = _session;
        if (session is null)
            return;

        await session.PlayAsync(_loopToken).ConfigureAwait(false);
    }

    // ── IAsyncDisposable ───────────────────────────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Releases the claims on the controller's sinks last, once the session and with it the graph
    /// and the pacer's delivery loop have been awaited, so nothing the controller sent can reach
    /// a sink after another player has claimed it (ADR-0085, decision 6). A dispose that throws
    /// releases them too, and still only after the session has been disposed.
    /// </para>
    /// <para>
    /// The first call tears down. A call made while it runs, or after, waits for it and ends as it
    /// did, so every caller returns only once the claims are released (ADR-0086, decision 3; #708).
    /// </para>
    /// <para>
    /// It first cancels the session operation the command loop is waiting on, an open or a play
    /// over a stalled source among them, and only then waits for the loop (#719). The
    /// cancellation interrupts the source's read (#709), so the dispose does not wait for the
    /// source. The command that was waiting completes with a failed <see cref="Result"/> that
    /// says the controller is disposing. Then it cancels a seek it started that is still going,
    /// and waits for that too, before it disposes the session. A session operation that ignores
    /// its token holds the dispose; after five seconds the controller logs once that it is
    /// waiting. What the seek's cancellation and the ticker's stop threw, and what the loop and
    /// the seeks ended with, is thrown once everything is torn down.
    /// </para>
    /// </remarks>
    public ValueTask DisposeAsync() =>
        _dispose.TryBegin() ? _dispose.EndAsync(TearDownAsync()) : _dispose.WaitAsync();

    /// <summary>The teardown the first <see cref="DisposeAsync"/> runs.</summary>
    private async ValueTask TearDownAsync()
    {
        // Cancels the session operation the loop is waiting on. The loop is waited for below, once
        // the channel is completed (#719).
        var loopStopped = _loop.StopAsync(CancellationToken.None);
        var failures = new FaultCollector();
        try
        {
            try
            {
                try
                {
                    try
                    {
                        // Stop folding position ticks before the ticker stops emitting them.
                        _loopStallSubscription?.Dispose();
                        _loopStallSubscription = null;

                        // Cancels the seek the loop started, and no more: cancelling is safe from
                        // any thread. The commands queued behind the seek, its id and its token
                        // source are the loop's until it ends (ADR-0023), and the loop may be
                        // draining that queue now. They are let go below, once it has ended. What
                        // a callback on the seek's token throws is kept for the end, so a throw
                        // here cannot leave those commands waiting for good.
                        failures.Run(() => CancelSeek(_activeSeekCancellation));
                        await failures.RunAsync(() => _tickerBinding.StopAsync()).ConfigureAwait(false);
                    }
                    finally
                    {
                        // Whatever the steps above threw, the loop is let end, and waited for,
                        // before the session goes.
                        _commandChannel.Writer.TryComplete();
                        failures.AddRange(
                            await WorkScope
                                .AwaitStopAsync(
                                    loopStopped,
                                    SlowWorkWarning.DefaultInterval,
                                    _timeProvider,
                                    LogDisposeWaitingForLoop
                                )
                                .ConfigureAwait(false)
                        );
                    }

                    // The loop may have started the ticker again as it finished the command it was
                    // running, after the stop above. It has ended, so nothing starts it after this.
                    await failures.RunAsync(() => _tickerBinding.StopAsync()).ConfigureAwait(false);
                }
                finally
                {
                    // The loop has ended, so it starts no more seeks or steps. Those it started are
                    // cancelled, and waited for before the session goes.
                    var seeksStopped = _seekRunners.StopAsync(CancellationToken.None);
                    OnAwaitingSeekRunners?.Invoke();
                    failures.AddRange(
                        await WorkScope
                            .AwaitStopAsync(
                                seeksStopped,
                                SlowWorkWarning.DefaultInterval,
                                _timeProvider,
                                LogDisposeWaitingForSeek
                            )
                            .ConfigureAwait(false)
                    );
                }

                DisposeCoordination();
            }
            finally
            {
                // Whatever the steps before it did, the session goes before the claims do.
                await DisposeSessionAsync();
            }

            _playbackStateSubject.Dispose();
            _seekStateSubject.Dispose();
            _repeatModeSubject.Dispose();
            _loopRestartedSubject.Dispose();
            _itemFailedSubject.Dispose();
            _itemLoopedSubject.Dispose();
            _loopStalledSubject.Dispose();
            _itemStalledSubject.Dispose();
            _errorSubject.Dispose();
            _positionTickSubject.Dispose();

            // A factory that owns what it built — a coordinator this controller's own queue lives
            // in — is disposed here. One built from a player's coordinator disposes nothing.
            (_sessionFactory as IDisposable)?.Dispose();

            LogDisposed();
        }
        finally
        {
            _sinkClaims?.Dispose();
        }

        // What the seek's cancellation and the ticker's stops threw and what the loop and the seek
        // runners ended with, once everything is torn down (ADR-0086, decision 3.4).
        failures.ThrowIfAny();
    }

    /// <summary>
    /// Raised by the dispose, on its thread, as it begins to wait for the seek runners, once the
    /// dispatch loop has ended and before the session is disposed. Internal: a seam for tests.
    /// </summary>
    internal Action? OnAwaitingSeekRunners { get; set; }
}

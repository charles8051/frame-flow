// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.ExceptionServices;
using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Core;
using FrameFlow.Playback.Diagnostics;

namespace FrameFlow.Player;

/// <summary>
/// Concrete <see cref="IMediaPlayer"/> built by
/// <see cref="FrameFlowPlayer"/>. Wraps an
/// <see cref="IPlaybackController"/> (driving one warm <c>PlaylistSession</c>)
/// and a shared <see cref="PlaylistCoordinator"/>, projecting both to the
/// playlist player surface.
/// </summary>
/// <remarks>
/// Transport + state come from the controller; the playlist facets (queue,
/// current source, transitions, per-item <see cref="MediaInfo"/> /
/// <see cref="Duration"/>) come from the coordinator. Reading current-item
/// metadata from the coordinator — rather than the controller's load-time
/// snapshot — is what lets the metadata follow the playlist without disturbing
/// the controller's "immutable loaded snapshot" model.
/// </remarks>
internal sealed class PlaylistMediaPlayerCore : IMediaPlayer
{
    private readonly IPlaybackController _controller;
    private readonly PlaylistCoordinator _coordinator;
    private readonly IAudioSink? _audioSink;
#pragma warning disable CA2213 // Disposed in TearDownAsync via FaultCollector.
    private readonly LoopRangeController _loopRange;
#pragma warning restore CA2213

    private readonly ProjectionObservable<
        StateTransition<PlaybackState>,
        PlaybackState
    > _stateChanged;
    private readonly ReconnectSupervisor? _reconnectSupervisor;
    private readonly object _reconnectGate = new();
    private long _reconnectGeneration;
#pragma warning disable CA2213 // Disposed in TearDownAsync via FaultCollector.
    private readonly IDisposable? _reconnectErrorSub;
    private readonly IDisposable? _reconnectTransitionSub;
    private readonly IDisposable? _reconnectStateSub;
    private CancellationTokenSource? _reconnectAttemptCts;
#pragma warning restore CA2213
    private int _reconnectInFlight;

    internal PlaylistMediaPlayerCore(
        IPlaybackController controller,
        PlaylistCoordinator coordinator,
        IAudioSink? audioSink,
        ReconnectOptions? reconnectOptions = null,
        TimeProvider? timeProvider = null
    )
    {
        _controller = controller;
        _coordinator = coordinator;
        _audioSink = audioSink;
        _volumeControl = audioSink as IVolumeControl;
        _loopRange = new LoopRangeController(controller, coordinator);

        _stateChanged = new ProjectionObservable<StateTransition<PlaybackState>, PlaybackState>(
            controller.PlaybackStateChanged,
            t => t.Current
        );

        if (reconnectOptions is not null)
        {
            _reconnectSupervisor = new ReconnectSupervisor(reconnectOptions, timeProvider);
            _reconnectAttemptCts = new CancellationTokenSource();
            _reconnectErrorSub = controller.ErrorOccurred.Subscribe(OnErrorForReconnect);
            _reconnectTransitionSub = coordinator.SourceTransitioned.Subscribe(_ =>
            {
                _reconnectSupervisor.Reset();
                CancelPendingReconnect();
            });
            _reconnectStateSub = controller.PlaybackStateChanged.Subscribe(t =>
            {
                if (t.Current is PlaybackState.Paused or PlaybackState.Idle or PlaybackState.Unloaded)
                    CancelPendingReconnect();
            });
        }
    }

    // ── IMediaTransport: state ─────────────────────────────────────────────────

    public PlaybackState State => _controller.State;
    public TimeSpan Position => _controller.Position;
    public TimeSpan Duration => _coordinator.CurrentDuration;
    public BufferedRange? BufferedRange => GetDiagnostics().BufferedRange;

    // Null while nothing is loaded, matching IPlaybackController.MediaInfo. It used to throw,
    // which made a reachable state look like a caller error and cost FrameFlowStreamSummary a
    // bare catch around a property read.
    public MediaInfo? MediaInfo => _coordinator.CurrentMediaInfo;

    public IObservable<PlaybackState> StateChanged => _stateChanged;
    public IObservable<TimeSpan> PositionTick => _controller.PositionTick;
    public IObservable<LoopRestarted> LoopRestarted => _controller.LoopRestarted;
    public IObservable<LoopStalled> LoopStalled => _controller.LoopStalled;
    public IObservable<PlaybackError> ErrorOccurred => _controller.ErrorOccurred;

    // From the controller, as the stream is: the getter and the stream report one mode. The
    // coordinator follows the controller through the session factory on the dispatch loop.
    public RepeatMode RepeatMode => _controller.RepeatMode;
    public IObservable<StateTransition<RepeatMode>> RepeatModeChanged =>
        _controller.RepeatModeChanged;

    public PlaybackDiagnosticsSnapshot GetDiagnostics()
    {
        var snapshot = _controller.GetDiagnostics();
        var buffered = BufferedRangeCalculator.Compute(
            snapshot.Position,
            snapshot.Duration,
            snapshot.Pipeline.Stream.Demux.LatestPacketPts,
            snapshot.Pipeline.Stream.Demux.EndOfStreamReached
        );
        return buffered is null ? snapshot : snapshot with { BufferedRange = buffered };
    }

    private void CancelPendingReconnect()
    {
        CancellationTokenSource? previous;
        lock (_reconnectGate)
        {
            _reconnectGeneration++;
            previous = _reconnectAttemptCts;
            _reconnectAttemptCts = _dispose.HasBegun ? null : new CancellationTokenSource();
            previous?.Cancel();
        }
        previous?.Dispose();
    }

    private void OnErrorForReconnect(PlaybackError error)
    {
        var supervisor = _reconnectSupervisor;
        if (supervisor is null || _dispose.HasBegun)
            return;

        if (!ReconnectPolicy.IsTransient(error.Category))
            return;

        var source = _coordinator.CurrentSource;
        if (source?.Uri is null)
            return;

        if (Interlocked.CompareExchange(ref _reconnectInFlight, 1, 0) != 0)
            return;

        long generation;
        CancellationTokenSource? linked;
        lock (_reconnectGate)
        {
            if (_dispose.HasBegun || _reconnectAttemptCts is null)
            {
                Volatile.Write(ref _reconnectInFlight, 0);
                return;
            }
            generation = _reconnectGeneration;
#pragma warning disable CA2000 // Disposed inside RunReconnectAsync.
            linked = CancellationTokenSource.CreateLinkedTokenSource(_reconnectAttemptCts.Token);
#pragma warning restore CA2000
        }

        _ = RunReconnectAsync(supervisor, source, error, generation, linked);
    }

    private async Task RunReconnectAsync(
        ReconnectSupervisor supervisor,
        IMediaSource source,
        PlaybackError error,
        long expectedGeneration,
        CancellationTokenSource attemptCts
    )
    {
        using var _ = attemptCts;
        try
        {
            await supervisor
                .RunRecoveryLoopAsync(
                    error,
                    async ct =>
                    {
                        if (
                            _dispose.HasBegun
                            || Volatile.Read(ref _reconnectGeneration) != expectedGeneration
                            || !ReferenceEquals(_coordinator.CurrentSource, source)
                            || _controller.State is PlaybackState.Paused or PlaybackState.Idle or PlaybackState.Unloaded
                        )
                        {
                            return Result.Fail(ErrorCategory.InvalidOperation, "Playback stopped or source changed.");
                        }

                        var load = await _controller.LoadAsync(source, ct).ConfigureAwait(false);
                        if (!load.IsSuccess)
                            return load;

                        if (
                            _dispose.HasBegun
                            || Volatile.Read(ref _reconnectGeneration) != expectedGeneration
                            || !ReferenceEquals(_coordinator.CurrentSource, source)
                        )
                        {
                            return Result.Fail(ErrorCategory.InvalidOperation, "Playback stopped or source changed.");
                        }
                        return await _controller.PlayAsync(ct).ConfigureAwait(false);
                    },
                    attemptCts.Token
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by pause, unload, source transition, or player disposal.
        }
        finally
        {
            Volatile.Write(ref _reconnectInFlight, 0);
        }
    }

    // Same shape as MediaPlayerCore: forward to the sink when it implements
    // IVolumeControl, otherwise keep the write locally so the getters
    // round-trip for UI that reads the value back.
    private readonly IVolumeControl? _volumeControl;
    private readonly object _volumeGate = new();
    private readonly Queue<float> _pendingVolumes = new();
    private readonly Queue<bool> _pendingMutes = new();
    private bool _drainingVolumes;
    private bool _drainingMutes;
#pragma warning disable CA2213 // Disposed in TearDownAsync via FaultCollector.
    private readonly PlaybackSubject<float> _volumeChanged = new();
    private readonly PlaybackSubject<bool> _mutedChanged = new();
#pragma warning restore CA2213
    private float _detachedVolume = 1.0f;

    // Validation is the sink's contract, not the player's, but a write that
    // never reaches a sink still has to honour it — otherwise IMediaTransport.Volume
    // becomes the one path that can read back NaN. Mirrors the guard in
    // IVolumeControl implementations (ADR-0065).
    private static float ValidatedVolume(float value) =>
        float.IsNaN(value) || value < 0f
            ? throw new ArgumentOutOfRangeException(
                nameof(value),
                "Volume must be a non-negative, non-NaN float."
            )
            : value;

    private bool _detachedMuted;

    public bool SupportsVolumeControl => _volumeControl is not null;

    public IObservable<float> VolumeChanged => _volumeChanged;

    public IObservable<bool> MutedChanged => _mutedChanged;

    public LoopRange? LoopRange => _loopRange.Current;

    public IObservable<LoopRange?> LoopRangeChanged => _loopRange.Changed;

    public Task<Result> SetLoopRangeAsync(
        TimeSpan? start,
        TimeSpan? end,
        CancellationToken cancellationToken = default
    )
    {
        if (RefusalWhileUnusable("set loop range") is { } refused)
            return Task.FromResult(Result.Fail(refused));

        return _loopRange.SetAsync(start, end, cancellationToken);
    }

    public float Volume
    {
        get => _volumeControl?.Volume ?? Volatile.Read(ref _detachedVolume);
        set
        {
            bool drain = false;
            lock (_volumeGate)
            {
                float previous = _volumeControl?.Volume ?? _detachedVolume;
                float current;
                if (_volumeControl is not null)
                {
                    _volumeControl.Volume = value;
                    current = _volumeControl.Volume;
                }
                else
                {
                    current = ValidatedVolume(value);
                    _detachedVolume = current;
                }

                if (current != previous)
                {
                    _pendingVolumes.Enqueue(current);
                    if (!_drainingVolumes)
                    {
                        _drainingVolumes = true;
                        drain = true;
                    }
                }
            }

            if (drain)
                DrainVolumeChanges();
        }
    }

    public bool Muted
    {
        get => _volumeControl?.Muted ?? Volatile.Read(ref _detachedMuted);
        set
        {
            bool drain = false;
            lock (_volumeGate)
            {
                bool previous = _volumeControl?.Muted ?? _detachedMuted;
                bool current;
                if (_volumeControl is not null)
                {
                    _volumeControl.Muted = value;
                    current = _volumeControl.Muted;
                }
                else
                {
                    current = value;
                    _detachedMuted = current;
                }

                if (current != previous)
                {
                    _pendingMutes.Enqueue(current);
                    if (!_drainingMutes)
                    {
                        _drainingMutes = true;
                        drain = true;
                    }
                }
            }

            if (drain)
                DrainMuteChanges();
        }
    }

    // Drain in commit order outside _volumeGate so callbacks never run under the lock and
    // concurrent writers cannot publish an earlier value after a later one.
    private void DrainVolumeChanges()
    {
        while (true)
        {
            float next;
            lock (_volumeGate)
            {
                if (!_pendingVolumes.TryDequeue(out next))
                {
                    _drainingVolumes = false;
                    return;
                }
            }

            _volumeChanged.OnNext(next);
        }
    }

    private void DrainMuteChanges()
    {
        while (true)
        {
            bool next;
            lock (_volumeGate)
            {
                if (!_pendingMutes.TryDequeue(out next))
                {
                    _drainingMutes = false;
                    return;
                }
            }

            _mutedChanged.OnNext(next);
        }
    }

    // ── IMediaTransport: transport ─────────────────────────────────────────────

    // ADR-0069: pass-throughs. The controller already answers in Result.
    public Task<Result> PlayAsync(CancellationToken cancellationToken = default) =>
        _controller.PlayAsync(cancellationToken);

    public Task<Result> PauseAsync(CancellationToken cancellationToken = default) =>
        _controller.PauseAsync(cancellationToken);

    public Task<Result> SeekAsync(
        TimeSpan position,
        CancellationToken cancellationToken = default
    ) => _controller.SeekAsync(position, cancellationToken);

    public Task<Result<FrameLanding>> SeekToFrameAsync(
        TimeSpan position,
        CancellationToken cancellationToken = default
    ) => _controller.SeekToFrameAsync(position, cancellationToken);

    public Task<Result<FrameLanding>> StepAsync(
        StepDirection direction,
        CancellationToken cancellationToken = default
    ) => _controller.StepAsync(direction, cancellationToken);

    public Task<Result> SetRepeatModeAsync(
        RepeatMode mode,
        CancellationToken cancellationToken = default
    ) => _controller.SetRepeatModeAsync(mode, cancellationToken);

    // ── IMediaPlayer ────────────────────────────────────────────────

    public IMediaSource? CurrentSource => _coordinator.CurrentSource;

    public bool IsShuffled => _coordinator.IsShuffled;

    public IObservable<PlaylistTransition> SourceTransitioned => _coordinator.SourceTransitioned;

    public IObservable<PlaylistSnapshot> PlaylistChanged => _coordinator.PlaylistChanged;

    // Both come from the controller rather than the coordinator: the ordering against
    // ErrorOccurred / LoopRestarted, and the drop of a report from a superseded session, are
    // properties of the controller's dispatch loop, and a coordinator-side raise would have
    // neither.
    public IObservable<PlaylistItemFailed> ItemFailed => _controller.ItemFailed;

    public IObservable<PlaylistItemLooped> ItemLooped => _controller.ItemLooped;

    public IObservable<PlaylistItemStalled> ItemStalled => _controller.ItemStalled;

    public Task<PlaylistItem> EnqueueAsync(
        IMediaSource source,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        return Task.FromResult(_coordinator.Enqueue(source));
    }

    public Task<PlaylistItem> EnqueueAsync(
        MediaClip clip,
        CancellationToken cancellationToken = default
    ) => Task.FromResult(_coordinator.Enqueue(clip));

    public Task<PlaylistItem?> SetNextAsync(
        IMediaSource? source,
        CancellationToken cancellationToken = default
    ) => Task.FromResult(_coordinator.SetNext(source));

    public Task<PlaylistItem> SetNextAsync(
        MediaClip clip,
        CancellationToken cancellationToken = default
    ) => Task.FromResult(_coordinator.SetNext(clip));

    public Task<PlaylistItem> AddAsync(
        IMediaSource source,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        return Task.FromResult(_coordinator.Add(source));
    }

    public Task<PlaylistItem> AddAsync(
        MediaClip clip,
        CancellationToken cancellationToken = default
    ) => Task.FromResult(_coordinator.Add(clip));

    public PlaylistSnapshot GetPlaylist() => _coordinator.Snapshot();

    public Task SkipToNextAsync(CancellationToken cancellationToken = default)
    {
        _coordinator.RequestSkip();
        return Task.CompletedTask;
    }

    public Task<Result> SkipToPreviousAsync(CancellationToken cancellationToken = default)
    {
        if (RefusalWhileUnusable("skip to the previous item") is { } refused)
            return Task.FromResult(Result.Fail(refused));

        return Task.FromResult(
            _coordinator.RequestSkipPrevious() switch
            {
                JumpRequest.NotInPlayer => Result.Fail(
                    ErrorCategory.InvalidOperation,
                    "Cannot skip to the previous item: there is no previous item."
                ),
                _ => Result.Ok(),
            }
        );
    }

    public Task<Result> MoveAsync(
        PlaylistItem item,
        int targetIndex,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(item);
        if (RefusalWhileUnusable("move an item") is { } refused)
            return Task.FromResult(Result.Fail(refused));

        var (_, found) = _coordinator.Move(item, targetIndex);
        return Task.FromResult(
            found
                ? Result.Ok()
                : Result.Fail(
                    ErrorCategory.InvalidOperation,
                    $"Cannot move '{item}': it is not in the playlist."
                )
        );
    }

    public Task<Result> SetShuffleAsync(
        bool enabled,
        int? seed = null,
        CancellationToken cancellationToken = default
    )
    {
        if (RefusalWhileUnusable("change shuffle mode") is { } refused)
            return Task.FromResult(Result.Fail(refused));

        _coordinator.SetShuffle(enabled, seed);
        return Task.FromResult(Result.Ok());
    }

    public Task<Result> JumpToAsync(PlaylistItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (RefusalWhileUnusable("jump") is { } refused)
            return Task.FromResult(Result.Fail(refused));

        return Task.FromResult(
            _coordinator.RequestJump(item) switch
            {
                JumpRequest.NotInPlayer => Result.Fail(
                    ErrorCategory.InvalidOperation,
                    $"Cannot jump to '{item}': it is not in the player."
                ),
                _ => Result.Ok(),
            }
        );
    }

    public Task<Result> PrepareAsync(PlaylistItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (RefusalWhileUnusable("prepare an item") is { } refused)
            return Task.FromResult(Result.Fail(refused));
        return _coordinator.RequestPrepareAsync(item, cancellationToken);
    }

    public Task<Result> RemoveAsync(PlaylistItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Task.FromResult(
            _coordinator.Remove(item)
                ? Result.Ok()
                : Result.Fail(
                    ErrorCategory.InvalidOperation,
                    $"Cannot remove '{item}': it is not in the player."
                )
        );
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        _coordinator.Clear();
        return Task.CompletedTask;
    }

    public Task<Result<IReadOnlyList<PlaylistItem>>> ReplaceAsync(
        IEnumerable<IMediaSource> sources,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(sources);
        return ReplaceAsync(sources.Select(s => new MediaClip(s)), nameof(sources), cancellationToken);
    }

    public Task<Result<IReadOnlyList<PlaylistItem>>> ReplaceAsync(
        IEnumerable<MediaClip> clips,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(clips);
        return ReplaceAsync(clips, nameof(clips), cancellationToken);
    }

    private async Task<Result<IReadOnlyList<PlaylistItem>>> ReplaceAsync(
        IEnumerable<MediaClip> clips,
        string paramName,
        CancellationToken cancellationToken
    )
    {
        var list = clips.ToList();
        if (list.Count == 0)
            throw new ArgumentException(
                "A replacement playlist requires at least one source.",
                paramName
            );

        if (_dispose.HasBegun)
            return Result<IReadOnlyList<PlaylistItem>>.Fail(Disposed("replace the playlist"));

        var items = _coordinator.Replace(list);
        if (_controller.State != PlaybackState.Error)
            return Result<IReadOnlyList<PlaylistItem>>.Ok(items);

        // In Error there is no session to take the jump. The load resets the controller and
        // opens the new playlist, whose first take is the jump the replace recorded (#758).
        var load = await _controller.LoadAsync(items[0].Source, cancellationToken).ConfigureAwait(false);

        // A load refused because another call has already left Error is not a failure: the live
        // session takes the jump this replace recorded.
        return load.IsSuccess
            || (
                _controller.State != PlaybackState.Error
                && load.Error.Category == ErrorCategory.InvalidOperation
            )
            ? Result<IReadOnlyList<PlaylistItem>>.Ok(items)
            : Result<IReadOnlyList<PlaylistItem>>.Fail(load.Error);
    }

    // A jump or a prepare needs a player that can still play. In Error there is no session to
    // take it until a replace or a load recovers the player, and once disposed there is none.
    //
    // Returns the error rather than a refusing Result so that both callers can wrap it in
    // whichever Result shape they return. A Result? would carry the refusal in a type whose
    // Error is nullable, and the generic caller had to suppress that with a `!`.
    private PlaybackError? RefusalWhileUnusable(string what)
    {
        if (_dispose.HasBegun)
            return Disposed(what);
        if (_controller.State == PlaybackState.Error)
            return new PlaybackError(
                ErrorCategory.InvalidOperation,
                $"Cannot {what}: the player is in Error."
            );
        return null;
    }

    private static PlaybackError Disposed(string what) =>
        new(ErrorCategory.InvalidOperation, $"Cannot {what}: the player is disposed.");

    // ── Lifetime ────────────────────────────────────────────────────────────

    // Runs the teardown once and has every other dispose wait for it (ADR-0086, decision 3).
    private readonly DisposeOnce _dispose = new();

    /// <summary>
    /// Disposes the controller, which releases the claims on the sinks once its session is gone,
    /// and then the coordinator, whatever the controller's dispose threw. The first call tears
    /// down. A call made while it runs, or after, waits for it and ends as it did, so it returns
    /// only once the claims are released and the coordinator is disposed, and the coordinator is
    /// disposed once, after the controller (#708).
    /// </summary>
    /// <remarks>
    /// Throws what the controller's dispose threw, once the coordinator is disposed, where it used
    /// to log it and return: one exception, or an <see cref="AggregateException"/> with what the
    /// coordinator's dispose threw too (ADR-0086, decision 3.4).
    /// </remarks>
    public ValueTask DisposeAsync() => _dispose.RunAsync(TearDownAsync);

    /// <summary>The teardown the first <see cref="DisposeAsync"/> runs.</summary>
    private async ValueTask TearDownAsync()
    {
        var failures = new FaultCollector();
        failures.Run(CancelPendingReconnect);
        failures.Run(() => _reconnectErrorSub?.Dispose());
        failures.Run(() => _reconnectTransitionSub?.Dispose());
        failures.Run(() => _reconnectStateSub?.Dispose());
        await failures.RunAsync(() => _controller.DisposeAsync()).ConfigureAwait(false);
        failures.Run(_coordinator.Dispose);
        failures.Run(_loopRange.Dispose);
        failures.Run(_volumeChanged.Dispose);
        failures.Run(_mutedChanged.Dispose);
        failures.Run(() =>
        {
            CancellationTokenSource? cts;
            lock (_reconnectGate)
            {
                cts = _reconnectAttemptCts;
                _reconnectAttemptCts = null;
            }
            cts?.Dispose();
        });
        failures.ThrowIfAny();
    }
}

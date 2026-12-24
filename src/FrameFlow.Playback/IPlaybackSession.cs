// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Media;
using FrameFlow.Playback.Core;
using FrameFlow.Playback.Diagnostics;

namespace FrameFlow.Playback;

/// <summary>
/// Internal lifecycle interface for a playback session. The controller calls these
/// methods from its entry actions — the session does not own state transitions.
/// </summary>
/// <remarks>
/// <para>
/// Per R018 and D004, this interface is internal. The public API surface is
/// <see cref="IPlaybackController"/>. Transport-control methods have been replaced
/// with lifecycle-oriented operations that the controller orchestrates.
/// </para>
/// <para>
/// The session owns runtime resources such as demux, decoders, worker orchestration,
/// and clock coordination. It may activate, pause, resume, or deactivate caller-supplied
/// sinks as part of those lifecycle operations, but it does not own the sink object
/// lifetime and must not dispose externally supplied sink instances.
/// </para>
/// </remarks>
internal interface IPlaybackSession : IAsyncDisposable
{
    // ── Read-only state for controller delegation ───────────────────────

    /// <summary>Media information available after <see cref="InitializeAsync"/>.</summary>
    MediaInfo? MediaInfo { get; }

    /// <summary>Total duration of the loaded media.</summary>
    TimeSpan Duration { get; }

    /// <summary>
    /// Returns the pipeline-level diagnostics snapshot (ADR-0034). Default
    /// returns <see cref="PipelineDiagnosticsSnapshot.Empty"/>; concrete
    /// sessions override to delegate to their underlying runtime.
    /// </summary>
    PipelineDiagnosticsSnapshot GetPipelineDiagnostics() => PipelineDiagnosticsSnapshot.Empty;

    /// <summary>
    /// Prepares a replay from <c>Ended</c> and says whether it has something to play. The
    /// controller's replay disposes this session and loads the same source on a new one, so it
    /// calls this once first, and refuses the Play without unloading when the answer is no. A
    /// playlist session takes the item the replay starts with here, so an edit before the new
    /// session loads cannot leave it nothing. A single source always has something.
    /// </summary>
    bool TryBeginReplay() => true;

    /// <summary>
    /// Whether an item is waiting to start although this session has reported its end: a jump
    /// recorded after the session ended, before the controller handled that end. The controller
    /// starts it instead of ending (#809).
    /// </summary>
    bool HasStartWaiting => false;

    /// <summary>
    /// Whether this session, at <c>Ended</c>, still holds media a seek can reposition. The
    /// controller refuses a seek from <c>Ended</c> when it does not. A single source always
    /// does.
    /// </summary>
    bool CanSeekFromEnded => true;

    /// <summary>
    /// The number of the session's current run. It advances each time a seek or a rewind stops the
    /// run in progress, once that run's work has ended and before the next run starts. A seek
    /// cancelled while it waits for that work does not advance it. See
    /// <see cref="SubstrateSession.RunNumber"/>.
    /// </summary>
    /// <remarks>
    /// The controller reads it when the session reports end-of-stream, and again when it handles
    /// the report, and drops the report if the two differ (#195). A session that reports a run
    /// therefore invokes <see cref="SessionCallbacks.OnEndOfStream"/> while the run that ended is
    /// the current one, before a seek or rewind can advance this number. It must not defer the
    /// callback past that point. <see cref="SubstrateSession"/> raises it in step order, before it
    /// steps anything else. An item runtime must report it.
    /// A session that never reports a stale end-of-stream itself keeps the default: a playlist
    /// session drops its items' stale ones, and its own end-of-stream must stand, since the seek
    /// queued behind it may have no item left to reposition.
    /// </remarks>
    int RunNumber => 0;

    /// <summary>
    /// What this session is presenting: whether it expects its current item to repeat, and which
    /// item has started. The controller reads it on every position tick, for the loop-stall
    /// watchdog.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is one value rather than two properties because the fold needs a consistent pair: a
    /// verdict about one item and an attribution naming another is the defect this shape exists to
    /// make unrepresentable. An implementation answers from one read of its queue.
    /// </para>
    /// <para>
    /// A stall is detected by the controller's own fold rather than reported by the session, so
    /// this is pulled rather than pushed — which is also why it answers for the session's first
    /// item, unlike the current-item-changed callback. An item runtime, which is driven by a
    /// session rather than by the controller, answers <see cref="SessionPresentation.Empty"/>.
    /// </para>
    /// </remarks>
    SessionPresentation Presentation => SessionPresentation.Empty;

    // ── Lifecycle methods (called by PlaybackController entry actions) ──

    /// <summary>
    /// Opens the media source, creates demux session, decoders, pipeline controller,
    /// and decoding pipeline. Does NOT start workers or transition states.
    /// </summary>
    ValueTask InitializeAsync(IMediaSource source, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pre-warms the pipeline by starting the decoder graph with sink-side
    /// gates closed and awaiting at least one decoded video frame before
    /// returning. Absorbs hardware-decoder cold-start latency during the
    /// controller's <c>InitialBuffering</c> state so the first
    /// <see cref="PlayAsync"/> can open the gates with a frame already ready —
    /// preventing audio from running ahead of video on a fresh start.
    /// </summary>
    /// <remarks>
    /// Idempotent. Audio-only sources return immediately. Implementations that
    /// do no warmup work may return synchronously. It returns without a frame
    /// when none can come before the first play, as when the audio held behind
    /// the gates keeps the next video packet from being read (#885).
    /// </remarks>
    ValueTask WarmUpAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts or resumes playback. The session tracks its own activation state
    /// internally: the first call after <see cref="InitializeAsync"/> activates
    /// renderers, starts the clock, and launches pipeline workers; subsequent
    /// calls (after a pause) resume the existing runtime without reactivating.
    /// </summary>
    /// <remarks>
    /// Per ADR-0028 §3, the controller no longer distinguishes first-play from
    /// resume — that state lives inside the session. After a terminal teardown
    /// (stop, error, natural end) a new session instance is required before
    /// calling <see cref="PlayAsync"/> again.
    /// </remarks>
    ValueTask PlayAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Pauses workers, clock, and audio sink without tearing down the pipeline or changing
    /// sink ownership.
    /// </summary>
    ValueTask PauseAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Seeks to <paramref name="position"/> by flushing the pipeline, repositioning
    /// the demux session, resetting the clock, and transiently quiescing audio output.
    /// Does not check or transition state.
    /// </summary>
    ValueTask SeekAsync(TimeSpan position, CancellationToken cancellationToken = default);

    /// <summary>
    /// Seeks as <see cref="SeekAsync"/> does, completing when it does, for a caller that waits for the
    /// frame. The session answers <paramref name="request"/> once, on
    /// <see cref="SessionCallbacks.OnStillFrameLanded"/>, before this completes or after. It does so
    /// whatever becomes of the seek, one it never carries out included.
    /// </summary>
    /// <param name="position">Target position in media time.</param>
    /// <param name="request">The caller's number for the request, which the answer carries back.</param>
    /// <param name="cancellationToken">Cancels the seek, and not only the wait for it.</param>
    // [[frame-step-adr/D6]]
    ValueTask SeekToFrameAsync(TimeSpan position, long request, CancellationToken cancellationToken);

    /// <summary>
    /// What keeps the media this session holds from being stepped, at <c>Ended</c>, where nothing
    /// replaces it. The controller answers a step there without asking for one: forward shows nothing,
    /// and backward leaves <c>Ended</c>, which one that is refused must not do.
    /// </summary>
    // [[frame-step-adr/D9]]
    ItemRefusal StepRefusal => ItemRefusal.None;

    /// <summary>
    /// Shows the next frame of the paused item, or the one before, without waiting for it. The session
    /// answers <paramref name="request"/> once, on <see cref="SessionCallbacks.OnStillFrameLanded"/>, as
    /// for <see cref="SeekToFrameAsync"/>. A step that is refused, or that comes before the last frame
    /// has landed, succeeds, and its answer says so. One that fails may leave media that cannot play on.
    /// </summary>
    /// <param name="direction">Which way.</param>
    /// <param name="request">The caller's number for the request, which the answer carries back.</param>
    /// <param name="cancellationToken">Cancels the step, and not only the wait for it.</param>
    // [[frame-step-adr/D9]]
    ValueTask StepAsync(StepDirection direction, long request, CancellationToken cancellationToken);

    /// <summary>
    /// Rewinds a single-source loop back to its start (<see cref="TimeSpan.Zero"/>) for a
    /// <c>RepeatMode.One</c> loop boundary, using the cheapest path that produces a clean
    /// A/V restart from frame 0 with the master clock re-seated to the loop epoch.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>How it differs from <see cref="SeekAsync"/>(0).</b> A <c>RepeatMode.One</c> loop is
    /// driven by natural end-of-stream: when the controller fires this, the graph and demux
    /// pump have already run dry and completed cleanly, so there is nothing in flight to
    /// cancel. The full seek path, by contrast, is built for a seek that can land at any time
    /// during active playback: it cancels the run's work to stop a running graph mid-flight
    /// (the cancel-mid-GPU-op implicated in the native seek-cancel wedge), tears the graph
    /// down, then rebuilds a brand-new graph topology on restart. The rewind keeps the
    /// long-lived graph object and merely re-runs it after repositioning the demuxer and
    /// resetting the decoders — with no in-flight work to cancel and no graph
    /// teardown/rebuild, which is the recurring per-loop CPU/GPU spike on a 24/7 attract loop.
    /// </para>
    /// <para>
    /// <b>Correctness parity with the seek path.</b> The rewind performs the same
    /// position-discontinuity resets the seek path does — demuxer reposition to the first
    /// packet, the uniform <c>ResetForSeek</c> pass over decoders + pipeline (codec flush +
    /// packet-queue replacement + pending-packet drop), and the master-clock epoch reseat via
    /// <c>ISeekableClock.SeekBaseline(0)</c> — so the loop epoch is established exactly as a
    /// user seek to 0 would, with no gapless-loop clock drift and no pre-loop frame leaking
    /// across the boundary.
    /// </para>
    /// <para>
    /// Does not check or transition controller state; the controller routes this through the
    /// same seek state machine as a user seek so observers still see the loop as a seek and a
    /// concurrent user seek can cancel it.
    /// </para>
    /// </remarks>
    ValueTask RewindToStartAsync(CancellationToken cancellationToken = default) =>
        SeekAsync(TimeSpan.Zero, cancellationToken);

    /// <summary>
    /// Performs terminal teardown for the active runtime. The session must leave any
    /// caller-supplied sinks quiescent and detach runtime resources, but it must not
    /// dispose externally owned sink objects.
    /// </summary>
    new ValueTask DisposeAsync();
}

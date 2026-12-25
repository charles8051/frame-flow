// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Playback.Diagnostics;

namespace FrameFlow.Playback;

/// <summary>
/// Public contract for controlling media playback. Commands are serialized through
/// an internal channel and processed sequentially against the state machines.
/// All async methods return <see cref="Result"/> rather than throwing on expected failures.
/// </summary>
/// <remarks>
/// The controller manages three orthogonal state machines:
/// <list type="bullet">
///   <item><description>Primary playback region (8 public states; see <see cref="PlaybackState"/>)</description></item>
///   <item><description>Seeking region (3 states)</description></item>
///   <item><description>Repeat/loop region (2 modes)</description></item>
/// </list>
/// </remarks>
public interface IPlaybackController : IAsyncDisposable
{
    // ── Commands ──────────────────────────────────────────────────────────

    /// <summary>Load a media source and prepare the pipeline for playback.</summary>
    /// <remarks>
    /// Accepted from <see cref="PlaybackState.Idle"/>, after an unload, and from
    /// <see cref="PlaybackState.Error"/>, which the load resets and leaves.
    /// </remarks>
    Task<Result> LoadAsync(IMediaSource source, CancellationToken cancellationToken = default);

    /// <summary>Unload the media source and tear down the pipeline.</summary>
    Task<Result> UnloadAsync(CancellationToken cancellationToken = default);

    /// <summary>Start or resume forward playback.</summary>
    Task<Result> PlayAsync(CancellationToken cancellationToken = default);

    /// <summary>Pause playback at the current position.</summary>
    Task<Result> PauseAsync(CancellationToken cancellationToken = default);

    /// <summary>Seek to <paramref name="position"/> in the media timeline.</summary>
    /// <remarks>Completes when the seek is accepted. <see cref="SeekToFrameAsync"/> waits for its frame.</remarks>
    Task<Result> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default);

    /// <summary>
    /// Seek to <paramref name="position"/> in the media timeline, and complete when the frame there has
    /// been handed to the video sink, or when it is known that none will be.
    /// </summary>
    /// <param name="position">Where to seek to.</param>
    /// <param name="cancellationToken">
    /// Cancels the returned task. Before the seek has started it cancels the seek too, and after that the
    /// seek goes on.
    /// </param>
    /// <returns>
    /// What became of the frame. A failed <see cref="Result{T}"/> when the seek was refused, such as one
    /// with nothing loaded, or when the source, the decoder or the video sink failed before the frame was
    /// shown.
    /// </returns>
    /// <remarks>
    /// <para>
    /// While paused, the frame is the last one at or before the position, or the item's first when there is
    /// none, and the player stays paused. While playing, it is the first frame at or after the position. A
    /// pause before that one shows completes the call with the frame the player paused on.
    /// </para>
    /// <para>
    /// The wait blocks nothing. A newer seek or play before the frame is shown, or a skip, an unload or a
    /// dispose, takes its place, and the call completes with <see cref="FrameLandingOutcome.Superseded"/>.
    /// </para>
    /// <para>
    /// While paused, a frame that is still kept is shown with no decode. A play after that decodes before its
    /// first frame. Where a play comes next, end with <see cref="SeekAsync"/>, which readies it.
    /// </para>
    /// </remarks>
    // [[frame-step-adr/D6]]
    Task<Result<FrameLanding>> SeekToFrameAsync(
        TimeSpan position,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Show the next frame of a paused player, or the one before, and complete when it has been handed to
    /// the video sink, or when it is known that none will be. The position moves to the frame shown.
    /// </summary>
    /// <param name="direction">Which way to step.</param>
    /// <param name="cancellationToken">
    /// Cancels the returned task. Before the step has started it cancels the step too, and after that the
    /// step goes on.
    /// </param>
    /// <returns>
    /// What became of the frame. A failed <see cref="Result{T}"/> when the player cannot be stepped: with
    /// <see cref="ErrorCategory.InvalidOperation"/> while it plays, or when it has no moving video or no
    /// video sink, and with <see cref="ErrorCategory.Source"/> when the source cannot seek. Also when the
    /// source, the decoder or the video sink failed before the frame was shown.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Await a pause before the first step. One sent while the pause is still waiting its turn finds the
    /// player playing, and is refused.
    /// </para>
    /// <para>
    /// A step stays inside the item. With no frame left that way it completes with
    /// <see cref="FrameLandingOutcome.NoFrame"/> and changes nothing. When no frame has been shown since the
    /// last seek, load or jump, either direction shows the frame at the position.
    /// </para>
    /// <para>
    /// From <see cref="PlaybackState.Ended"/>, a step backward shows the frame before the last one shown and
    /// leaves the player <see cref="PlaybackState.Paused"/>, also when there is none. A step the item cannot
    /// take leaves it <see cref="PlaybackState.Ended"/>.
    /// </para>
    /// <para>
    /// One step at a time: a step sent before the last frame has been shown completes with
    /// <see cref="FrameLandingOutcome.Busy"/> and does nothing. A newer seek or play, or a skip, an unload or
    /// a dispose, takes the place of one under way, which completes with
    /// <see cref="FrameLandingOutcome.Superseded"/>.
    /// </para>
    /// </remarks>
    // [[frame-step-adr/D9]]
    Task<Result<FrameLanding>> StepAsync(StepDirection direction, CancellationToken cancellationToken = default);

    /// <summary>Change the repeat/loop mode.</summary>
    Task<Result> SetRepeatModeAsync(RepeatMode mode, CancellationToken cancellationToken = default);

    // ── State ────────────────────────────────────────────────────────────

    /// <summary>Current primary playback state.</summary>
    PlaybackState State { get; }

    /// <summary>Current seeking region state.</summary>
    SeekState SeekingState { get; }

    /// <summary>Current repeat/loop mode.</summary>
    RepeatMode RepeatMode { get; }

    /// <summary>
    /// Returns <see langword="true"/> when media frames are actively being
    /// rendered — the primary state is <see cref="PlaybackState.Playing"/>
    /// and no seek operation is in progress. Use this instead of comparing
    /// <see cref="State"/> directly when you need to know whether frames
    /// are flowing, since <see cref="State"/> remains
    /// <see cref="PlaybackState.Playing"/> during an in-progress seek.
    /// </summary>
    bool IsActivelyPresenting { get; }

    /// <summary>Current playback position.</summary>
    /// <remarks>
    /// From a play or a seek it stands at its target until the item's first sound, where the audio sink
    /// masters the clock.
    /// </remarks>
    TimeSpan Position { get; }

    /// <summary>Total duration of the loaded media, or <see cref="TimeSpan.Zero"/> if unknown.</summary>
    /// <remarks>
    /// On a playlist controller this is the current item's duration. It changes at each item
    /// boundary, shortly after the item becomes current.
    /// </remarks>
    TimeSpan Duration { get; }

    /// <summary>Metadata for the loaded media, or <see langword="null"/> if nothing is loaded.</summary>
    /// <remarks>
    /// On a playlist controller this is the current item's metadata. It changes at each item
    /// boundary, shortly after the item becomes current.
    /// </remarks>
    MediaInfo? MediaInfo { get; }

    // ── Observable events ────────────────────────────────────────────────

    /// <summary>Fires on every primary playback state transition.</summary>
    /// <remarks>
    /// Carries both ends of the transition, matching
    /// <see cref="SeekStateChanged"/> and <see cref="RepeatModeChanged"/>.
    /// <c>FrameFlow.Player</c>'s <c>IMediaTransport.StateChanged</c> projects this
    /// to the current state alone, which is why it keeps the shorter name: the
    /// two payloads differ, so one name for both would say they were
    /// interchangeable.
    /// </remarks>
    IObservable<StateTransition<PlaybackState>> PlaybackStateChanged { get; }

    /// <summary>Fires on every seeking state transition.</summary>
    IObservable<StateTransition<SeekState>> SeekStateChanged { get; }

    /// <summary>Fires on every repeat mode change.</summary>
    IObservable<StateTransition<RepeatMode>> RepeatModeChanged { get; }

    /// <summary>
    /// Fires when the current item is back at its start after it played to its end. For a single
    /// source the controller's own loop raises it under <c>RepeatMode.One</c>. A session that loops
    /// internally, a playlist, reports its own loops: under <c>RepeatMode.One</c>, and for its only
    /// item under <c>RepeatMode.All</c>. See <see cref="FrameFlow.Media.LoopRestarted"/>.
    /// </summary>
    IObservable<LoopRestarted> LoopRestarted { get; }

    /// <summary>
    /// The same loops as <see cref="LoopRestarted"/>, naming the item that looped. Raised first,
    /// carrying that stream's <see cref="FrameFlow.Media.LoopRestarted"/> instance by reference.
    /// Silent for a loop no session attributed to an item.
    /// </summary>
    IObservable<PlaylistItemLooped> ItemLooped { get; }

    /// <summary>
    /// Fires when a playlist item failed and was skipped, naming the item and how it failed.
    /// Raised before <see cref="ErrorOccurred"/> for the same failure, carrying that stream's
    /// <see cref="PlaybackError"/> instance by reference.
    /// </summary>
    /// <remarks>
    /// It is not every error. <see cref="ErrorOccurred"/> also carries the controller's own errors
    /// and faults an item runtime reports that belong to no item, and none of those appear here.
    /// It is also not every item failure: a failure before anything has played is fatal rather than
    /// recoverable, so the player's first item raises nothing here.
    /// </remarks>
    IObservable<PlaylistItemFailed> ItemFailed { get; }

    /// <summary>
    /// Fires when an expected loop appears to have stalled — the current item was expected to
    /// repeat, and the position overran the item duration without a restart, i.e. frame delivery
    /// stopped while the clock kept advancing. A single source expects a repeat under
    /// <c>RepeatMode.One</c>; a playlist answers for itself. Hosts can surface this to
    /// health/telemetry. See <see cref="FrameFlow.Media.LoopStalled"/>.
    /// </summary>
    IObservable<LoopStalled> LoopStalled { get; }

    /// <summary>
    /// The same stalls as <see cref="LoopStalled"/>, naming the item that wedged. Raised first,
    /// carrying that stream's <see cref="FrameFlow.Media.LoopStalled"/> instance by reference.
    /// Silent when the session presents no item of its own.
    /// </summary>
    IObservable<PlaylistItemStalled> ItemStalled { get; }

    /// <summary>Fires when an error occurs during playback.</summary>
    /// <remarks>
    /// An error that stops playback is raised as the controller enters
    /// <see cref="PlaybackState.Error"/>, which a <see cref="LoadAsync"/> leaves. A playlist
    /// controller also raises an error for
    /// each item that fails to start or faults while it plays, and then moves on without
    /// changing state. Failed items put it in <see cref="PlaybackState.Error"/> only when
    /// they keep failing in a row. A controller created with lateness recovery enabled
    /// raises an error if the recovery walk faults, and plays on without changing state.
    /// So does a controller whose video sink throws on a frame, at most once every five seconds:
    /// the frame is dropped and the next one presented. The failures are counted for the sink,
    /// across items, and the one that makes more than eight in a row fails the item playing, as a
    /// fault in its decoding does (#703).
    /// </remarks>
    IObservable<PlaybackError> ErrorOccurred { get; }

    /// <summary>Periodic position updates during playback.</summary>
    /// <remarks>
    /// A cadence, not a change notification, and named for it. The clock is
    /// sampled on a 250 ms <see cref="PeriodicTimer"/> bound to
    /// <see cref="PlaybackState.Playing"/>, and whatever it reads is pushed, so
    /// a value can repeat and the stream is silent while paused. A consumer
    /// that needs edge semantics has to compare for itself.
    /// </remarks>
    IObservable<TimeSpan> PositionTick { get; }

    // ── Diagnostics (ADR-0034) ────────────────────────────────────────────

    /// <summary>
    /// Returns a coherent snapshot of the controller's observable state plus
    /// pipeline-level rollup (ADR-0034). This is the sanctioned entry point
    /// for player UIs, integration tests, and any consumer that needs
    /// thread-safe access to "what's the playback doing right now?" without
    /// reaching into subsystem internals.
    /// </summary>
    /// <remarks>
    /// Cheap enough to call from a UI timer at ~2 Hz; not a hot-path call.
    /// Returns <see cref="PlaybackDiagnosticsSnapshot.Empty"/> when no media
    /// is loaded.
    /// </remarks>
    PlaybackDiagnosticsSnapshot GetDiagnostics();
}

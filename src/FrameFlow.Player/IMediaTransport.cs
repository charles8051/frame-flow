// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Diagnostics;

namespace FrameFlow.Player;

/// <summary>
/// Transport over whatever is playing now: play, pause, seek, repeat, volume, and the state and
/// position that go with them. A small, task-based API over <see cref="IPlaybackController"/>,
/// which it wraps and projects to a simpler shape.
/// <para>
/// This is a view, not a thing you get handed. <see cref="FrameFlowPlayer"/> builds an
/// <see cref="IMediaPlayer"/>, which is this plus the queue; a caller who only drives transport
/// names this instead. It is an interface rather than a concrete type because the
/// <c>FrameFlow.Avalonia</c> chrome controls take it as a polymorphic dependency — a seek bar, a
/// volume control and a state badge need exactly these members and nothing about a queue.
/// </para>
/// <para>
/// The members here act on the <b>current item</b>. <see cref="SeekAsync"/> seeks within its
/// timeline, and <see cref="Position"/>, <see cref="Duration"/> and <see cref="MediaInfo"/>
/// describe it, updating on <see cref="IMediaPlayer.SourceTransitioned"/>.
/// </para>
/// </summary>
/// <remarks>
/// <para>
/// <b>Error model (ADR-0069).</b> Transport commands return
/// <see cref="Result"/> rather than throwing, matching
/// <see cref="IPlaybackController"/>. A command that the state machine
/// refuses — a play with nothing to play, a seek with nothing loaded —
/// is an expected outcome, and <see cref="Result.Error"/> carries the
/// <see cref="ErrorCategory"/> the controller produced.
/// </para>
/// <para>
/// Exceptions are still thrown, for the cases that are not expected
/// outcomes: <see cref="ArgumentException"/> and friends for a caller that
/// passed something invalid, <see cref="ObjectDisposedException"/> for a
/// command issued once the player's disposal has begun, and whatever escapes
/// a sink or the decode stack. Failures that arise during playback surface on
/// <see cref="ErrorOccurred"/>. So does a command's failure that puts the
/// player into <see cref="PlaybackState.Error"/>, which the command's
/// <see cref="Result"/> also returns.
/// </para>
/// </remarks>
public interface IMediaTransport : IAsyncDisposable
{
    /// <summary>Begin or resume playback.</summary>
    /// <returns>
    /// A successful <see cref="Result"/>, or one whose
    /// <see cref="Result.Error"/> says why the command was refused.
    /// </returns>
    Task<Result> PlayAsync(CancellationToken cancellationToken = default);

    /// <summary>Pause playback at the current position.</summary>
    /// <returns>
    /// A successful <see cref="Result"/>, or one whose
    /// <see cref="Result.Error"/> says why the command was refused.
    /// </returns>
    Task<Result> PauseAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Seek to the given position in media time. On a paused item with moving video, the frame at
    /// that position is shown, and the item stays paused. An attached picture, such as an album's
    /// cover, is not moving video.
    /// </summary>
    /// <returns>
    /// A successful <see cref="Result"/>, or one whose
    /// <see cref="Result.Error"/> says why the command was refused, such as
    /// a seek with nothing loaded.
    /// </returns>
    /// <remarks>
    /// Completes when the seek is accepted, before its frame is shown. <see cref="SeekToFrameAsync"/> waits
    /// for the frame.
    /// </remarks>
    Task<Result> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default);

    /// <summary>
    /// Seek to the given position in media time, and complete when the frame there has been handed to the
    /// video sink, or when it is known that none will be.
    /// </summary>
    /// <param name="position">Where to seek to, in the current item.</param>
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
    /// <para>
    /// A frame handed to the sink may not be on the screen yet. This is
    /// <see cref="IPlaybackController.SeekToFrameAsync"/> unprojected.
    /// </para>
    /// </remarks>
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
    /// <para>
    /// A frame handed to the sink may not be on the screen yet. This is
    /// <see cref="IPlaybackController.StepAsync"/> unprojected.
    /// </para>
    /// </remarks>
    Task<Result<FrameLanding>> StepAsync(StepDirection direction, CancellationToken cancellationToken = default);

    /// <summary>Change repeat/loop behavior.</summary>
    /// <returns>
    /// A successful <see cref="Result"/>, or one whose
    /// <see cref="Result.Error"/> says why the command was refused.
    /// </returns>
    Task<Result> SetRepeatModeAsync(RepeatMode mode, CancellationToken cancellationToken = default);

    /// <summary>The repeat mode in force.</summary>
    /// <remarks>
    /// Set at build by the builder's <c>WithRepeatMode</c>, and after that by
    /// <see cref="SetRepeatModeAsync"/>; a refused command leaves it unchanged. This is
    /// <see cref="IPlaybackController.RepeatMode"/>.
    /// </remarks>
    RepeatMode RepeatMode { get; }

    /// <summary>Stream of repeat mode changes, carrying the mode moved from and the mode moved to.</summary>
    /// <remarks>
    /// <para>
    /// Fires once per change, before the <see cref="SetRepeatModeAsync"/> that made it completes.
    /// A command that asks for the mode already in force, or that is refused, changes nothing and
    /// raises nothing. Like <see cref="StateChanged"/> it carries changes only, so read
    /// <see cref="RepeatMode"/> when you subscribe.
    /// </para>
    /// <para>
    /// This is <see cref="IPlaybackController.RepeatModeChanged"/> unprojected, and keeps its name
    /// because it keeps its payload. <see cref="StateChanged"/> is named apart from the
    /// controller's stream because it drops the previous state.
    /// </para>
    /// </remarks>
    IObservable<StateTransition<RepeatMode>> RepeatModeChanged { get; }

    /// <summary>Current primary playback state.</summary>
    PlaybackState State { get; }

    /// <summary>Current playback position.</summary>
    /// <remarks>
    /// From a play or a seek it stands at its target until the item's first sound, where the audio sink
    /// masters the clock.
    /// </remarks>
    TimeSpan Position { get; }

    /// <summary>Total duration of the loaded media.</summary>
    TimeSpan Duration { get; }

    /// <summary>
    /// Estimated buffered range derived from the demux high-water mark relative to
    /// <see cref="Position"/>, or <see langword="null"/> when unknown (#940). Does not
    /// guarantee absence of mid-stream discontinuities or sparse gaps.
    /// </summary>
    BufferedRange? BufferedRange { get; }

    /// <summary>
    /// Metadata for the loaded media, or <see langword="null"/> when nothing is loaded.
    /// </summary>
    /// <remarks>
    /// Null is reachable and ordinary, not an error. A player built without
    /// <c>WithMedia</c> starts with its sinks warm and an empty queue, a player whose queue
    /// has been cleared has no current item, and a player between items has not finished
    /// opening the next one. It becomes non-null when the current item finishes loading,
    /// and <see cref="StateChanged"/> fires on that transition.
    /// </remarks>
    MediaInfo? MediaInfo { get; }

    /// <summary>Stream of primary playback state transitions.</summary>
    /// <remarks>
    /// Carries the state the player moved <i>to</i>, which is what a badge or a
    /// button row needs. The layer below reports the same transitions as
    /// <see cref="IPlaybackController.PlaybackStateChanged"/>, typed
    /// <c>StateTransition&lt;PlaybackState&gt;</c> so it also carries the state
    /// moved <i>from</i>. The two names differ because the two payloads do;
    /// take the controller's stream if you need the previous state.
    /// </remarks>
    IObservable<PlaybackState> StateChanged { get; }

    /// <summary>Stream of position updates.</summary>
    /// <remarks>
    /// A cadence, not a change notification. The controller samples the
    /// playback clock on a 250 ms <see cref="PeriodicTimer"/> while the player
    /// is in <see cref="PlaybackState.Playing"/> and pushes whatever it reads,
    /// so a value can repeat and the stream is silent while paused. This is
    /// <see cref="IPlaybackController.PositionTick"/> unprojected.
    /// </remarks>
    IObservable<TimeSpan> PositionTick { get; }

    /// <summary>
    /// Fires when the current item is back at its start after it played to its end. A playlist
    /// raises it under <see cref="RepeatMode.One"/>, and for its only item under
    /// <see cref="RepeatMode.All"/>; a single-source player raises it under
    /// <see cref="RepeatMode.One"/>. It does not fire for a skip, a jump or a rebuild after a
    /// failure. This is <see cref="IPlaybackController.LoopRestarted"/> unprojected.
    /// </summary>
    /// <remarks>
    /// <b>Paired with <see cref="IMediaPlayer.ItemLooped"/>.</b> A loop reaches both,
    /// <c>ItemLooped</c> first, and <see cref="PlaylistItemLooped.Loop"/> is this exact instance
    /// rather than a copy. A consumer subscribed to both discards the second sighting by
    /// reference equality.
    /// </remarks>
    IObservable<LoopRestarted> LoopRestarted { get; }

    /// <summary>
    /// Fires when an expected loop appears to have stalled — the position
    /// overran the item duration without a restart (frame delivery stopped while
    /// the clock kept advancing). Hosts can surface this to health/telemetry.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Paired with <see cref="IMediaPlayer.ItemStalled"/>.</b> A stall reaches both,
    /// <c>ItemStalled</c> first, and <see cref="PlaylistItemStalled.Stall"/> is this exact
    /// instance rather than a copy. A consumer subscribed to both discards the second sighting
    /// by reference equality.
    /// </para>
    /// <para>
    /// It fires on the rising edge only, and nothing recovers: the player does not rebuild the
    /// wedged item or bound the wait.
    /// </para>
    /// </remarks>
    IObservable<LoopStalled> LoopStalled { get; }

    /// <summary>
    /// Fires when a failure arises during playback, and whenever a failure puts the player into
    /// <see cref="PlaybackState.Error"/>, a command's failure included. A command refused with
    /// the state unchanged reports on its <see cref="Result"/> only.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Forwarded from <see cref="IPlaybackController.ErrorOccurred"/>. Without
    /// it a consumer holding only the player surface has no structured error
    /// channel for anything the decode stack reports mid-stream.
    /// </para>
    /// <para>
    /// <b>A command that fails into Error reports twice.</b> A <see cref="PlayAsync"/> whose item
    /// cannot be loaded, from <see cref="PlaybackState.Idle"/> or <see cref="PlaybackState.Ended"/>,
    /// moves the player to <see cref="PlaybackState.Error"/>. It returns a failed
    /// <see cref="Result"/>, and before it completes this fires with the same
    /// <see cref="PlaybackError"/> instance as <see cref="Result.Error"/>. The
    /// <see cref="Result"/> answers whoever called; this tells everyone else, such as an app
    /// watching a player whose Play button belongs to a chrome control. A consumer that handles
    /// both discards the second sighting by reference equality.
    /// </para>
    /// <para>
    /// A command refused with the state unchanged raises nothing here: a play with nothing to
    /// play, or a seek with nothing loaded. Neither does a command issued once the player's
    /// disposal has begun, which throws <see cref="ObjectDisposedException"/>.
    /// </para>
    /// <para>
    /// An error does not always stop playback. An item that faults while it plays, or a
    /// later item that cannot be started, is raised here and skipped, and the player
    /// carries on, so a queue of one item that faults while it plays ends in
    /// <see cref="PlaybackState.Ended"/>, not <see cref="PlaybackState.Error"/>, with
    /// <see cref="IMediaPlayer.ItemFailed"/> naming the item. An error that stops playback
    /// is raised as the player enters <see cref="PlaybackState.Error"/>: the first item
    /// failing before the first <see cref="PlayAsync"/>, or more than eight items failing
    /// in a row. See <see cref="IMediaPlayer"/>.
    /// </para>
    /// <para>
    /// A video sink that throws on a frame is raised here too, at most once every five
    /// seconds, the frame is dropped, and the next one is presented. The failures are
    /// counted for the sink, across items, and the one that makes more than eight in a
    /// row fails the item playing, as a fault in its decoding does (#703).
    /// </para>
    /// <para>
    /// <b>Paired with <see cref="IMediaPlayer.ItemFailed"/>.</b> An item failure reaches both,
    /// <c>ItemFailed</c> first, and <see cref="PlaylistItemFailed.Error"/> is this exact
    /// instance rather than a copy. A consumer subscribed to both discards the second sighting
    /// by reference equality; one holding only this interface subscribes here and misses
    /// nothing but the item's identity.
    /// </para>
    /// </remarks>
    IObservable<PlaybackError> ErrorOccurred { get; }

    /// <summary>Returns a snapshot of diagnostics on demand.</summary>
    /// <remarks>
    /// <para>
    /// Named for the ADR-0034 convention that every diagnostics-bearing surface
    /// in FrameFlow follows — sinks, decoders, the demux session and the
    /// controller all spell it <c>GetDiagnostics()</c>. Cheap enough for a UI
    /// timer at ~2 Hz; not a hot-path call.
    /// </para>
    /// <para>
    /// There is no pushed stream of snapshots. Poll this on a timer you own, at
    /// the rate your consumer needs; ADR-0034 leaves the cadence to the caller.
    /// Discrete events that must not be missed between polls have their own
    /// observables: <see cref="StateChanged"/>, <see cref="ErrorOccurred"/> and
    /// <see cref="LoopStalled"/>.
    /// </para>
    /// </remarks>
    PlaybackDiagnosticsSnapshot GetDiagnostics();

    /// <summary>
    /// Whether the underlying audio sink can actually change output gain.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the capability-discovery pattern for the player surface.
    /// A consumer holds an <see cref="IMediaTransport"/>, never the sink, so it
    /// cannot type-test for <see cref="FrameFlow.Media.IVolumeControl"/>
    /// itself. This property asks that question on its behalf: it is
    /// <see langword="true"/> exactly when an audio sink is attached and that
    /// sink implements <see cref="FrameFlow.Media.IVolumeControl"/>.
    /// </para>
    /// <para>
    /// UI should gate on this rather than writing blind. A volume slider bound
    /// to a player where this is <see langword="false"/> should disable
    /// itself; otherwise it looks live and does nothing. See
    /// <c>FrameFlowVolumeControl</c> for the reference treatment.
    /// </para>
    /// <para>
    /// Future capabilities on this surface should follow the same shape:
    /// a <c>Supports…</c> property backed by a type test on the composed
    /// object, not a capability record handed up from below.
    /// </para>
    /// </remarks>
    bool SupportsVolumeControl { get; }

    /// <summary>
    /// Master output gain. <c>0.0</c> is silent, <c>1.0</c> is unity.
    /// </summary>
    /// <remarks>
    /// When <see cref="SupportsVolumeControl"/> is <see langword="false"/>
    /// the setter is a no-op rather than a throw: a consumer that ignores the
    /// capability should not crash over a cosmetic control. The getter still
    /// round-trips whatever was last written, so a UI reading the value back
    /// to render a label or icon shows what the user chose instead of a
    /// value they never set.
    /// </remarks>
    float Volume { get; set; }

    /// <summary>Master mute.</summary>
    /// <remarks>
    /// Same no-op-and-round-trip behaviour as <see cref="Volume"/> when
    /// <see cref="SupportsVolumeControl"/> is <see langword="false"/>. Mute
    /// needs no capability of its own: a sink with no gain stage cannot mute
    /// either, so one flag covers both.
    /// </remarks>
    bool Muted { get; set; }

    /// <summary>Stream of <see cref="Volume"/> changes carrying the new effective gain (#939).</summary>
    /// <remarks>
    /// Fires only when <see cref="Volume"/> actually changes; writes of the current value or
    /// invalid values that throw raise nothing. Like <see cref="StateChanged"/>, this carries
    /// changes only, so read <see cref="Volume"/> when you subscribe. Completes when the player is
    /// disposed.
    /// </remarks>
    IObservable<float> VolumeChanged { get; }

    /// <summary>Stream of <see cref="Muted"/> changes carrying the new effective mute state (#939).</summary>
    /// <remarks>
    /// Fires only when <see cref="Muted"/> actually changes; writes of the current value raise
    /// nothing. Like <see cref="StateChanged"/>, this carries changes only, so read
    /// <see cref="Muted"/> when you subscribe. Completes when the player is disposed.
    /// </remarks>
    IObservable<bool> MutedChanged { get; }

    /// <summary>Active A/B loop range on the current item, or <see langword="null"/> when none is set (#941).</summary>
    LoopRange? LoopRange { get; }

    /// <summary>Stream of <see cref="LoopRange"/> changes (#941).</summary>
    /// <remarks>
    /// Fires only when <see cref="LoopRange"/> changes, and resets to <see langword="null"/> on
    /// item transitions. Completes when the player is disposed.
    /// </remarks>
    IObservable<LoopRange?> LoopRangeChanged { get; }

    /// <summary>
    /// Sets, adjusts, or clears (when both endpoints are <see langword="null"/>) the active A/B loop
    /// range on the current item without reloading the session (#941).
    /// </summary>
    /// <returns>
    /// A failed <see cref="Result"/> with <see cref="ErrorCategory.InvalidOperation"/> when the
    /// range cannot be resolved against the item duration, or when the player is in
    /// <see cref="PlaybackState.Error"/> or disposed.
    /// </returns>
    Task<Result> SetLoopRangeAsync(
        TimeSpan? start,
        TimeSpan? end,
        CancellationToken cancellationToken = default
    );
}

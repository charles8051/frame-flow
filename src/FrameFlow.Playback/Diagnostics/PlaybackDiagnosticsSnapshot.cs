// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;

namespace FrameFlow.Playback.Diagnostics;

/// <summary>
/// Top-level diagnostics snapshot produced by
/// <see cref="IPlaybackController.GetDiagnostics"/> (ADR-0034). Composes the
/// pipeline-level snapshot with controller-owned state (state-machine
/// regions, position, A/V drift) so a single call returns a coherent view
/// of everything observable about the controller.
/// </summary>
/// <param name="State">Current primary playback state.</param>
/// <param name="SeekingState">Current seeking state.</param>
/// <param name="RepeatMode">Current repeat mode.</param>
/// <param name="Position">Position reported by the controller's clock.</param>
/// <param name="Duration">Loaded media duration, or <see cref="TimeSpan.Zero"/>.</param>
/// <param name="MediaInfo">
/// Metadata for the currently loaded media, or <see langword="null"/> when
/// nothing is loaded.
/// </param>
/// <param name="Pipeline">
/// Per-subsystem snapshots composed under the controller's lock so the
/// values are mutually coherent.
/// </param>
/// <param name="AvSyncDrift">
/// Audio-vs-video drift derived from the audio sink's
/// <c>PresentationTime</c> and the video sink's
/// <c>LastPresentedPresentationTime</c>. Positive means video is ahead of
/// audio; negative means video is behind. <see langword="null"/> when
/// either stream hasn't produced timed data yet.
/// </param>
/// <param name="LoopStalled">
/// <see langword="true"/> when a <c>RepeatMode.One</c> loop currently appears
/// stalled — the position has overrun the item duration without a restart
/// (frame delivery stopped while the clock kept advancing). The level-triggered
/// poll counterpart of the edge-triggered <c>IPlaybackController.LoopStalled</c>
/// observable.
/// </param>
/// <param name="LoopOverrun">
/// How long the position has been past the item duration with no restart while
/// <paramref name="LoopStalled"/> is set; <see langword="null"/> otherwise.
/// </param>
/// <param name="SessionGeneration">
/// Which playback session produced this snapshot. Starts at <c>0</c> before anything is
/// loaded and advances on <b>every</b> session boundary — both the creation of a session and
/// the teardown of one — so two snapshots are subtractable exactly when their generations
/// match.
/// <para>
/// Both halves of that matter, and only the first is obvious. A <c>load</c> builds a fresh
/// session, which restarts the demux and decoder counters at zero while the sink counters —
/// owned by the consumer's long-lived sink — keep climbing, so a pair straddling it compares
/// two different sessions on half its fields.
/// </para>
/// <para>
/// A teardown is worse, because it zeroes <i>everything</i>: once the session is gone the
/// controller serves <see cref="PipelineDiagnosticsSnapshot.Empty"/>, so every counter reads
/// <c>0</c>. If the generation were held across that, the pair would compare as subtractable,
/// each counter would look like it went backwards, and
/// <see cref="DiagnosticsInterpreter.Compare"/> — which ignores backwards movement — would
/// report an unremarkable interval. Teardown happens on <c>Unload</c> from every state and on
/// a fatal error from every non-terminal one, which is the path a diagnostics consumer most
/// needs to see.
/// </para>
/// <para>
/// Nothing else in the snapshot reveals either boundary.
/// <see cref="DiagnosticsInterpreter.Compare"/> checks this first and returns a reset rather
/// than a delta.
/// </para>
/// </param>
/// <param name="BufferedRange">
/// Contiguous buffered range derived from demux packet progress relative to
/// <paramref name="Position"/>, or <see langword="null"/> when unknown (#940).
/// </param>
public sealed record PlaybackDiagnosticsSnapshot(
    PlaybackState State,
    SeekState SeekingState,
    RepeatMode RepeatMode,
    TimeSpan Position,
    TimeSpan Duration,
    MediaInfo? MediaInfo,
    PipelineDiagnosticsSnapshot Pipeline,
    TimeSpan? AvSyncDrift,
    bool LoopStalled = false,
    TimeSpan? LoopOverrun = null,
    int SessionGeneration = 0,
    BufferedRange? BufferedRange = null
)
{
    /// <summary>
    /// Duration buffered ahead of <see cref="Position"/>, or <see langword="null"/> when
    /// <see cref="BufferedRange"/> is unknown (#940).
    /// </summary>
    public TimeSpan? BufferedAhead => BufferedRange?.AheadOf(Position);

    /// <summary>
    /// Empty snapshot used when the controller is unloaded.
    /// </summary>
    public static PlaybackDiagnosticsSnapshot Empty { get; } =
        new(
            State: PlaybackState.Unloaded,
            SeekingState: SeekState.NotSeeking,
            RepeatMode: RepeatMode.Off,
            Position: TimeSpan.Zero,
            Duration: TimeSpan.Zero,
            MediaInfo: null,
            Pipeline: PipelineDiagnosticsSnapshot.Empty,
            AvSyncDrift: null
        );
}

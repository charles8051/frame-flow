// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding;
using FrameFlow.Decoding.Diagnostics;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback;

/// <summary>
/// What an item runtime opens and runs its work over: the demux session, the decoders, the decoding
/// pipeline, the select-by-clock pacer, and the graph a run runs on them (ADR-0086, decision 6).
/// <see cref="SubstrateSession"/> decides when each member is called; <see cref="SubstrateMedia"/>
/// makes the native calls, and the tests drive the session over a fake that records them.
/// </summary>
/// <remarks>
/// <para>
/// <b>Passive.</b> It starts no work of its own. The session runs <see cref="RunPumpAsync"/>,
/// <see cref="RunGraphAsync"/> and <see cref="RunRecoveryWalkAsync"/> as a run's work, and calls
/// <see cref="SeekAsync"/>, <see cref="ResetForSeek"/>, <see cref="BeginRun"/> and
/// <see cref="FreeAsync"/> only once no work of any run is pending. Nothing here checks that: the
/// session's core decides it (ADR-0086, decision 2), and the fake checks it in the tests.
/// </para>
/// <para>
/// <b>Threading.</b> A run's work calls its members on its own threads; the session calls the rest
/// one at a time. The diagnostics may be read from any thread.
/// </para>
/// </remarks>
internal interface IItemMedia
{
    /// <summary>
    /// What it holds: the demux session and the pipeline, the decoder of each stream a sink plays,
    /// and the pacer built during <see cref="IItemMediaOpener.OpenAsync"/>. A free takes its resource off.
    /// </summary>
    ItemResources Resources { get; }

    /// <summary>The source's metadata, or null once the demux session is freed.</summary>
    MediaInfo? MediaInfo { get; }

    /// <summary>The source's duration, or zero when it is not known.</summary>
    TimeSpan Duration { get; }

    /// <summary>
    /// Whether the video it plays is moving video, rather than none or an attached picture. A paused
    /// seek shows a frame only of moving video.
    /// </summary>
    bool HasMovingVideo { get; }

    /// <summary>
    /// Whether the opened source says it can be sought. Read once, as the item opens: a run that is
    /// going is given up for a seek only when it is.
    /// </summary>
    bool CanSeek { get; }

    /// <summary>
    /// The time of the last frame of the run begun last that the pacer has handed the sink, or is handing
    /// it, or null when there is none. A still run has none until <see cref="PlayStillRun"/>.
    /// </summary>
    TimeSpan? LastShownFrame { get; }

    /// <summary>
    /// The decoded frames it keeps from still runs that fill them (<see cref="StillRunStart.Fills"/>).
    /// </summary>
    // [[frame-cache-adr/D1]]
    PausedFrameWindow KeptFrames { get; }

    /// <summary>
    /// Completes when the video decoder decodes its first frame, once in its life; null without a
    /// video decoder.
    /// </summary>
    Task? FirstFrameDecoded { get; }

    /// <summary>
    /// The shared device the video decoder decodes on, lent or cached, or null when it created its
    /// own, decodes in software or has none.
    /// </summary>
    HardwareDevice? BoundDevice { get; }

    /// <summary>
    /// Sets the pause gates, and with them the pacer's wait cap and the decode pool's watchdog, to
    /// <paramref name="gates"/>.
    /// </summary>
    void SetGates(ItemGates gates);

    /// <summary>Drops the frames the pacer holds from the run before.</summary>
    void FlushPacer();

    /// <summary>
    /// Readies the next run: builds a fresh graph, or keeps the last one, sets where the run starts
    /// and stops, arms the pacer for it, and has the decoders stamp <paramref name="timeline"/> on
    /// what they decode from here (ADR-0084). Throws, readying nothing it can be blamed for, when
    /// the graph cannot be built.
    /// </summary>
    /// <param name="timeline">The run's timeline, which its frames and buffers carry.</param>
    /// <param name="graph">Whether to build a fresh graph or run the last one again.</param>
    /// <param name="floor">
    /// Where the run starts: nothing presented before it is delivered. For a still run, the audio's
    /// start alone.
    /// </param>
    /// <param name="end">Where the run stops, or null when it plays to the end of the source.</param>
    /// <param name="holdForSettle">Whether the pacer holds the destination frame for a settle.</param>
    /// <param name="still">
    /// The frame a still run selects, or null for a run that plays. In a still run the pacer presents
    /// only what <see cref="RequestStillFrame"/> asks for. One that reads the kept frames
    /// (<see cref="StillRunStart.Kept"/>) has a graph and no pump, and the decoders are left as they are.
    /// </param>
    /// <param name="onAudioBlocks">
    /// Called once at most, on the pump's thread or a decoder's, when the audio keeps the run's next video
    /// frame from being decoded (<see cref="HeldAudioBlock"/>). Behind open gates that passes by itself.
    /// </param>
    void BeginRun(
        TimelineId timeline,
        ItemGraphPolicy graph,
        TimeSpan floor,
        TimeSpan? end,
        bool holdForSettle,
        StillRun? still,
        Action onAudioBlocks
    );

    /// <summary>
    /// Asks the pacer of a still run to present one frame for <paramref name="request"/>.
    /// <paramref name="answer"/> is called once, on the pacer's thread, unless a retirement or the
    /// next run comes first.
    /// </summary>
    void RequestStillFrame(StillFrameRequest request, Action<StillFrameLanding> answer);

    /// <summary>
    /// Has the pacer of a run that plays answer as it presents the run's first frame, or once it knows
    /// that there is none. It changes nothing about what is presented or when. Called while the gates are
    /// shut, before anything of the run can have reached the pacer. <paramref name="answer"/> is called
    /// once, off the session's thread, unless a retirement or the next run comes first.
    /// </summary>
    void RequestFirstFrame(Action<StillFrameLanding> answer);

    /// <summary>Retires the request of either kind the pacer has not answered, if there is one.</summary>
    void RetireStillFrame();

    /// <summary>
    /// Has the current run, a still one that has shown its frame, play: its pacer goes on by the clock
    /// from the frame after, and the video decoder waits for room in its queue, or does not, as in a run
    /// that plays. The gates are shut when it is called.
    /// </summary>
    void PlayStillRun();

    /// <summary>Lets go of every frame in <see cref="KeptFrames"/>, and keeps no more of the current run.</summary>
    // [[frame-cache-adr/D5]]
    void DropKeptFrames();

    /// <summary>
    /// The demux pump: reads the source into the decoders' queues, and at the end of the source
    /// flushes the decoders, on <paramref name="cancellationToken"/>. Throws
    /// <see cref="OperationCanceledException"/> once the run is cancelled.
    /// </summary>
    Task RunPumpAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The graph: decodes and delivers to the sinks, then waits for the pacer and the audio sink to
    /// play out what they were given (#609). Returns only if all of that ran uncancelled.
    /// </summary>
    Task RunGraphAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The lateness-recovery walk, which sets the video decoder's readback and discard level. It
    /// ends only on <paramref name="cancellationToken"/>, or by faulting.
    /// </summary>
    Task RunRecoveryWalkAsync(CancellationToken cancellationToken);

    /// <summary>Seeks the demux session to <paramref name="target"/>.</summary>
    ValueTask SeekAsync(TimeSpan target, CancellationToken cancellationToken);

    /// <summary>Resets the decoders and the pipeline for the seek (ADR-0056).</summary>
    void ResetForSeek();

    /// <summary>The pacer's current run, for pairing a settle with the hold it releases.</summary>
    long PacerRun { get; }

    /// <summary>
    /// Waits for the pacer's run <paramref name="run"/> to admit its destination frame, and returns
    /// that frame's time, or null when it has none or <paramref name="cap"/> passes first.
    /// </summary>
    Task<TimeSpan?> WaitForSeekTargetAsync(long run, TimeSpan cap, CancellationToken cancellationToken);

    /// <summary>Releases the hold the pacer's run <paramref name="run"/> took on its destination frame.</summary>
    void ReleaseSettle(long run);

    /// <summary>Frees <paramref name="resource"/>, one flag, and takes it off <see cref="Resources"/>.</summary>
    ValueTask FreeAsync(ItemResources resource);

    /// <summary>The demux session's and the decoders' diagnostics.</summary>
    DecodedMediaStreamDiagnosticsSnapshot StreamDiagnostics { get; }

    /// <summary>The frames the pacer dropped as late, or zero without one.</summary>
    int VideoFramesDroppedLate { get; }

    /// <summary>How late the pacer presents, or null without one or before anything is presented.</summary>
    TimeSpan? VideoPresentationLag { get; }
}

/// <summary>
/// Per-session callbacks and master-clock selection supplied to <see cref="IItemMediaOpener.OpenAsync"/> (#825).
/// </summary>
internal sealed record ItemOpenContext(
    SessionCallbacks Callbacks,
    Func<bool, IClockSource> SelectMasterClock,
    Action<Exception> OnPacerFaulted,
    Action<CancellationToken>? OnFlushingDecoders,
    Action<long>? OnAudioDrainedForGeneration
);

/// <summary>Opens the <see cref="IItemMedia"/> of an item in one phase (#825).</summary>
internal interface IItemMediaOpener
{
    /// <summary>
    /// Opens <paramref name="source"/>: the demux session, a decoder for each stream a sink plays,
    /// the pipeline, and (when there is a video sink) the pacer against the clock returned by
    /// <see cref="ItemOpenContext.SelectMasterClock"/>. One that fails frees what it allocated,
    /// in reverse order, and throws.
    /// </summary>
    ValueTask<IItemMedia> OpenAsync(
        IMediaSource source,
        ItemOpenContext context,
        CancellationToken cancellationToken
    );
}

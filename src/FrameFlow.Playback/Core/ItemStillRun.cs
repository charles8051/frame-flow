// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Playback.Core;

/// <summary>
/// The still run of a paused item: a run that shows one frame, and stays behind it. It outlives the
/// command that asked for it, and ends when a newer one is taken.
/// </summary>
/// <remarks>
/// Where the run starts, which frame is wanted and where the demuxer is aimed are three values. A
/// walk further back changes the last alone.
/// </remarks>
/// <param name="Target">
/// Where the audio of the run starts. A seek seats the clocks there too. A step does not: it is the time
/// of the frame it counts from.
/// </param>
/// <param name="Bound">The frame wanted.</param>
/// <param name="Walk">Where the walk under way aims, and where the next one would.</param>
// [[frame-step-adr/D1]] [[frame-step-adr/D3]]
internal sealed record ItemStillRun(TimeSpan Target, StillFrameBound Bound, StillFrameWalk Walk)
{
    /// <summary>The number of the delivery asked of the pacer and not yet answered, or null.</summary>
    public long? Delivery { get; init; }

    /// <summary>
    /// The walk began too late, and the next one has not started: its run is being stopped, the
    /// demuxer is seeking, or the run is starting.
    /// </summary>
    public bool GoingBack { get; init; }

    /// <summary>
    /// Its frame has been handed to the sink, so what the run has left is what comes after that frame,
    /// and a play can go on from it.
    /// </summary>
    // [[frame-step-adr/D8]]
    public bool Shown { get; init; }

    /// <summary>
    /// A step started the run, or has asked it for another frame. Its landing moves the clocks to the
    /// frame, it ends when a step finds nothing, and its audio is not kept.
    /// </summary>
    // [[frame-step-adr/D5]] [[frame-step-adr/D9]]
    public bool Stepped { get; init; }

    /// <summary>
    /// The current walk's run releases its audio, so nothing can play on from it with sound.
    /// </summary>
    // [[frame-step-adr/D2]]
    public bool AudioDropped { get; init; }

    /// <summary>
    /// The run was started by a caller that steps, or that waits for its frame, so the frames it decodes are
    /// kept (<see cref="PausedFrameWindow"/>).
    /// </summary>
    // [[frame-cache-adr/D5]]
    public bool Fills { get; init; }

    /// <summary>
    /// Where in the window of kept frames the run began to read, or null for a run that decodes.
    /// </summary>
    // [[frame-cache-adr/D3]]
    public int? Kept { get; init; }

    /// <summary>
    /// How the walk ended without a frame when it did so before its start's outcome came back, as one
    /// over a tiny source can.
    /// </summary>
    public StillFrameOutcome? EndedBeforeStart { get; init; }
}

/// <summary>The action of a still run's walk further back that is under way. No command carries it.</summary>
internal enum ItemWalkAction
{
    /// <summary>None.</summary>
    None,

    /// <summary>The demuxer is seeking.</summary>
    SeekingDemux,

    /// <summary>The walk's run is starting.</summary>
    StartingRun,
}

/// <summary>What makes a run a still one.</summary>
/// <param name="Bound">The frame wanted.</param>
/// <param name="ItemStart">The item's start, or null for one that starts with its source.</param>
/// <param name="FromSourceStart">Whether the demuxer is at the source's start.</param>
internal readonly record struct StillRunStart(StillFrameBound Bound, TimeSpan? ItemStart, bool FromSourceStart)
{
    /// <summary>Whether the frames it decodes are offered to the window of kept ones.</summary>
    // [[frame-cache-adr/D5]]
    public bool Fills { get; init; }

    /// <summary>
    /// The place in the window of the frame wanted, for a run that reads from there to the window's newest
    /// frame and decodes nothing. Null for a run that decodes.
    /// </summary>
    // [[frame-cache-adr/D3]]
    public int? Kept { get; init; }
}

/// <summary>How the request a seek or a step makes for its frame was answered.</summary>
internal enum StillFrameLandingKind
{
    /// <summary>The frame was handed to the sink.</summary>
    Shown,

    /// <summary>There is no frame to show.</summary>
    None,

    /// <summary>A newer command, the caller's cancellation or a dispose took its place.</summary>
    Superseded,

    /// <summary>The seek, the step, the item or the sink failed.</summary>
    Failed,

    /// <summary>A step came while a frame asked for before it had not landed. It did nothing.</summary>
    Busy,

    /// <summary>The step cannot be done, as <see cref="StillFrameLanding.Refusal"/> says. It did nothing.</summary>
    Refused,
}

/// <summary>The one answer a request for a frame gets.</summary>
/// <param name="Kind">Which answer.</param>
/// <param name="Time">The frame's own time, when it was shown.</param>
/// <param name="Error">The failure, when there is one to name.</param>
/// <param name="Refusal">Why a step was refused.</param>
internal readonly record struct StillFrameLanding(
    StillFrameLandingKind Kind,
    TimeSpan Time,
    Exception? Error,
    ItemRefusal Refusal = default
)
{
    public static StillFrameLanding Shown(TimeSpan time) => new(StillFrameLandingKind.Shown, time, null);

    public static StillFrameLanding None { get; } = new(StillFrameLandingKind.None, TimeSpan.Zero, null);

    public static StillFrameLanding Superseded { get; } = new(StillFrameLandingKind.Superseded, TimeSpan.Zero, null);

    public static StillFrameLanding Failed(Exception? error) => new(StillFrameLandingKind.Failed, TimeSpan.Zero, error);

    public static StillFrameLanding Busy { get; } = new(StillFrameLandingKind.Busy, TimeSpan.Zero, null);

    public static StillFrameLanding Refused(ItemRefusal refusal) =>
        new(StillFrameLandingKind.Refused, TimeSpan.Zero, null, refusal);
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Media;

namespace FrameFlow.Playback.Commands;

/// <summary>
/// Marker interface for all commands dispatched through the playback controller's
/// channel-serialized command loop. Each command carries its own completion source
/// so the caller can await the result.
/// </summary>
internal interface IPlayerCommand
{
    /// <summary>Completion source that the command loop signals when processing finishes.</summary>
    TaskCompletionSource<Result> Completion { get; }

    /// <summary>Cancellation token supplied by the caller.</summary>
    CancellationToken CancellationToken { get; }
}

/// <summary>
/// Fires a simple trigger on the primary playback state machine.
/// Used for Play, Pause, Stop, Reset, and Release operations.
/// </summary>
internal sealed record FireTriggerCommand(PlaybackTrigger Trigger) : IPlayerCommand
{
    public TaskCompletionSource<Result> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// Requests a seek to <paramref name="Position"/>.
/// </summary>
/// <param name="Position">Target position in media time.</param>
/// <param name="FrameRequest">
/// The number of the request for its frame, or null when the caller does not wait for it.
/// </param>
internal sealed record SeekCommand(TimeSpan Position, long? FrameRequest = null) : IPlayerCommand
{
    public TaskCompletionSource<Result> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// Requests one frame forward or back of a paused player.
/// </summary>
/// <param name="Direction">Which way.</param>
/// <param name="FrameRequest">The number of the request for the frame.</param>
internal sealed record StepCommand(StepDirection Direction, long FrameRequest) : IPlayerCommand
{
    public TaskCompletionSource<Result> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// Requests loading a media source into the playback pipeline.
/// </summary>
internal sealed record LoadCommand(IMediaSource Source) : IPlayerCommand
{
    public TaskCompletionSource<Result> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// Changes the repeat mode on the orthogonal repeat region.
/// </summary>
internal sealed record SetRepeatCommand(RepeatMode Mode) : IPlayerCommand
{
    public TaskCompletionSource<Result> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// Carries a <see cref="PlaybackTrigger"/> originated internally by the pipeline
/// (e.g. <see cref="PlaybackTrigger.LastFrameRendered"/>,
/// <see cref="PlaybackTrigger.FatalError"/>,
/// <see cref="PlaybackTrigger.BufferReady"/>,
/// <see cref="PlaybackTrigger.BufferUnderrun"/>).
/// </summary>
/// <remarks>
/// Unlike <see cref="FireTriggerCommand"/>, this command bypasses the
/// <c>CanFire</c> validation guard in the dispatch loop because the pipeline
/// knows the trigger is valid at the time it fires. The dispatch loop fires
/// the trigger unconditionally.
/// </remarks>
internal sealed record InternalTriggerCommand(PlaybackTrigger Trigger) : IPlayerCommand
{
    /// <summary>
    /// Optional exception associated with a <see cref="PlaybackTrigger.FatalError"/> trigger.
    /// Ignored for all other triggers.
    /// </summary>
    public Exception? Error { get; init; }

    /// <summary>
    /// The generation of the session that raised the trigger. A trigger from a session the
    /// controller has since disposed is dropped.
    /// </summary>
    public int SessionGeneration { get; init; }

    /// <summary>
    /// The session's run number when it raised the trigger. An end-of-stream from a run a seek
    /// has replaced since is dropped.
    /// </summary>
    public int Run { get; init; }

    public TaskCompletionSource<Result> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// Carries an error a session hit and carried on from, such as a playlist item that
/// failed and was skipped. The dispatch loop raises it on <c>ErrorOccurred</c> without
/// firing a trigger.
/// </summary>
/// <param name="Error">The error to report.</param>
/// <param name="SessionGeneration">
/// The generation of the session that reported it. An error from a session the
/// controller has since disposed is dropped.
/// </param>
internal sealed record RecoverableErrorCommand(
    PlaybackError Error,
    int SessionGeneration,
    PlaylistItem? Item = null,
    PlaylistItemFailure Failure = PlaylistItemFailure.CouldNotStart
)
    : IPlayerCommand
{
    public TaskCompletionSource<Result> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// Carries a loop a session that loops internally reported: it put its current item back at its
/// start after the item played to its end. The dispatch loop raises <c>LoopRestarted</c>.
/// </summary>
/// <param name="LoopCount">The count of consecutive loops of the item, the first being 1.</param>
/// <param name="SessionGeneration">
/// The generation of the session that reported it. A loop from a session the controller has since
/// disposed is dropped.
/// </param>
/// <param name="Item">The item that looped.</param>
/// <param name="Timeline">The timeline the loop presents under.</param>
internal sealed record LoopRestartedCommand(
    int LoopCount,
    int SessionGeneration,
    PlaylistItem? Item,
    TimelineId Timeline
) : IPlayerCommand
{
    public TaskCompletionSource<Result> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// Wakes the dispatch loop after a playlist session has stored a new current item for the
/// controller. The update itself is not carried: the loop applies the latest stored one at
/// the top of every iteration, so an update still lands if this command finds the channel
/// full.
/// </summary>
internal sealed record CurrentItemChangedCommand : IPlayerCommand
{
    public TaskCompletionSource<Result> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>
/// Carries the terminal outcome of an asynchronously launched seek operation back
/// through the playback controller's command channel.
/// </summary>
internal sealed record SeekOutcomeCommand(long OperationId) : IPlayerCommand
{
    /// <summary>
    /// True when the seek observed cooperative cancellation.
    /// </summary>
    public bool WasCanceled { get; init; }

    /// <summary>
    /// Optional exception raised by the background seek runner.
    /// </summary>
    public Exception? Error { get; init; }

    public TaskCompletionSource<Result> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken CancellationToken { get; init; }
}

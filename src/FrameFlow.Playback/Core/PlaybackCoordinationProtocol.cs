// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FrameFlow.Media;

namespace FrameFlow.Playback.Core;

/// <summary>One command held behind an in-flight seek until that seek settles.</summary>
/// <param name="CommandId">Shell-assigned identifier pointing to the queued command instance.</param>
/// <param name="Trigger">The deferred trigger (<see cref="PlaybackTrigger.Pause"/> or <see cref="PlaybackTrigger.Unload"/>).</param>
internal readonly record struct PendingDrainEntry(long CommandId, PlaybackTrigger Trigger);

/// <summary>One transition of the orthogonal seeking region for logging and observables.</summary>
internal readonly record struct SeekTransitionRecord(
    SeekState Source,
    SeekState Destination,
    SeekTrigger Trigger
);

/// <summary>
/// Immutable state of playback coordination beside the primary <see cref="PlaybackProtocol"/>
/// state: seek phase, repeat mode, seek operation IDs, and commands queued behind a seek (#752).
/// </summary>
internal sealed record PlaybackCoordinationState(
    SeekState SeekState,
    RepeatMode RepeatMode,
    long ActiveSeekOperationId,
    long NextSeekOperationId,
    ImmutableArray<PendingDrainEntry> PendingDrain
)
{
    /// <summary>Creates the initial coordination state for <paramref name="initialRepeatMode"/>.</summary>
    public static PlaybackCoordinationState Initial(RepeatMode initialRepeatMode = RepeatMode.Off) =>
        new(
            SeekState: SeekState.NotSeeking,
            RepeatMode: initialRepeatMode,
            ActiveSeekOperationId: 0,
            NextSeekOperationId: 0,
            PendingDrain: []
        );
}

/// <summary>How the dispatch shell routes one user trigger command.</summary>
internal enum UserTriggerRoute
{
    /// <summary>Replay the loaded source from <c>Ended</c> (unload, reload, play).</summary>
    ReplayFromEnded,

    /// <summary>Reserve and start the next item from the session factory's queue.</summary>
    StartFromQueue,

    /// <summary>Reject the command as invalid in the current state.</summary>
    RejectInvalidOperation,

    /// <summary>Hold the command behind the active seek until it settles.</summary>
    QueueBehindSeek,

    /// <summary>Forward the trigger to <see cref="PlaybackProtocol"/>.</summary>
    FirePlaybackTrigger,
}

/// <summary>Decision returned by <see cref="PlaybackCoordinationProtocol.RouteUserTrigger"/>.</summary>
internal readonly record struct UserTriggerDecision(
    PlaybackCoordinationState Next,
    UserTriggerRoute Route,
    bool ShouldCancelActiveSeek = false,
    bool ShouldLogCancel = false,
    long CancelledOperationId = 0
);

/// <summary>How the dispatch shell handles one seek request.</summary>
internal enum SeekRequestOutcome
{
    /// <summary>Reject because no session is active.</summary>
    RejectNoSession,

    /// <summary>Reject because seeking from <c>Ended</c> is not permitted.</summary>
    RejectInvalidFromEnded,

    /// <summary>Advance <see cref="PlaybackProtocol"/> out of <c>Ended</c>, then call <see cref="PlaybackCoordinationProtocol.BeginSeek"/>.</summary>
    RouteEndedThenSeek,

    /// <summary>Emit the seek transitions and launch the seek runner.</summary>
    StartSeek,
}

/// <summary>Decision returned by <see cref="PlaybackCoordinationProtocol.EvaluateSeekRequest"/> or <see cref="PlaybackCoordinationProtocol.BeginSeek"/>.</summary>
internal readonly record struct SeekRequestDecision(
    PlaybackCoordinationState Next,
    SeekRequestOutcome Outcome,
    long OperationId = 0,
    bool CancelPreviousSeek = false,
    SeekTransitionRecord? FirstTransition = null,
    SeekTransitionRecord? SecondTransition = null
);

/// <summary>Classification of a seek runner outcome returned to the dispatch loop.</summary>
internal enum SeekOutcomeKind
{
    /// <summary>Malformed outcome (non-positive ID, or both canceled and faulted); drop.</summary>
    IgnoreMalformed,

    /// <summary>Outcome from a superseded or already-finished seek; drop.</summary>
    IgnoreStale,

    /// <summary>Active seek completed normally.</summary>
    Completed,

    /// <summary>Active seek was canceled.</summary>
    Canceled,

    /// <summary>Active seek faulted.</summary>
    Faulted,
}

/// <summary>Decision returned by <see cref="PlaybackCoordinationProtocol.HandleSeekOutcome"/>.</summary>
internal readonly record struct SeekOutcomeDecision(
    PlaybackCoordinationState Next,
    SeekOutcomeKind Kind,
    ImmutableArray<PendingDrainEntry> DrainedCommands,
    SeekTransitionRecord? SeekTransition = null,
    long StaleActiveOperationId = 0
);

/// <summary>Decision returned by <see cref="PlaybackCoordinationProtocol.SelectRepeatMode"/>.</summary>
internal readonly record struct RepeatModeDecision(
    PlaybackCoordinationState Next,
    bool Changed,
    RepeatMode Source,
    RepeatMode Destination,
    RepeatTrigger Trigger
);

/// <summary>Decision returned by <see cref="PlaybackCoordinationProtocol.PrepareDispose"/>.</summary>
internal readonly record struct DisposeCoordinationDecision(
    PlaybackCoordinationState Next,
    ImmutableArray<PendingDrainEntry> DrainedCommands,
    long CancelledOperationId,
    SeekTransitionRecord? SeekTransition = null
);

/// <summary>
/// Pure coordination protocol for <see cref="PlaybackControllerCore"/> (#752): owns the seeking
/// phase, repeat mode, seek operation supersession, commands held behind an active seek, and the
/// pre-protocol command routes previously split across Stateless machines and imperative helpers.
/// </summary>
internal static class PlaybackCoordinationProtocol
{
    /// <summary>Decides how to route one user-issued <see cref="PlaybackTrigger"/>.</summary>
    public static UserTriggerDecision RouteUserTrigger(
        PlaybackCoordinationState state,
        InternalPlaybackState playbackState,
        PlaybackTrigger trigger,
        long commandId,
        bool hasSession,
        bool hasLoadedSource,
        bool hasQueueStart,
        bool canBeginReplay
    )
    {
        ArgumentNullException.ThrowIfNull(state);

        if (trigger == PlaybackTrigger.Play && playbackState == InternalPlaybackState.Ended)
        {
            if (!hasSession && hasQueueStart)
                return new(state, UserTriggerRoute.StartFromQueue);

            if (!hasSession || !hasLoadedSource || !canBeginReplay)
                return new(state, UserTriggerRoute.RejectInvalidOperation);

            return new(state, UserTriggerRoute.ReplayFromEnded);
        }

        if (trigger == PlaybackTrigger.Play && playbackState == InternalPlaybackState.Idle && hasQueueStart)
            return new(state, UserTriggerRoute.StartFromQueue);

        // A pause of a player that is already paused changes nothing, so the seek under way goes on.
        var requiresSeekDrain =
            trigger == PlaybackTrigger.Unload
            || (trigger == PlaybackTrigger.Pause && playbackState != InternalPlaybackState.Paused);

        if (requiresSeekDrain && state.SeekState == SeekState.SeekInProgress)
        {
            var alreadyPausing =
                trigger == PlaybackTrigger.Pause
                && state.PendingDrain.Any(static entry => entry.Trigger == PlaybackTrigger.Pause);
            var shouldLogCancel = state.ActiveSeekOperationId > 0 && state.PendingDrain.IsEmpty;
            var next = state with
            {
                PendingDrain = state.PendingDrain.Add(new PendingDrainEntry(commandId, trigger)),
            };
            return new(
                next,
                UserTriggerRoute.QueueBehindSeek,
                ShouldCancelActiveSeek: !alreadyPausing,
                ShouldLogCancel: shouldLogCancel,
                CancelledOperationId: state.ActiveSeekOperationId
            );
        }

        return new(state, UserTriggerRoute.FirePlaybackTrigger);
    }

    /// <summary>Validates and routes a seek command before calling <see cref="BeginSeek"/>.</summary>
    public static SeekRequestDecision EvaluateSeekRequest(
        PlaybackCoordinationState state,
        InternalPlaybackState playbackState,
        bool hasSession,
        bool canFireSeekFromEnded,
        bool canSeekFromEnded
    )
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!hasSession)
            return new(state, SeekRequestOutcome.RejectNoSession);

        if (playbackState == InternalPlaybackState.Ended)
        {
            return !canFireSeekFromEnded || !canSeekFromEnded
                ? new(state, SeekRequestOutcome.RejectInvalidFromEnded)
                : new(state, SeekRequestOutcome.RouteEndedThenSeek);
        }

        return BeginSeek(state, hasSession: true);
    }

    /// <summary>
    /// Allocates the next seek operation ID, transitions seeking through
    /// <see cref="SeekState.SeekPending"/> into <see cref="SeekState.SeekInProgress"/>, and reports
    /// whether a previous active seek must be cancelled.
    /// </summary>
    public static SeekRequestDecision BeginSeek(PlaybackCoordinationState state, bool hasSession)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!hasSession)
            return new(state, SeekRequestOutcome.RejectNoSession);

        var operationId = state.NextSeekOperationId + 1;
        var cancelPrevious = state.ActiveSeekOperationId > 0;
        var first = new SeekTransitionRecord(state.SeekState, SeekState.SeekPending, SeekTrigger.SeekRequested);
        var second = new SeekTransitionRecord(SeekState.SeekPending, SeekState.SeekInProgress, SeekTrigger.FlushStarted);
        var next = state with
        {
            SeekState = SeekState.SeekInProgress,
            ActiveSeekOperationId = operationId,
            NextSeekOperationId = operationId,
        };
        return new(next, SeekRequestOutcome.StartSeek, operationId, cancelPrevious, first, second);
    }

    /// <summary>Applies one seek runner outcome, dropping malformed and superseded outcomes.</summary>
    public static SeekOutcomeDecision HandleSeekOutcome(
        PlaybackCoordinationState state,
        long operationId,
        bool wasCanceled,
        bool hasError
    )
    {
        ArgumentNullException.ThrowIfNull(state);

        if (operationId <= 0 || (wasCanceled && hasError))
            return new(state, SeekOutcomeKind.IgnoreMalformed, []);

        if (operationId != state.ActiveSeekOperationId)
        {
            return new(
                state,
                SeekOutcomeKind.IgnoreStale,
                [],
                StaleActiveOperationId: state.ActiveSeekOperationId
            );
        }

        var seekTransition = state.SeekState == SeekState.SeekInProgress
            ? new SeekTransitionRecord(SeekState.SeekInProgress, SeekState.NotSeeking, SeekTrigger.SeekCompleted)
            : (SeekTransitionRecord?)null;

        var drained = state.PendingDrain;
        var next = state with
        {
            SeekState = seekTransition is not null ? SeekState.NotSeeking : state.SeekState,
            ActiveSeekOperationId = 0,
            PendingDrain = [],
        };

        var kind = wasCanceled
            ? SeekOutcomeKind.Canceled
            : hasError
                ? SeekOutcomeKind.Faulted
                : SeekOutcomeKind.Completed;

        return new(next, kind, drained, seekTransition);
    }

    /// <summary>Selects a repeat mode, matching the previous Stateless repeat transition table.</summary>
    public static RepeatModeDecision SelectRepeatMode(PlaybackCoordinationState state, RepeatMode targetMode)
    {
        ArgumentNullException.ThrowIfNull(state);

        var trigger = targetMode switch
        {
            RepeatMode.Off => RepeatTrigger.SelectOff,
            RepeatMode.One => RepeatTrigger.SelectOne,
            RepeatMode.All => RepeatTrigger.SelectAll,
            _ => throw new ArgumentOutOfRangeException(nameof(targetMode), targetMode, null),
        };

        if (state.RepeatMode == targetMode)
            return new(state, Changed: false, state.RepeatMode, state.RepeatMode, trigger);

        var source = state.RepeatMode;
        var next = state with { RepeatMode = targetMode };
        return new(next, Changed: true, source, targetMode, trigger);
    }

    /// <summary>
    /// Normalizes seek state and drains pending commands during disposal, once the dispatch loop
    /// has stopped.
    /// </summary>
    public static DisposeCoordinationDecision PrepareDispose(PlaybackCoordinationState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        var seekTransition = state.SeekState == SeekState.SeekInProgress
            ? new SeekTransitionRecord(SeekState.SeekInProgress, SeekState.NotSeeking, SeekTrigger.SeekCompleted)
            : (SeekTransitionRecord?)null;

        var drained = state.PendingDrain;
        var cancelledOperationId = state.ActiveSeekOperationId;
        var next = state with
        {
            SeekState = seekTransition is not null ? SeekState.NotSeeking : state.SeekState,
            ActiveSeekOperationId = 0,
            PendingDrain = [],
        };

        return new(next, drained, cancelledOperationId, seekTransition);
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Playback.Core;

/// <summary>What <see cref="ClockSelectParkState.EvaluateWait"/> tells the park seam to do.</summary>
internal enum ClockSelectParkWaitAction
{
    /// <summary>The delivery loop is already parked past the requested generation; complete immediately.</summary>
    CompleteImmediately,

    /// <summary>Enqueue the waiter until a subsequent park exceeds its target generation.</summary>
    Enqueue,

    /// <summary>The pacer has been disposed; fail the waiter immediately instead of stranding it.</summary>
    FaultDisposed,
}

/// <summary>
/// Pure coordination state for the delivery loop's park observability seam in
/// <c>ClockSelectVideoSink</c>. Kept separate from <see cref="ClockSelectState"/> so the shell can
/// keep its dedicated park lock independent of the ring lock.
/// </summary>
internal readonly record struct ClockSelectParkState(long Generation, bool IsParked, bool Disposed)
{
    /// <summary>Initial state before the delivery loop has parked or been disposed.</summary>
    public static ClockSelectParkState Initial => default;

    /// <summary>Decides how to handle a caller awaiting a park after <paramref name="afterGeneration"/>.</summary>
    public ClockSelectParkWaitAction EvaluateWait(long afterGeneration, bool waitAlreadyCompleted)
    {
        if (Disposed)
            return ClockSelectParkWaitAction.FaultDisposed;
        if (IsParked && Generation > afterGeneration && !waitAlreadyCompleted)
            return ClockSelectParkWaitAction.CompleteImmediately;
        return ClockSelectParkWaitAction.Enqueue;
    }

    /// <summary>
    /// Records the delivery loop entering a pending wait. Returns the new generation to compare
    /// against waiting callers, or <see langword="null"/> if the pacer is already disposed.
    /// </summary>
    public (ClockSelectParkState Next, long? ReleaseBelowGeneration) EnterPark()
    {
        if (Disposed)
            return (this, null);
        var next = new ClockSelectParkState(Generation + 1, IsParked: true, Disposed: false);
        return (next, next.Generation);
    }

    /// <summary>Records the delivery loop leaving its pending wait.</summary>
    public ClockSelectParkState ExitPark() => this with { IsParked = false };

    /// <summary>Marks the park seam disposed and reports whether pending waiters must be faulted.</summary>
    public (ClockSelectParkState Next, bool FailPendingWaiters) Dispose() =>
        Disposed
            ? (this, false)
            : (new ClockSelectParkState(Generation, IsParked: false, Disposed: true), true);
}

/// <summary>Which branch the delivery loop takes at the top of an iteration.</summary>
internal enum DeliveryTurnKind
{
    /// <summary>Delivery is held pending a post-seek clock reseat.</summary>
    WaitForSettle,

    /// <summary>The current run is a still run.</summary>
    DeliverStill,

    /// <summary>The ring is empty; decide between end-of-content hold and arrival wait.</summary>
    BufferEmpty,

    /// <summary>The ring has a frame; wait until its PTS is due on the master clock.</summary>
    WaitForFrame,
}

/// <summary>What the delivery loop does when the ring is empty.</summary>
internal enum EmptyBufferWaitKind
{
    /// <summary>Input is complete and the final frame is still within its display interval.</summary>
    HoldForFrameEnd,

    /// <summary>More input may still arrive; wait for arrival, optionally timed for starvation.</summary>
    WaitForArrival,
}

/// <summary>Result of a frame wait when deciding whether to select from the ring.</summary>
internal enum FrameWaitOutcomeKind
{
    /// <summary>Skip selection (rechecked, switched to a still run, or disposed).</summary>
    Skip,

    /// <summary>Select from the ring using <see cref="FrameWaitOutcome.SelectNow"/>.</summary>
    Select,
}

/// <summary>Outcome of offering a frame to the ring under the lock.</summary>
internal enum FrameOfferKind
{
    /// <summary>The pacer is disposed; dispose the frame and do not release a ring permit.</summary>
    DisposeOnly,

    /// <summary>The frame fell below the active seek floor; dispose it and release its permit.</summary>
    DropBeforeTarget,

    /// <summary>The frame was admitted into the ring.</summary>
    Admitted,
}

/// <summary>Effects returned by <see cref="ClockSelectProtocol.BeginRun"/>.</summary>
internal readonly record struct BeginRunEffect(
    bool SetSettled,
    bool ArmSeekTargetWaiter,
    bool ResetDrainedSignal
);

/// <summary>Effects returned by <see cref="ClockSelectProtocol.OnFrameOffer"/>.</summary>
internal readonly record struct FrameOfferEffect(
    FrameOfferKind Kind,
    bool FloorSpent,
    int DroppedToLog,
    bool ResetSettled,
    bool SetArrival
);

/// <summary>Effects returned by <see cref="ClockSelectProtocol.BeginFlush"/>.</summary>
internal readonly record struct FlushStartEffect(
    bool Accepted,
    bool DrainBuffer,
    bool ResetArrival,
    bool TriggerRecheck
);

/// <summary>Effects returned by <see cref="ClockSelectProtocol.CompleteFlush"/>.</summary>
internal readonly record struct FlushCompleteEffect(
    bool ReleasePermits,
    bool SignalFlushesDrained
);

/// <summary>Effects returned by <see cref="ClockSelectProtocol.SignalInputComplete"/>.</summary>
internal readonly record struct InputCompleteEffect(
    bool SignalDrained,
    bool AnswerFirstFrameNone,
    bool CompleteSeekTargetNull,
    bool SetArrival
);

/// <summary>Decision returned by <see cref="ClockSelectProtocol.EvaluateDeliveryTurn"/>.</summary>
internal readonly record struct DeliveryTurnDecision(
    DeliveryTurnKind Kind,
    long HeldRunId,
    TimeSpan EarliestPts,
    bool Paused,
    bool SignalDrained,
    bool RaiseFed
);

/// <summary>Decision returned by <see cref="ClockSelectProtocol.EvaluateEmptyBufferWait"/>.</summary>
internal readonly record struct EmptyBufferWaitDecision(
    EmptyBufferWaitKind Kind,
    TimeSpan HoldTarget,
    TimeSpan HoldRemaining,
    bool Paused,
    TimeSpan? StarveAfter
);

/// <summary>Decision returned by <see cref="ClockSelectProtocol.EvaluateFrameWaitOutcome"/>.</summary>
internal readonly record struct FrameWaitOutcome(
    FrameWaitOutcomeKind Kind,
    TimeSpan SelectNow
);

/// <summary>Effects returned by <see cref="ClockSelectProtocol.BeginDispose"/>.</summary>
internal readonly record struct DisposeStartEffect(
    bool Initiated,
    bool CancelShutdown,
    bool FailParkWaiters,
    bool SetSettled,
    bool CompleteSeekTargetNull,
    bool SetArrival
);

/// <summary>Effects returned by <see cref="ClockSelectProtocol.FinishLoopStop"/>.</summary>
internal readonly record struct LoopStopEffect(
    bool DisposeRecheck,
    bool AwaitActiveFlushes
);

/// <summary>
/// Immutable coordination state for <c>ClockSelectVideoSink</c>: lifecycle, flush draining,
/// recheck generation, run boundaries, settle holds, still/first-frame request tracking,
/// end-of-stream drain, and starvation state.
/// </summary>
internal readonly record struct ClockSelectState(
    bool Disposed,
    bool RecheckDisposed,
    long RecheckGeneration,
    int ActiveFlushes,
    bool AwaitingFlushDrain,
    long RunId,
    bool Paused,
    bool Still,
    bool HasStillRequest,
    bool HasFirstFrameWaiter,
    bool NoFrames,
    bool HoldForSettle,
    bool SettleHeld,
    bool HasSeekFloor,
    int DroppedThisSeek,
    bool InputComplete,
    bool Drained,
    TimeSpan LastFrameEndPts,
    TimeSpan? PresentedEndPts,
    TimeSpan? PresentedPts,
    (TimeSpan Pts, TimeSpan Duration)? StillShown,
    TimeSpan LastPresentedDuration,
    PacerStarvation Starvation,
    TimeSpan? StarvationWait
)
{
    /// <summary>The resting state of a newly constructed pacer before its first run.</summary>
    public static ClockSelectState Initial => default;
}

/// <summary>
/// Pure coordination protocol for <c>ClockSelectVideoSink</c>: decides flush, recheck,
/// run-boundary, settle-hold, still/first-frame, drain, starvation, and disposal transitions
/// with zero ambient clocks, IO, locks, or async primitives.
/// </summary>
internal static class ClockSelectProtocol
{
    /// <summary>
    /// The end-of-content hold's cap: the last frame's remaining display interval plus
    /// <paramref name="maxWait"/> as slack.
    /// </summary>
    public static TimeSpan HoldCapFor(TimeSpan remaining, TimeSpan maxWait) =>
        (remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero) + maxWait;

    /// <summary>
    /// Computes presentation lag after a clock read performed outside the lock. Returns
    /// <see langword="null"/> if no frame was presented or if the run changed across the read.
    /// </summary>
    public static TimeSpan? ComputePresentationLag(
        long capturedRunId,
        long currentRunId,
        TimeSpan? presentedEnd,
        TimeSpan clockLatest
    )
    {
        if (presentedEnd is not { } end || capturedRunId != currentRunId)
            return null;
        var lag = clockLatest - end;
        return lag > TimeSpan.Zero ? lag : TimeSpan.Zero;
    }

    /// <summary>Resets per-run coordination state and advances <see cref="ClockSelectState.RunId"/>.</summary>
    public static (ClockSelectState Next, BeginRunEffect Effect) BeginRun(
        ClockSelectState state,
        TimeSpan seekFloor,
        bool holdForSettle,
        bool still
    )
    {
        bool hasFloor = seekFloor > TimeSpan.Zero;
        bool resetDrained = state.Drained;
        var next = state with
        {
            RunId = state.RunId + 1,
            Still = still,
            HasStillRequest = false,
            StillShown = null,
            HasFirstFrameWaiter = false,
            NoFrames = false,
            SettleHeld = false,
            HasSeekFloor = hasFloor,
            DroppedThisSeek = 0,
            HoldForSettle = holdForSettle && hasFloor,
            InputComplete = false,
            Drained = false,
            LastFrameEndPts = TimeSpan.Zero,
            PresentedEndPts = null,
            PresentedPts = null,
        };
        return (next, new BeginRunEffect(SetSettled: true, ArmSeekTargetWaiter: hasFloor, ResetDrainedSignal: resetDrained));
    }

    /// <summary>
    /// Folds the outcome of offering a frame to the ring under the lock.
    /// </summary>
    public static (ClockSelectState Next, FrameOfferEffect Effect) OnFrameOffer(
        ClockSelectState state,
        bool disposeBegun,
        bool bufferHadFloor,
        bool admitted
    )
    {
        if (state.Disposed || disposeBegun)
            return (state, new FrameOfferEffect(FrameOfferKind.DisposeOnly, false, 0, false, false));

        if (!admitted)
        {
            return (
                state with { DroppedThisSeek = state.DroppedThisSeek + 1 },
                new FrameOfferEffect(FrameOfferKind.DropBeforeTarget, false, 0, false, false)
            );
        }

        bool floorSpent = bufferHadFloor;
        bool holdNow = floorSpent && state.HoldForSettle;
        int droppedToLog = floorSpent ? state.DroppedThisSeek : 0;
        var next = state with
        {
            HasSeekFloor = floorSpent ? false : state.HasSeekFloor,
            SettleHeld = holdNow ? true : state.SettleHeld,
            DroppedThisSeek = floorSpent ? 0 : state.DroppedThisSeek,
        };
        return (
            next,
            new FrameOfferEffect(
                FrameOfferKind.Admitted,
                FloorSpent: floorSpent,
                DroppedToLog: droppedToLog,
                ResetSettled: holdNow,
                SetArrival: true
            )
        );
    }

    /// <summary>Begins a flush under the lock, tracking active in-flight frame disposals for teardown.</summary>
    public static (ClockSelectState Next, FlushStartEffect Effect) BeginFlush(
        ClockSelectState state,
        bool disposeBegun,
        int bufferedCount
    )
    {
        if (state.Disposed || disposeBegun)
            return (state, new FlushStartEffect(Accepted: false, DrainBuffer: false, ResetArrival: false, TriggerRecheck: false));

        bool drain = bufferedCount > 0;
        bool triggerRecheck = !state.RecheckDisposed;
        var next = state with
        {
            ActiveFlushes = drain ? state.ActiveFlushes + 1 : state.ActiveFlushes,
            RecheckGeneration = triggerRecheck ? state.RecheckGeneration + 1 : state.RecheckGeneration,
        };
        return (next, new FlushStartEffect(Accepted: true, DrainBuffer: drain, ResetArrival: true, TriggerRecheck: triggerRecheck));
    }

    /// <summary>Completes a flush that drained buffered frames.</summary>
    public static (ClockSelectState Next, FlushCompleteEffect Effect) CompleteFlush(
        ClockSelectState state,
        bool disposeBegun
    )
    {
        int remaining = state.ActiveFlushes > 0 ? state.ActiveFlushes - 1 : 0;
        bool signalDrained = remaining == 0 && state.AwaitingFlushDrain;
        var next = state with
        {
            ActiveFlushes = remaining,
            AwaitingFlushDrain = signalDrained ? false : state.AwaitingFlushDrain,
        };
        return (next, new FlushCompleteEffect(ReleasePermits: !(state.Disposed || disposeBegun), SignalFlushesDrained: signalDrained));
    }

    /// <summary>Suspends wait caps and forgets any reported starvation. Idempotent.</summary>
    public static (ClockSelectState Next, bool TriggerRecheck) Pause(ClockSelectState state)
    {
        if (state.Paused)
            return (state, false);
        bool triggerRecheck = !state.Disposed && !state.RecheckDisposed;
        var next = state with
        {
            Paused = true,
            Starvation = state.Starvation.Forgotten(),
            RecheckGeneration = triggerRecheck ? state.RecheckGeneration + 1 : state.RecheckGeneration,
        };
        return (next, triggerRecheck);
    }

    /// <summary>Re-arms wait caps after <see cref="Pause"/>. Idempotent.</summary>
    public static (ClockSelectState Next, bool TriggerRecheck) Resume(ClockSelectState state)
    {
        if (!state.Paused)
            return (state, false);
        bool triggerRecheck = !state.Disposed && !state.RecheckDisposed;
        var next = state with
        {
            Paused = false,
            RecheckGeneration = triggerRecheck ? state.RecheckGeneration + 1 : state.RecheckGeneration,
        };
        return (next, triggerRecheck);
    }

    /// <summary>Records a still-frame request if the current run is a live still run.</summary>
    public static (ClockSelectState Next, bool Accepted, bool TriggerRecheck) RequestStillFrame(ClockSelectState state)
    {
        if (!state.Still || state.Disposed)
            return (state, false, false);
        bool triggerRecheck = !state.RecheckDisposed;
        var next = state with
        {
            HasStillRequest = true,
            RecheckGeneration = triggerRecheck ? state.RecheckGeneration + 1 : state.RecheckGeneration,
        };
        return (next, true, triggerRecheck);
    }

    /// <summary>Records a first-frame request on a playing run, answering immediately if none can arrive.</summary>
    public static (ClockSelectState Next, bool Accepted, bool AnswerNoneImmediately) RequestFirstFrame(
        ClockSelectState state,
        bool bufferEmpty
    )
    {
        if (state.Still || state.Disposed)
            return (state, false, false);
        var (next, answerNone) = CheckNoFrameComes(state with { HasFirstFrameWaiter = true }, bufferEmpty);
        return (next, true, answerNone);
    }

    /// <summary>Records that the current run's video stream ended without producing frames.</summary>
    public static (ClockSelectState Next, bool AnswerNoneImmediately) SignalNoFrames(
        ClockSelectState state,
        bool bufferEmpty
    ) => CheckNoFrameComes(state with { NoFrames = true }, bufferEmpty);

    /// <summary>Consumes the first-frame waiter if no frame can still arrive for this run.</summary>
    public static (ClockSelectState Next, bool AnswerNone) CheckNoFrameComes(
        ClockSelectState state,
        bool bufferEmpty
    )
    {
        if (!state.HasFirstFrameWaiter
            || state.PresentedEndPts is not null
            || !(state.NoFrames || (state.InputComplete && bufferEmpty)))
        {
            return (state, false);
        }

        return (state with { HasFirstFrameWaiter = false }, true);
    }

    /// <summary>Clears any pending still-frame or first-frame request.</summary>
    public static ClockSelectState RetireStillFrame(ClockSelectState state) =>
        state with { HasStillRequest = false, HasFirstFrameWaiter = false };

    /// <summary>Promotes a still run to a playing run, carrying its last shown frame forward.</summary>
    public static (ClockSelectState Next, bool TriggerRecheck) PlayStillRun(ClockSelectState state)
    {
        if (!state.Still)
            return (state, false);
        bool triggerRecheck = !state.Disposed && !state.RecheckDisposed;
        var next = state with
        {
            Still = false,
            HasStillRequest = false,
            RecheckGeneration = triggerRecheck ? state.RecheckGeneration + 1 : state.RecheckGeneration,
        };
        if (state.StillShown is var (pts, duration))
        {
            next = next with
            {
                PresentedPts = pts,
                PresentedEndPts = pts + duration,
                LastPresentedDuration = duration,
            };
        }
        return (next, triggerRecheck);
    }

    /// <summary>Marks the current run's input complete and evaluates immediate drain and waiter resolution.</summary>
    public static (ClockSelectState Next, InputCompleteEffect Effect) SignalInputComplete(
        ClockSelectState state,
        bool bufferEmpty,
        TimeSpan? clockLatestWhenEmpty
    )
    {
        var next = state with { InputComplete = true };
        bool signalDrained = false;
        if (bufferEmpty && clockLatestWhenEmpty is { } now && now >= next.LastFrameEndPts && !next.Drained)
        {
            next = next with { Drained = true };
            signalDrained = true;
        }

        bool answerNone;
        (next, answerNone) = CheckNoFrameComes(next, bufferEmpty);
        return (
            next,
            new InputCompleteEffect(
                SignalDrained: signalDrained,
                AnswerFirstFrameNone: answerNone,
                CompleteSeekTargetNull: true,
                SetArrival: true
            )
        );
    }

    /// <summary>Releases a post-seek settle hold only if <paramref name="runId"/> matches the current run.</summary>
    public static (ClockSelectState Next, bool SetSettled) ReleaseSeekSettle(ClockSelectState state, long runId)
    {
        if (runId != state.RunId)
            return (state, false);
        return (state with { SettleHeld = false }, true);
    }

    /// <summary>Evaluates the top of a delivery loop turn under the lock.</summary>
    public static (ClockSelectState Next, DeliveryTurnDecision Decision) EvaluateDeliveryTurn(
        ClockSelectState state,
        TimeSpan? earliestPts,
        TimeSpan? clockLatestWhenEmptyAndInputComplete
    )
    {
        var next = state;
        bool signalDrained = false;
        if (earliestPts is null
            && next.InputComplete
            && !next.Drained
            && clockLatestWhenEmptyAndInputComplete is { } now
            && now >= next.LastFrameEndPts)
        {
            next = next with { Drained = true };
            signalDrained = true;
        }

        bool raiseFed = false;
        if (next.Starvation.Starved && (earliestPts is not null || next.InputComplete))
        {
            (var starvation, raiseFed) = next.Starvation.Resolved();
            next = next with { Starvation = starvation };
        }

        DeliveryTurnKind kind = next.SettleHeld
            ? DeliveryTurnKind.WaitForSettle
            : next.Still
                ? DeliveryTurnKind.DeliverStill
                : earliestPts is null
                    ? DeliveryTurnKind.BufferEmpty
                    : DeliveryTurnKind.WaitForFrame;

        return (
            next,
            new DeliveryTurnDecision(
                kind,
                next.RunId,
                earliestPts ?? TimeSpan.Zero,
                next.Paused,
                signalDrained,
                raiseFed
            )
        );
    }

    /// <summary>
    /// Evaluates what to wait for on an empty ring. The shell supplies
    /// <paramref name="clockLatestWhenNeedsHoldCheck"/> only when <c>InputComplete &amp;&amp; !Drained</c>
    /// so it never reads the clock while idle.
    /// </summary>
    public static (ClockSelectState Next, EmptyBufferWaitDecision Decision) EvaluateEmptyBufferWait(
        ClockSelectState state,
        TimeSpan? clockLatestWhenNeedsHoldCheck
    )
    {
        if (state.InputComplete
            && !state.Drained
            && clockLatestWhenNeedsHoldCheck is { } latest
            && latest < state.LastFrameEndPts)
        {
            return (
                state,
                new EmptyBufferWaitDecision(
                    EmptyBufferWaitKind.HoldForFrameEnd,
                    HoldTarget: state.LastFrameEndPts,
                    HoldRemaining: state.LastFrameEndPts - latest,
                    Paused: state.Paused,
                    StarveAfter: null
                )
            );
        }

        TimeSpan? starveAfter = state.Starvation.Times(
            state.Paused,
            state.InputComplete,
            state.PresentedEndPts is not null
        )
            ? PacerStarvation.Threshold(state.LastPresentedDuration)
            : null;
        return (
            state with { StarvationWait = starveAfter },
            new EmptyBufferWaitDecision(
                EmptyBufferWaitKind.WaitForArrival,
                HoldTarget: TimeSpan.Zero,
                HoldRemaining: TimeSpan.Zero,
                Paused: state.Paused,
                StarveAfter: starveAfter
            )
        );
    }

    /// <summary>Completes an end-of-content hold under the lock.</summary>
    public static (ClockSelectState Next, bool SignalDrained) CompleteFrameEndHold(
        ClockSelectState state,
        bool rechecked,
        bool bufferEmpty
    )
    {
        if (rechecked || !bufferEmpty || !state.InputComplete || state.Drained)
            return (state, false);
        return (state with { Drained = true }, true);
    }

    /// <summary>Completes an arrival wait under the lock, checking starvation eligibility atomically.</summary>
    public static (ClockSelectState Next, bool RaiseStarved, bool ResetArrival) CompleteArrivalWait(
        ClockSelectState state,
        bool timedOut,
        bool bufferEmpty
    )
    {
        bool raiseStarved = false;
        var next = state;
        if (timedOut
            && bufferEmpty
            && state.Starvation.Times(state.Paused, state.InputComplete, state.PresentedEndPts is not null))
        {
            (var starvation, raiseStarved) = state.Starvation.TimedOut();
            next = next with { Starvation = starvation };
        }
        return (next, raiseStarved, ResetArrival: bufferEmpty);
    }

    /// <summary>Decides whether to select a frame after a clock wait finishes or cancels.</summary>
    public static FrameWaitOutcome EvaluateFrameWaitOutcome(
        ClockSelectState state,
        TimeSpan earliestPts,
        TimeSpan clockLatest,
        bool rechecked,
        bool capFired
    )
    {
        if (rechecked || state.Still || state.Disposed)
            return new FrameWaitOutcome(FrameWaitOutcomeKind.Skip, TimeSpan.Zero);
        var now = capFired && earliestPts > clockLatest ? earliestPts : clockLatest;
        return new FrameWaitOutcome(FrameWaitOutcomeKind.Select, now);
    }

    /// <summary>Records a frame selected for presentation on a playing run.</summary>
    public static (ClockSelectState Next, bool ConsumeFirstFrameWaiter) RecordFrameSelected(
        ClockSelectState state,
        TimeSpan pts,
        TimeSpan duration
    )
    {
        var end = pts + duration;
        bool consumeFirstFrame = state.HasFirstFrameWaiter;
        var next = state with
        {
            LastFrameEndPts = end > state.LastFrameEndPts ? end : state.LastFrameEndPts,
            PresentedEndPts = end,
            PresentedPts = pts,
            LastPresentedDuration = duration,
            HasFirstFrameWaiter = false,
        };
        return (next, consumeFirstFrame);
    }

    /// <summary>Records a frame selected for presentation on a still run.</summary>
    public static ClockSelectState RecordStillFrameSelected(
        ClockSelectState state,
        TimeSpan pts,
        TimeSpan duration,
        bool answersRequest
    )
    {
        var end = pts + duration;
        return state with
        {
            LastFrameEndPts = end > state.LastFrameEndPts ? end : state.LastFrameEndPts,
            StillShown = (pts, duration),
            HasStillRequest = answersRequest ? false : state.HasStillRequest,
        };
    }

    /// <summary>Clears the active still-frame request after answering that no frame is available.</summary>
    public static ClockSelectState RecordStillRequestAnsweredNone(ClockSelectState state) =>
        state with { HasStillRequest = false };

    /// <summary>Transitions the pacer into the disposed state. Idempotent.</summary>
    public static (ClockSelectState Next, DisposeStartEffect Effect) BeginDispose(ClockSelectState state)
    {
        if (state.Disposed)
            return (state, default);
        var next = state with
        {
            Disposed = true,
            SettleHeld = false,
        };
        return (
            next,
            new DisposeStartEffect(
                Initiated: true,
                CancelShutdown: true,
                FailParkWaiters: true,
                SetSettled: true,
                CompleteSeekTargetNull: true,
                SetArrival: true
            )
        );
    }

    /// <summary>
    /// Marks the recheck token source disposed after the delivery loop stops, and reports whether
    /// teardown must await any in-flight flush disposals.
    /// </summary>
    public static (ClockSelectState Next, LoopStopEffect Effect) FinishLoopStop(ClockSelectState state)
    {
        bool disposeRecheck = !state.RecheckDisposed;
        bool awaitFlushes = state.ActiveFlushes > 0;
        var next = state with
        {
            RecheckDisposed = true,
            AwaitingFlushDrain = awaitFlushes,
        };
        return (next, new LoopStopEffect(disposeRecheck, awaitFlushes));
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Audio.OpenAL;
using FrameFlow.Media;

namespace FrameFlow.Audio.OpenAL.Core;

/// <summary>Explicit lifecycle phase of <see cref="OpenAlAudioSink"/> (#753).</summary>
internal enum OpenAlSinkPhase
{
    /// <summary>No active playback session (before first activation, after cold-open failure, or after deactivate).</summary>
    Inactive,

    /// <summary>Activated and collecting pre-buffer data (or re-priming after underrun/drain/resume-from-stopped).</summary>
    Priming,

    /// <summary>The pre-buffer gate has opened and the source is playing.</summary>
    Playing,

    /// <summary>Paused with a latched playback position; the clock must not move until resume.</summary>
    Paused,

    /// <summary>Draining the tail of the stream at end-of-stream.</summary>
    Draining,

    /// <summary>The shared device was revoked (for example at process exit); no device calls are permitted.</summary>
    DeviceLost,

    /// <summary>Permanently disposed; terminal across all operations.</summary>
    Disposed,
}

/// <summary>What <see cref="OpenAlAudioProtocol.PlanActivate"/> instructs the shell to do.</summary>
internal enum ActivateAction
{
    /// <summary>Sink is disposed; do nothing.</summary>
    None,

    /// <summary>Device handle is already held; reset the source queue, reapply gain, and restart session state.</summary>
    ResetWarmDevice,

    /// <summary>Acquire a new device lease, create the source and buffer pool, then call <see cref="OpenAlAudioProtocol.CompleteColdActivate"/>.</summary>
    AcquireNewDevice,
}

/// <summary>Decision returned by <see cref="OpenAlAudioProtocol.PlanActivate"/>.</summary>
internal readonly record struct ActivatePlan(
    OpenAlSinkState Next,
    ActivateAction Action,
    TimeSpan? SeatedSeekBaseline
);

/// <summary>Decision returned by <see cref="OpenAlAudioProtocol.AcceptPresent"/>.</summary>
internal readonly record struct PresentDecision(
    OpenAlSinkState Next,
    bool Accepted,
    int StagingOffset,
    bool OriginCaptured,
    TimeSpan CapturedOrigin,
    bool ShouldFlush
);

/// <summary>Decision returned by <see cref="OpenAlAudioProtocol.ObserveFlushUnderrun"/>.</summary>
internal readonly record struct FlushUnderrunDecision(
    OpenAlSinkState Next,
    bool Underran,
    bool ShouldForceRecycleAndReset
);

/// <summary>Decision returned by <see cref="OpenAlAudioProtocol.ObserveEndpointLiveness"/>.</summary>
internal readonly record struct EndpointLivenessDecision(
    OpenAlSinkState Next,
    bool JustDisconnected
);

/// <summary>Decision returned by <see cref="OpenAlAudioProtocol.CompleteUpload"/>.</summary>
internal readonly record struct UploadCompleteDecision(
    OpenAlSinkState Next,
    bool ShouldStartPlayback
);

/// <summary>Decision returned by <see cref="OpenAlAudioProtocol.PreparePlaybackTimeRead"/>.</summary>
internal readonly record struct PlaybackTimeReadPlan(
    bool NeedsDeviceRead,
    TimeSpan ImmediatePosition
);

/// <summary>Decision returned by <see cref="OpenAlAudioProtocol.ComputePlaybackTime"/>.</summary>
internal readonly record struct PlaybackTimeOutcome(
    OpenAlSinkState Next,
    TimeSpan Position
);

/// <summary>Decision returned by <see cref="OpenAlAudioProtocol.PlanResume"/>.</summary>
internal readonly record struct ResumePlan(
    OpenAlSinkState NextAfterInvalidate,
    bool Active,
    bool ShouldPlaySource,
    bool ShouldRebase,
    bool RearmPreBufferGate,
    TimeSpan? ResumeAt
);

/// <summary>Decision returned by <see cref="OpenAlAudioProtocol.StepDrain"/>.</summary>
internal readonly record struct DrainStepDecision(
    OpenAlSinkState Next,
    DrainStep Step,
    bool ShouldForceRecycleOnComplete,
    bool ShouldStartSource
);

/// <summary>Decision returned by <see cref="OpenAlAudioProtocol.Deactivate"/>.</summary>
internal readonly record struct DeactivateDecision(
    OpenAlSinkState Next,
    bool ShouldDeactivateDevice
);

/// <summary>Decision returned by <see cref="OpenAlAudioProtocol.DeviceRevoked"/> or <see cref="OpenAlAudioProtocol.Dispose"/>.</summary>
internal readonly record struct ReleaseDecision(
    OpenAlSinkState Next,
    bool ShouldReleaseDevice
);

/// <summary>
/// Single immutable state value composing <see cref="OpenAlSinkPhase"/>,
/// <see cref="AudioClockState"/>, clock anchors, <see cref="BufferQueueState"/>, pause latch,
/// and active <see cref="AudioDrain"/> for <see cref="OpenAlAudioSink"/> (#753).
/// </summary>
internal sealed record OpenAlSinkState(
    OpenAlSinkPhase Phase,
    bool HasDevice,
    bool EndpointDisconnected,
    int SampleRate,
    int Channels,
    AudioClockState Clock,
    AudioClockAnchor ClockAnchor,
    AudioClockRateAnchor RateAnchor,
    BufferQueueState Queue,
    TimeSpan? PausedPosition,
    AudioDrain? ActiveDrain
)
{
    /// <summary>Initial inert sink state before any device activation.</summary>
    public static OpenAlSinkState Initial(int coalesceTargetSamples, int preBufferCount) =>
        new(
            Phase: OpenAlSinkPhase.Inactive,
            HasDevice: false,
            EndpointDisconnected: false,
            SampleRate: 0,
            Channels: 0,
            Clock: AudioClockState.Initial,
            ClockAnchor: AudioClockAnchor.None,
            RateAnchor: AudioClockRateAnchor.None,
            Queue: BufferQueueState.Create(coalesceTargetSamples, preBufferCount),
            PausedPosition: null,
            ActiveDrain: null
        );

    /// <summary>Whether the sink currently holds a usable OpenAL device and may issue AL calls.</summary>
    public bool CanTouchDevice =>
        HasDevice && Phase is not (OpenAlSinkPhase.DeviceLost or OpenAlSinkPhase.Disposed);

    /// <summary>Whether the sink is currently paused.</summary>
    public bool IsPaused => Phase == OpenAlSinkPhase.Paused;

    /// <summary>Whether the sink has been permanently disposed.</summary>
    public bool IsDisposed => Phase == OpenAlSinkPhase.Disposed;

    /// <summary>Whether diagnostics should report the sink as actively playing.</summary>
    public bool IsActiveForDiagnostics => Queue.SourceStarted && Phase != OpenAlSinkPhase.Disposed;
}

/// <summary>
/// Pure phase and transition-ordering protocol for <see cref="OpenAlAudioSink"/> (#753).
/// Owns no IO, no OpenAL handles, no locks, and no wall-clock reads; the shell reads OpenAL,
/// calls these total functions under its state lock, and executes the returned AL actions.
/// </summary>
internal static class OpenAlAudioProtocol
{
    /// <summary>Plans activation: warm reset if a device is already held, cold acquire otherwise, or no-op if disposed.</summary>
    public static ActivatePlan PlanActivate(OpenAlSinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.IsDisposed)
            return new(state, ActivateAction.None, SeatedSeekBaseline: null);

        if (state.HasDevice && state.Phase != OpenAlSinkPhase.DeviceLost)
        {
            var (next, seated) = ResetForActivation(state, hasDevice: true);
            return new(next, ActivateAction.ResetWarmDevice, seated);
        }

        return new(state, ActivateAction.AcquireNewDevice, SeatedSeekBaseline: null);
    }

    /// <summary>Completes a cold activation after the shell acquired a device, source, and buffer pool.</summary>
    public static (OpenAlSinkState Next, TimeSpan? SeatedSeekBaseline) CompleteColdActivate(OpenAlSinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.IsDisposed)
            return (state, null);

        return ResetForActivation(state, hasDevice: true);
    }

    /// <summary>Records a failed cold device open while preserving disposal finality.</summary>
    public static OpenAlSinkState FailColdActivate(OpenAlSinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.IsDisposed)
            return state;

        return state with
        {
            Phase = OpenAlSinkPhase.Inactive,
            HasDevice = false,
            ActiveDrain = null,
            PausedPosition = null,
        };
    }

    /// <summary>Records one incoming PCM block into staging and optionally captures the first-buffer PTS origin.</summary>
    public static PresentDecision AcceptPresent(
        OpenAlSinkState state,
        int sampleRate,
        int channels,
        TimeSpan presentationTime,
        int sampleCount
    )
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.CanTouchDevice)
            return new(state, Accepted: false, StagingOffset: 0, OriginCaptured: false, CapturedOrigin: TimeSpan.Zero, ShouldFlush: false);

        var clock = state.Clock;
        var clockAnchor = state.ClockAnchor;
        var rateAnchor = state.RateAnchor;
        var originCaptured = false;
        var capturedOrigin = TimeSpan.Zero;

        if (!clock.OriginSeated)
        {
            clock = clock.CaptureFirstBufferPts(presentationTime);
            clockAnchor = AudioClockAnchor.None;
            rateAnchor = AudioClockRateAnchor.None;
            originCaptured = true;
            capturedOrigin = clock.BaseSourceTime;
        }

        var stagingOffset = state.Queue.StagingCount;
        var queue = state.Queue.AppendStaging(sampleCount);
        var nextPhase = state.Phase == OpenAlSinkPhase.Inactive ? OpenAlSinkPhase.Priming : state.Phase;

        var next = state with
        {
            Phase = nextPhase,
            SampleRate = sampleRate,
            Channels = channels,
            Clock = clock,
            ClockAnchor = clockAnchor,
            RateAnchor = rateAnchor,
            Queue = queue,
        };

        return new(next, Accepted: true, stagingOffset, originCaptured, capturedOrigin, queue.ShouldFlush);
    }

    /// <summary>Checks for an underrun during a flush attempt before recycling buffers.</summary>
    public static FlushUnderrunDecision ObserveFlushUnderrun(OpenAlSinkState state, AlSourceState sourceState)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.CanTouchDevice || !state.Queue.SourceStarted)
            return new(state, Underran: false, ShouldForceRecycleAndReset: false);

        var outcome = state.Queue.ObserveUnderrun(sourceState);
        if (!outcome.Underran)
            return new(state, Underran: false, ShouldForceRecycleAndReset: false);

        var nextPhase = state.Phase == OpenAlSinkPhase.Playing ? OpenAlSinkPhase.Priming : state.Phase;
        var next = state with
        {
            Phase = nextPhase,
            Queue = outcome.Next,
        };
        return new(next, Underran: true, ShouldForceRecycleAndReset: true);
    }

    /// <summary>Latches the first observed endpoint disconnection for the current activation.</summary>
    public static EndpointLivenessDecision ObserveEndpointLiveness(OpenAlSinkState state, bool isConnected)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.CanTouchDevice || state.EndpointDisconnected || isConnected)
            return new(state, JustDisconnected: false);

        return new(state with { EndpointDisconnected = true }, JustDisconnected: true);
    }

    /// <summary>
    /// Completes a live in-place <c>ALC_SOFT_reopen_device</c> switch on a connected device (#942):
    /// clears <see cref="OpenAlSinkState.EndpointDisconnected"/> while keeping the OpenAL source,
    /// queued buffers, sample offset, and any active drain intact.
    /// </summary>
    public static OpenAlSinkState CompleteInPlaceDeviceSwitch(OpenAlSinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.IsDisposed ? state : state with { EndpointDisconnected = false };
    }

    /// <summary>
    /// Completes an automatic device reopen or rebuild after disconnect or lease replacement (#942):
    /// clears <see cref="OpenAlSinkState.EndpointDisconnected"/>, preserves staged samples by
    /// stopping/re-priming the queue latch without clearing <see cref="BufferQueueState.StagingCount"/>,
    /// rebases the audio clock to <paramref name="preservedPosition"/> at sample offset zero,
    /// invalidates interpolation anchors, clears any active drain (because previously queued tail
    /// buffers on the dead device were lost), and preserves <see cref="OpenAlSinkPhase.Paused"/>
    /// vs re-priming state.
    /// </summary>
    public static OpenAlSinkState CompleteDeviceReopened(
        OpenAlSinkState state,
        TimeSpan preservedPosition,
        bool wasPlaying
    )
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.IsDisposed)
            return state;

        var clock = state.SampleRate > 0
            ? state.Clock.RebaseOnResume(preservedPosition, deviceSampleOffset: 0, state.SampleRate)
            : state.Clock.SeekBaseline(preservedPosition);

        var nextPhase = state.IsPaused
            ? OpenAlSinkPhase.Paused
            : wasPlaying
                ? OpenAlSinkPhase.Priming
                : state.ActiveDrain is not null
                    ? OpenAlSinkPhase.Priming
                    : state.Phase;

        return state with
        {
            Phase = nextPhase,
            HasDevice = true,
            EndpointDisconnected = false,
            Clock = clock,
            ClockAnchor = AudioClockAnchor.None,
            RateAnchor = AudioClockRateAnchor.None,
            Queue = state.Queue.MarkSourceStopped(),
            PausedPosition = state.IsPaused ? preservedPosition : null,
            ActiveDrain = null,
        };
    }

    /// <summary>Decides whether a staging upload may proceed this attempt.</summary>
    public static UploadDecision PlanUpload(OpenAlSinkState state, int freeBufferCount, AlSourceState sourceState)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Queue.PlanUpload(state.CanTouchDevice, freeBufferCount, sourceState);
    }

    /// <summary>Clears staging after uploading a buffer and evaluates the pre-buffer playback-start gate.</summary>
    public static UploadCompleteDecision CompleteUpload(OpenAlSinkState state, int queuedDepth)
    {
        ArgumentNullException.ThrowIfNull(state);

        var cleared = state.Queue.ClearStaging();
        var start = cleared.ObserveQueueDepth(queuedDepth, paused: state.IsPaused);
        var nextPhase = start.ShouldStartPlayback
            ? (state.ActiveDrain is not null ? OpenAlSinkPhase.Draining : OpenAlSinkPhase.Playing)
            : state.Phase;

        var next = state with
        {
            Phase = nextPhase,
            Queue = start.Next,
        };
        return new(next, start.ShouldStartPlayback);
    }

    /// <summary>Enforces the #133 priming guard on buffer recycling.</summary>
    public static bool ShouldRecycleProcessed(OpenAlSinkState state, bool force)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.CanTouchDevice && (force || !state.Queue.Priming);
    }

    /// <summary>Credits processed per-channel samples into the clock state.</summary>
    public static OpenAlSinkState CreditProcessedSamples(OpenAlSinkState state, long additionalSamplesPerChannel)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state with { Clock = state.Clock.WithProcessed(additionalSamplesPerChannel) };
    }

    /// <summary>Decides whether reading playback time must consult OpenAL or can return immediately.</summary>
    public static PlaybackTimeReadPlan PreparePlaybackTimeRead(OpenAlSinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.CanTouchDevice || state.SampleRate <= 0)
            return new(NeedsDeviceRead: false, state.Clock.BaseSourceTime);

        if (state.IsPaused && state.PausedPosition is { } paused)
            return new(NeedsDeviceRead: false, paused);

        return new(NeedsDeviceRead: true, ImmediatePosition: TimeSpan.Zero);
    }

    /// <summary>Computes the rate-limited, interpolated playback position from a live device sample offset.</summary>
    public static PlaybackTimeOutcome ComputePlaybackTime(
        OpenAlSinkState state,
        int sampleOffset,
        TimeSpan sessionElapsed,
        long nowTicks,
        long timestampFrequency,
        bool sessionClockRunning
    )
    {
        ArgumentNullException.ThrowIfNull(state);

        var raw = state.Clock.Position(sampleOffset, state.SampleRate);
        var (rateAnchor, limited) = AudioClockRateLimit.Apply(
            state.RateAnchor,
            raw,
            sessionElapsed,
            AudioClockRateLimit.DefaultSlack
        );
        var (clockAnchor, position) = AudioClockInterpolation.Read(
            state.ClockAnchor,
            limited,
            nowTicks,
            timestampFrequency,
            AudioClockInterpolation.DefaultMaxExtrapolation,
            interpolate: sessionClockRunning && state.Queue.SourceStarted
        );

        var next = state with
        {
            RateAnchor = rateAnchor,
            ClockAnchor = clockAnchor,
        };
        return new(next, position);
    }

    /// <summary>Whether pausing may touch the OpenAL source.</summary>
    public static bool CanPause(OpenAlSinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.CanTouchDevice;
    }

    /// <summary>Latches the paused phase and position (#127).</summary>
    public static OpenAlSinkState CompletePause(OpenAlSinkState state, TimeSpan pausedAt)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.CanTouchDevice)
            return state;

        return state with
        {
            Phase = OpenAlSinkPhase.Paused,
            PausedPosition = pausedAt,
        };
    }

    /// <summary>
    /// Plans a resume: invalidates both clock anchors first, decides whether to resume the source
    /// directly or re-arm the pre-buffer gate, and indicates whether a clock rebase is pending.
    /// </summary>
    public static ResumePlan PlanResume(OpenAlSinkState state, DrainSourceState observedSourceState)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.CanTouchDevice)
        {
            return new(
                state,
                Active: false,
                ShouldPlaySource: false,
                ShouldRebase: false,
                RearmPreBufferGate: false,
                ResumeAt: null
            );
        }

        var invalidated = state with
        {
            ClockAnchor = AudioClockAnchor.None,
            RateAnchor = AudioClockRateAnchor.None,
        };

        var isPausedOnDevice = observedSourceState == DrainSourceState.Paused;
        return new(
            invalidated,
            Active: true,
            ShouldPlaySource: isPausedOnDevice,
            ShouldRebase: state.PausedPosition is not null,
            RearmPreBufferGate: !isPausedOnDevice,
            ResumeAt: state.PausedPosition
        );
    }

    /// <summary>
    /// Completes a resume in the required order: rebase the clock first while the old latch is
    /// intact, then clear <see cref="BufferQueueState.SourceStarted"/> if the pre-buffer gate must
    /// re-arm, clear the pause latch, and invalidate both anchors (#753, #133).
    /// </summary>
    public static OpenAlSinkState CompleteResume(
        OpenAlSinkState state,
        TimeSpan? resumeAt,
        int sampleOffset,
        bool rearmPreBufferGate
    )
    {
        ArgumentNullException.ThrowIfNull(state);

        var clock = resumeAt is { } r && state.SampleRate > 0
            ? state.Clock.RebaseOnResume(r, sampleOffset, state.SampleRate)
            : state.Clock;
        var queue = rearmPreBufferGate ? state.Queue.MarkSourceStopped() : state.Queue;
        var phase = state.ActiveDrain is not null
            ? OpenAlSinkPhase.Draining
            : queue.SourceStarted
                ? OpenAlSinkPhase.Playing
                : OpenAlSinkPhase.Priming;

        return state with
        {
            Phase = phase,
            Clock = clock,
            ClockAnchor = AudioClockAnchor.None,
            RateAnchor = AudioClockRateAnchor.None,
            Queue = queue,
            PausedPosition = null,
        };
    }

    /// <summary>Seeds the clock baseline to <paramref name="position"/> and invalidates both anchors.</summary>
    public static OpenAlSinkState SeekBaseline(OpenAlSinkState state, TimeSpan position)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.IsDisposed)
            return state;

        return state with
        {
            Clock = state.Clock.SeekBaseline(position),
            ClockAnchor = AudioClockAnchor.None,
            RateAnchor = AudioClockRateAnchor.None,
        };
    }

    /// <summary>Starts an end-of-stream drain if the sink currently holds an active device.</summary>
    public static (OpenAlSinkState Next, bool CanDrain) BeginDrain(
        OpenAlSinkState state,
        TimeSpan stallLimit,
        TimeSpan now
    )
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.CanTouchDevice)
            return (state, false);

        var nextPhase = state.IsPaused ? OpenAlSinkPhase.Paused : OpenAlSinkPhase.Draining;
        var next = state with
        {
            Phase = nextPhase,
            ActiveDrain = AudioDrain.Begin(stallLimit, now),
        };
        return (next, true);
    }

    /// <summary>
    /// Evaluates one drain observation. On <see cref="DrainStep.Complete"/> the caller must run any
    /// forced recycle (which credits <see cref="OpenAlSinkState.Clock"/>) and then call
    /// <see cref="FinishDrain"/> so credited samples are never overwritten.
    /// </summary>
    public static DrainStepDecision StepDrain(
        OpenAlSinkState state,
        DrainSourceState rawSourceState,
        int queuedBuffers,
        int sampleOffset,
        TimeSpan now
    )
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.CanTouchDevice || state.ActiveDrain is not { } drain)
            return new(state, DrainStep.Complete, ShouldForceRecycleOnComplete: false, ShouldStartSource: false);

        var effectiveState = state.IsPaused ? DrainSourceState.Paused : rawSourceState;
        var observation = new DrainObservation(
            Staged: state.Queue.StagingCount > 0,
            QueuedBuffers: queuedBuffers,
            State: effectiveState,
            PlayedSamples: state.Clock.ProcessedSamplesPerChannel + sampleOffset,
            Now: now
        );
        var outcome = drain.Observe(observation);

        switch (outcome.Step)
        {
            case DrainStep.Complete:
                return new(
                    state with { ActiveDrain = outcome.Next },
                    DrainStep.Complete,
                    ShouldForceRecycleOnComplete: state.Queue.SourceStarted,
                    ShouldStartSource: false
                );

            case DrainStep.StartSource:
                return new(
                    state with
                    {
                        ActiveDrain = outcome.Next,
                        Queue = state.Queue.MarkSourceStarted(),
                    },
                    DrainStep.StartSource,
                    ShouldForceRecycleOnComplete: false,
                    ShouldStartSource: true
                );

            case DrainStep.Stalled:
                return new(
                    state with
                    {
                        ActiveDrain = null,
                        Phase = RestorePhaseAfterDrain(state),
                    },
                    DrainStep.Stalled,
                    ShouldForceRecycleOnComplete: false,
                    ShouldStartSource: false
                );

            default:
                return new(
                    state with { ActiveDrain = outcome.Next },
                    DrainStep.Wait,
                    ShouldForceRecycleOnComplete: false,
                    ShouldStartSource: false
                );
        }
    }

    /// <summary>
    /// Finalizes a completed drain after any forced recycle has credited samples into
    /// <see cref="OpenAlSinkState.Clock"/>.
    /// </summary>
    public static OpenAlSinkState FinishDrain(OpenAlSinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.CanTouchDevice)
            return state;

        return state with
        {
            ActiveDrain = null,
            Queue = state.Queue.MarkSourceStopped(),
            Phase = state.IsPaused ? OpenAlSinkPhase.Paused : OpenAlSinkPhase.Priming,
        };
    }

    /// <summary>Clears an active drain when exiting early (for example on caller cancellation).</summary>
    public static OpenAlSinkState CancelDrain(OpenAlSinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.ActiveDrain is null)
            return state;

        return state with
        {
            ActiveDrain = null,
            Phase = RestorePhaseAfterDrain(state),
        };
    }

    /// <summary>Transitions the sink back to <see cref="OpenAlSinkPhase.Inactive"/> while keeping the warm device handle.</summary>
    public static DeactivateDecision Deactivate(OpenAlSinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.CanTouchDevice)
            return new(state, ShouldDeactivateDevice: false);

        var next = state with
        {
            Phase = OpenAlSinkPhase.Inactive,
            SampleRate = 0,
            Channels = 0,
            Queue = state.Queue.MarkSourceStopped().ClearStaging(),
            Clock = state.Clock.OnDeactivate(),
            ClockAnchor = AudioClockAnchor.None,
            RateAnchor = AudioClockRateAnchor.None,
            PausedPosition = null,
            ActiveDrain = null,
        };
        return new(next, ShouldDeactivateDevice: true);
    }

    /// <summary>Records device revocation (for example at process exit) while leaving the sink undisposed.</summary>
    public static ReleaseDecision DeviceRevoked(OpenAlSinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.CanTouchDevice)
            return new(state, ShouldReleaseDevice: false);

        var next = state with
        {
            Phase = OpenAlSinkPhase.DeviceLost,
            HasDevice = false,
            Queue = state.Queue.MarkSourceStopped().ClearStaging(),
            ClockAnchor = AudioClockAnchor.None,
            RateAnchor = AudioClockRateAnchor.None,
            PausedPosition = null,
            ActiveDrain = null,
        };
        return new(next, ShouldReleaseDevice: true);
    }

    /// <summary>Transitions permanently to <see cref="OpenAlSinkPhase.Disposed"/>.</summary>
    public static ReleaseDecision Dispose(OpenAlSinkState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.IsDisposed)
            return new(state, ShouldReleaseDevice: false);

        var shouldRelease = state.HasDevice;
        var next = state with
        {
            Phase = OpenAlSinkPhase.Disposed,
            HasDevice = false,
            Queue = state.Queue.MarkSourceStopped().ClearStaging(),
            ClockAnchor = AudioClockAnchor.None,
            RateAnchor = AudioClockRateAnchor.None,
            PausedPosition = null,
            ActiveDrain = null,
        };
        return new(next, ShouldReleaseDevice: shouldRelease);
    }

    private static (OpenAlSinkState Next, TimeSpan? SeatedSeekBaseline) ResetForActivation(
        OpenAlSinkState state,
        bool hasDevice
    )
    {
        var seated = state.Clock.PendingSeekBaseline;
        var next = state with
        {
            Phase = OpenAlSinkPhase.Priming,
            HasDevice = hasDevice,
            EndpointDisconnected = false,
            SampleRate = 0,
            Channels = 0,
            Queue = state.Queue.ResetForActivation(),
            Clock = state.Clock.SeatOnActivate(),
            ClockAnchor = AudioClockAnchor.None,
            RateAnchor = AudioClockRateAnchor.None,
            PausedPosition = null,
            ActiveDrain = null,
        };
        return (next, seated);
    }

    private static OpenAlSinkPhase RestorePhaseAfterDrain(OpenAlSinkState state) =>
        state.IsPaused
            ? OpenAlSinkPhase.Paused
            : state.Queue.SourceStarted
                ? OpenAlSinkPhase.Playing
                : OpenAlSinkPhase.Priming;
}

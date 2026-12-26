// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Media.Core;

namespace FrameFlow.Avalonia.Windows.Core;

/// <summary>What to do with the cached GPU converter for an incoming frame (ADR-0064).</summary>
internal enum ConverterAction
{
    /// <summary>Reuse the cached converter as-is.</summary>
    Reuse = 0,

    /// <summary>Device-loss (TDR / DEVICE_REMOVED) was observed - drop and rebuild it.</summary>
    RebuildForDeviceLoss = 1,

    /// <summary>
    /// The incoming frame's decode device differs from the one the converter is bound to - a
    /// warm-sink player swap. Rebinds its decode bridge in place when supported, or rebuilds
    /// when not (D3D12).
    /// </summary>
    RebindDecodeDevice = 2,

    /// <summary>
    /// The incoming frame's dimensions differ from the cached converter's and the converter
    /// cannot be resized. Takes priority over a device change.
    /// </summary>
    RebuildForResolutionChange = 3,

    /// <summary>
    /// The incoming frame's sample format differs from the one the converter was built for (#559).
    /// </summary>
    RebuildForFormatChange = 4,

    /// <summary>
    /// The incoming frame's dimensions differ from the cached converter's, in the same sample
    /// format, and the converter can resize in place.
    /// </summary>
    ResizeInPlace = 5,
}

/// <summary>Why the cached GPU converter is being dropped and rebuilt (ADR-0064).</summary>
internal enum GpuConverterDropReason
{
    /// <summary>Device-loss (TDR / DEVICE_REMOVED) was observed on it.</summary>
    DeviceLost,

    /// <summary>A warm-sink swap whose in-place decode-bridge rebind failed on this GPU.</summary>
    DeviceChangeRebindFailed,

    /// <summary>An incoming frame's dimensions differ and the converter could not resize.</summary>
    ResolutionChange,

    /// <summary>Frames switched between D3D11VA and D3D12VA.</summary>
    BackendChange,

    /// <summary>A D3D11VA frame's sample format differs from the one the converter was built for (#559).</summary>
    FormatChange,

    /// <summary>A D3D12VA frame came from another device.</summary>
    DecodeDeviceChange,

    /// <summary>The output the super-resolution decision wants has settled on another one (#560).</summary>
    OutputChange,

    /// <summary><c>DriverSuperResolution</c> changed (#560).</summary>
    SuperResolutionToggled,
}

/// <summary>Which GPU converter backend is currently active in the presenter.</summary>
internal enum ActiveGpuBackend
{
    None = 0,
    D3D11 = 1,
    D3D12 = 2,
}

/// <summary>Which producer fills the shared keyed-mutex ring for a frame.</summary>
internal enum PresentSource
{
    Cpu,
    D3D11,
    D3D12,
}

/// <summary>Whether teardown disposes producers directly off-thread or defers them to the reaper.</summary>
internal enum TeardownDrainAction
{
    DisposeOffThread,
    DeferToReaper,
}

/// <summary>How teardown surfaces faults captured across conversion wait and producer disposal (#804).</summary>
internal enum TeardownFaultKind
{
    None,
    ConversionOnly,
    DisposeOnly,
    Aggregate,
}

/// <summary>Outcome of a completed thread-pool conversion handed back to the UI thread.</summary>
internal enum ConvertCompletionOutcome
{
    /// <summary>Superseded or cancelled by teardown; dispose the frame only.</summary>
    Stale,

    /// <summary>Drawn into the ring; keep as last presented and hand off to the compositor.</summary>
    KeepAndHandOff,

    /// <summary>Conversion threw; log warning and dispose the frame.</summary>
    WarnAndDispose,

    /// <summary>Conversion returned false (e.g. device loss); dispose the frame.</summary>
    DisposeOnly,
}

/// <summary>Decision returned when a queued layout redraw runs.</summary>
internal enum RedrawKind
{
    NoOp,
    DeferUntilConvertDone,
    PresentLastFrame,
}

/// <summary>The ring a view of the current layout wants for a frame (#767).</summary>
/// <param name="Source">The part of the frame the view shows, in coded pixels.</param>
/// <param name="Wanted">The ring's size for it, or null when nothing shows.</param>
/// <param name="Cap">The largest ring for it: its coded size.</param>
internal readonly record struct RingPlan(SourceRect Source, RingSize? Wanted, RingSize Cap)
{
    /// <summary>The ring to build at once, with no hysteresis: as wanted, or the cap when nothing shows.</summary>
    public RingSize Immediate => Wanted ?? Cap;
}

/// <summary>Cached converter metadata inspected for D3D11/D3D12 pre-step decisions.</summary>
internal readonly record struct CachedConverterMetadata(
    bool HasCached,
    nint Device,
    bool DeviceLost,
    int Width,
    int Height,
    PixelFormat? Format,
    bool Resizable
);

/// <summary>Incoming D3D11VA frame parameters inspected by <see cref="CompositionInteropDriver.DecideD3D11PreStep"/>.</summary>
internal readonly record struct D3D11FrameSpec(
    nint Device,
    int Width,
    int Height,
    PixelFormat Format
);

/// <summary>Incoming D3D12VA frame parameters inspected by <see cref="CompositionInteropDriver.DecideD3D12PreStep"/>.</summary>
internal readonly record struct D3D12FrameSpec(
    nint Device,
    int Width,
    int Height
);

/// <summary>Decision returned by <see cref="CompositionInteropDriver.DecideD3D11PreStep"/>.</summary>
internal readonly record struct D3D11PreStepDecision(
    bool DropBackendFirst,
    ConverterAction Action,
    bool DropForSuperResolutionToggle
);

/// <summary>Decision returned by <see cref="CompositionInteropDriver.DecideD3D12PreStep"/>.</summary>
internal readonly record struct D3D12PreStepDecision(
    bool DropBackendFirst,
    ConverterAction Action,
    bool DropForDecodeDeviceChange
);

/// <summary>Decision returned by <see cref="CompositionInteropDriver.OnDropGpuConverter"/>.</summary>
internal readonly record struct DropGpuConverterDecision(
    bool HoldsDecoderFrames,
    bool ReleaseSuperResolutionLease
);

/// <summary>Decision returned by <see cref="CompositionInteropDriver.OnResizeGpuConverter"/>.</summary>
internal readonly record struct ResizeConverterDecision(
    GpuConverterDropReason? FallbackDropReason,
    bool RecordResizeMetric,
    bool RetireOldRing,
    bool UpdateLayout
);

/// <summary>Decision returned by <see cref="CompositionInteropDriver.OnRingFit"/>.</summary>
internal readonly record struct RingFitDecision(
    RingSize? ResizeTo,
    SourceRect? NewSource,
    bool UpdateLayout
);

/// <summary>Decision returned by <see cref="CompositionInteropDriver.CompleteConvert"/>.</summary>
internal readonly record struct ConvertCompletionDecision(
    ConvertCompletionOutcome Outcome,
    bool TriggerRedraw,
    bool SchedulePresentIfPending
);

/// <summary>Decision returned by <see cref="CompositionInteropDriver.OnStopPresenting"/>.</summary>
internal readonly record struct StopPresentingDecision(
    bool HadInFlightConvert,
    bool GateD3D12NextAttachment,
    bool ReleaseSuperResolutionLease
);

/// <summary>Decision returned by <see cref="CompositionInteropDriver.EvaluateTeardownDrain"/>.</summary>
internal readonly record struct TeardownDrainDecision(
    TeardownDrainAction Action,
    bool RecordCompleted,
    bool RecordDeferred,
    TeardownFaultKind FaultKind
);

/// <summary>
/// Immutable non-COM choreography state for <c>CompositionInteropVideoView</c>: active converter
/// backend, present ring cursor/size, super-resolution settle/status, ring-resize hysteresis,
/// conversion-in-flight tracking, redraw coalescing, frame geometry, and one-shot log latches.
/// </summary>
internal readonly record struct CompositionInteropState(
    PresentState Present,
    ActiveGpuBackend Backend,
    bool HasCpuUploader,
    bool DriverSuperResolution,
    bool SuperResolutionToggled,
    bool SuperResolutionFailed,
    SuperResolutionStatus SuperResolutionStatus,
    OutputSettle OutputSettle,
    nint VendorDevice,
    uint VendorId,
    RingSettle RingSettle,
    SampleAspectRatio VideoShape,
    VideoRotation VideoRotation,
    long NextConvertId,
    long ActiveConvertId,
    bool RedrawPosted,
    bool RedrawAfterConvert,
    bool Redrawing,
    bool LoggedGpuLive,
    bool LoggedD3D12Live,
    bool LoggedCpuLive,
    bool WarnedUnpresentable,
    bool WarnedPresentFailure
)
{
    /// <summary>Initial state for a ring of <paramref name="ringSize"/> buffers.</summary>
    public static CompositionInteropState Initial(int ringSize) =>
        new(
            Present: PresentState.Initial(ringSize),
            Backend: ActiveGpuBackend.None,
            HasCpuUploader: false,
            DriverSuperResolution: false,
            SuperResolutionToggled: false,
            SuperResolutionFailed: false,
            SuperResolutionStatus: SuperResolutionStatus.Off,
            OutputSettle: default,
            VendorDevice: nint.Zero,
            VendorId: 0,
            RingSettle: default,
            VideoShape: SampleAspectRatio.Square,
            VideoRotation: VideoRotation.None,
            NextConvertId: 0,
            ActiveConvertId: 0,
            RedrawPosted: false,
            RedrawAfterConvert: false,
            Redrawing: false,
            LoggedGpuLive: false,
            LoggedD3D12Live: false,
            LoggedCpuLive: false,
            WarnedUnpresentable: false,
            WarnedPresentFailure: false
        );
}

/// <summary>
/// Pure choreography driver for <c>CompositionInteropVideoView</c>: converter selection,
/// resize/rebuild/retire transitions, ring-settle hysteresis, conversion-in-flight gating,
/// redraw coalescing, and teardown decisions with zero COM, GPU, clock, or IO dependencies.
/// </summary>
internal static class CompositionInteropDriver
{
    /// <summary>
    /// Pure decision for how to handle the cached zero-copy converter for an incoming frame
    /// (ADR-0064). Priority is device-loss, then resolution change, then format change, then
    /// same-size decode-device change.
    /// </summary>
    public static ConverterAction EvaluateConverterAction(
        bool hasCached,
        nint cachedDevice,
        bool cachedDeviceLost,
        nint frameDevice,
        int cachedWidth,
        int cachedHeight,
        int frameWidth,
        int frameHeight,
        PixelFormat? cachedFormat = null,
        PixelFormat? frameFormat = null,
        bool cachedResizable = false
    )
    {
        if (!hasCached)
            return ConverterAction.Reuse;
        if (cachedDeviceLost)
            return ConverterAction.RebuildForDeviceLoss;

        bool formatChanged = cachedFormat is { } built && frameFormat is { } arriving && built != arriving;
        if (frameWidth != cachedWidth || frameHeight != cachedHeight)
        {
            return cachedResizable && !formatChanged
                ? ConverterAction.ResizeInPlace
                : ConverterAction.RebuildForResolutionChange;
        }
        if (formatChanged)
            return ConverterAction.RebuildForFormatChange;
        if (frameDevice != nint.Zero && cachedDevice != frameDevice)
            return ConverterAction.RebindDecodeDevice;
        return ConverterAction.Reuse;
    }

    /// <summary>Why a converter that could not be resized is dropped.</summary>
    public static GpuConverterDropReason ResizeFallbackReason(bool converterDeviceLost) =>
        converterDeviceLost ? GpuConverterDropReason.DeviceLost : GpuConverterDropReason.ResolutionChange;

    /// <summary>
    /// The ring a <paramref name="boundsWidth"/> x <paramref name="boundsHeight"/> view placing by
    /// <paramref name="mode"/> on a display scaled by <paramref name="scaling"/> wants for a
    /// <paramref name="frameWidth"/> x <paramref name="frameHeight"/> frame (#767). Pure.
    /// </summary>
    public static RingPlan PlanRing(
        VideoPlacementMode mode,
        double boundsWidth,
        double boundsHeight,
        double scaling,
        int frameWidth,
        int frameHeight,
        SampleAspectRatio sampleAspectRatio,
        VideoRotation rotation
    )
    {
        var visible = VideoPlacement.Of(mode, boundsWidth, boundsHeight, frameWidth, frameHeight, sampleAspectRatio, rotation)
            .Visible(boundsWidth, boundsHeight, frameWidth, frameHeight);
        var source = visible.IsEmpty
            ? SourceRect.Whole(frameWidth, frameHeight)
            : new SourceRect(visible.SourceX, visible.SourceY, visible.SourceWidth, visible.SourceHeight);
        var cap = ViewSizedRingPolicy.Cap(source, frameWidth, frameHeight);
        var (drawWidth, drawHeight) = visible.PhysicalSize(scaling);
        return new RingPlan(source, ViewSizedRingPolicy.Wanted(drawWidth, drawHeight, cap), cap);
    }

    /// <summary>Applies a <c>DriverSuperResolution</c> property change.</summary>
    public static (CompositionInteropState Next, bool Changed, SuperResolutionStatus? StatusToWrite)
        SetDriverSuperResolution(CompositionInteropState state, bool enabled)
    {
        if (state.DriverSuperResolution == enabled)
            return (state, false, null);

        var next = state with
        {
            DriverSuperResolution = enabled,
            SuperResolutionToggled = true,
            SuperResolutionStatus = enabled ? state.SuperResolutionStatus : SuperResolutionStatus.Off,
        };
        return (next, true, enabled ? null : SuperResolutionStatus.Off);
    }

    /// <summary>Records a newly queried PCI vendor ID for <paramref name="device"/>.</summary>
    public static CompositionInteropState RecordAdapterVendor(
        CompositionInteropState state,
        nint device,
        uint vendorId
    )
    {
        if (device == nint.Zero)
            return state with { VendorId = vendorId };

        bool resetFailed = state.VendorDevice != nint.Zero && state.VendorDevice != device;
        return state with
        {
            VendorDevice = device,
            VendorId = vendorId,
            SuperResolutionFailed = resetFailed ? false : state.SuperResolutionFailed,
        };
    }

    /// <summary>Decides the D3D11 converter pre-step before ensuring the output mode.</summary>
    public static (CompositionInteropState Next, D3D11PreStepDecision Decision) DecideD3D11PreStep(
        CompositionInteropState state,
        in D3D11FrameSpec frame,
        in CachedConverterMetadata cached
    )
    {
        bool dropBackendFirst = state.Backend == ActiveGpuBackend.D3D12;
        var action = EvaluateConverterAction(
            cached.HasCached,
            cached.Device,
            cached.DeviceLost,
            frame.Device,
            cached.Width,
            cached.Height,
            frame.Width,
            frame.Height,
            cached.Format,
            frame.Format,
            cached.Resizable && !state.DriverSuperResolution
        );

        bool dropForToggle = false;
        var next = state;
        if (state.SuperResolutionToggled)
        {
            dropForToggle = true;
            next = next with
            {
                SuperResolutionToggled = false,
                SuperResolutionFailed = false,
            };
        }

        return (next, new D3D11PreStepDecision(dropBackendFirst, action, dropForToggle));
    }

    /// <summary>Folds the super-resolution policy and output settle timer for one D3D11 frame.</summary>
    public static (
        CompositionInteropState Next,
        PresenterOutput WantedOutput,
        SuperResolutionStatus DecidedStatus,
        bool DropForOutputChange
    ) AdvanceSuperResolutionOutput(
        CompositionInteropState state,
        in SuperResolutionInputs inputs,
        PresenterOutput? applied,
        long nowTicks,
        long settleTicks
    )
    {
        var (wanted, decided) = SuperResolutionPolicy.Decide(in inputs);
        var (settle, apply) = (state.OutputSettle with { Applied = applied })
            .Advance(wanted, nowTicks, settleTicks);
        return (state with { OutputSettle = settle }, wanted, decided, apply);
    }

    /// <summary>Updates the latched failure flag and published super-resolution status after ensuring a converter.</summary>
    public static (CompositionInteropState Next, SuperResolutionStatus Status) RecordSuperResolutionBuildStatus(
        CompositionInteropState state,
        bool converterSuperResolution,
        bool converterSuperResolutionFailed,
        SuperResolutionStatus decidedStatus
    )
    {
        bool failed = state.SuperResolutionFailed || converterSuperResolutionFailed;
        bool scaling = converterSuperResolution && !converterSuperResolutionFailed;
        var status = scaling
            ? SuperResolutionStatus.Requested
            : decidedStatus == SuperResolutionStatus.Requested
                ? state.SuperResolutionStatus
                : decidedStatus;
        var next = state with
        {
            SuperResolutionFailed = failed,
            SuperResolutionStatus = status,
        };
        return (next, status);
    }

    /// <summary>Marks driver super resolution as unsupported for D3D12/CPU frames.</summary>
    public static (CompositionInteropState Next, SuperResolutionStatus? StatusToWrite) ReportUnsupportedFrames(
        CompositionInteropState state
    )
    {
        if (!state.DriverSuperResolution)
            return (state, null);
        return (
            state with { SuperResolutionStatus = SuperResolutionStatus.UnsupportedFrames },
            SuperResolutionStatus.UnsupportedFrames
        );
    }

    /// <summary>Decides the D3D12 converter pre-step for an incoming D3D12VA frame.</summary>
    public static D3D12PreStepDecision DecideD3D12PreStep(
        CompositionInteropState state,
        in D3D12FrameSpec frame,
        in CachedConverterMetadata cached
    )
    {
        bool dropBackendFirst = state.Backend == ActiveGpuBackend.D3D11;
        var action = EvaluateConverterAction(
            cached.HasCached,
            cached.Device,
            cached.DeviceLost,
            frame.Device,
            cached.Width,
            cached.Height,
            frame.Width,
            frame.Height,
            cachedFormat: null,
            frameFormat: null,
            cachedResizable: true
        );
        return new D3D12PreStepDecision(
            dropBackendFirst,
            action,
            DropForDecodeDeviceChange: action == ConverterAction.RebindDecodeDevice
        );
    }

    /// <summary>Records a GPU converter (D3D11 or D3D12) being dropped and clears ring cursor/source state.</summary>
    public static (CompositionInteropState Next, DropGpuConverterDecision Decision) OnDropGpuConverter(
        CompositionInteropState state
    )
    {
        bool holdsDecoderFrames = state.Backend == ActiveGpuBackend.D3D12;
        var next = state with
        {
            Backend = ActiveGpuBackend.None,
            Present = state.Present.WithActiveSource(null).WithNextBuffer(0),
            RingSettle = default,
        };
        return (next, new DropGpuConverterDecision(holdsDecoderFrames, ReleaseSuperResolutionLease: true));
    }

    /// <summary>Records the CPU uploader being dropped and clears ring cursor/source state.</summary>
    public static CompositionInteropState OnDropCpuUploader(CompositionInteropState state) =>
        state with
        {
            HasCpuUploader = false,
            Present = state.Present.WithActiveSource(null).WithNextBuffer(0),
        };

    /// <summary>Records a converter resize attempt (both D3D11 where a ring is always retired and D3D12 where it may be null).</summary>
    public static (CompositionInteropState Next, ResizeConverterDecision Decision) OnResizeGpuConverter(
        CompositionInteropState state,
        bool succeeded,
        bool hasRetiredRing,
        bool deviceLost
    )
    {
        var next = state with { RingSettle = default };
        if (!succeeded)
        {
            return (
                next,
                new ResizeConverterDecision(
                    FallbackDropReason: ResizeFallbackReason(deviceLost),
                    RecordResizeMetric: false,
                    RetireOldRing: false,
                    UpdateLayout: false
                )
            );
        }

        if (hasRetiredRing)
            next = next with { Present = next.Present.WithActiveSource(null).WithNextBuffer(0) };

        return (
            next,
            new ResizeConverterDecision(
                FallbackDropReason: null,
                RecordResizeMetric: true,
                RetireOldRing: hasRetiredRing,
                UpdateLayout: true
            )
        );
    }

    /// <summary>Records a freshly built GPU converter backend.</summary>
    public static CompositionInteropState OnBuiltGpuConverter(
        CompositionInteropState state,
        ActiveGpuBackend backend
    ) => state with { Backend = backend, RingSettle = default };

    /// <summary>Records a lazily built CPU uploader.</summary>
    public static CompositionInteropState OnBuiltCpuUploader(CompositionInteropState state) =>
        state with { HasCpuUploader = true };

    /// <summary>Folds view-sized ring hysteresis and source-rect updates for one frame.</summary>
    public static (CompositionInteropState Next, RingFitDecision Decision) OnRingFit(
        CompositionInteropState state,
        bool ringFollowsView,
        RingSize currentRing,
        SourceRect currentSource,
        in RingPlan plan,
        long nowTicks,
        long shrinkHoldTicks
    )
    {
        var next = state;
        RingSize? resizeTo = null;
        if (ringFollowsView)
        {
            var (settle, resize) = state.RingSettle.Advance(currentRing, plan.Wanted, plan.Cap, nowTicks, shrinkHoldTicks);
            next = next with { RingSettle = settle };
            resizeTo = resize;
        }

        SourceRect? newSource = plan.Source != currentSource ? plan.Source : null;
        return (next, new RingFitDecision(resizeTo, newSource, UpdateLayout: resizeTo is not null || newSource is not null));
    }

    /// <summary>Resets ring cursor/source state after a view-driven ring resize retires the old ring.</summary>
    public static CompositionInteropState OnViewRingResized(CompositionInteropState state) =>
        state with { Present = state.Present.WithActiveSource(null).WithNextBuffer(0) };

    /// <summary>Updates stored frame aspect ratio and rotation, returning whether layout must update.</summary>
    public static (CompositionInteropState Next, bool UpdateLayout) UpdateFrameGeometry(
        CompositionInteropState state,
        SampleAspectRatio shape,
        VideoRotation rotation
    )
    {
        if (state.VideoShape == shape && state.VideoRotation == rotation)
            return (state, false);
        return (state with { VideoShape = shape, VideoRotation = rotation }, true);
    }

    /// <summary>Folds <see cref="PresentPlanner.Advance"/> into the driver state.</summary>
    public static (CompositionInteropState Next, PresentPlan Plan) AdvancePresentRing(
        CompositionInteropState state,
        PresentSource source,
        int width,
        int height,
        Func<int, bool> slotFree
    )
    {
        var plan = PresentPlanner.Advance(
            state.Present,
            new FrameDescriptor(source != PresentSource.Cpu, width, height),
            slotFree
        );
        return (state with { Present = plan.NextState }, plan);
    }

    /// <summary>Whether <c>PresentPending</c> should dequeue and present a frame now.</summary>
    public static bool TryBeginPresentPending(
        CompositionInteropState state,
        bool presenting,
        bool interopReady
    ) => presenting && interopReady && state.ActiveConvertId == 0;

    /// <summary>Starts tracking an in-flight conversion with a fresh monotonic ID.</summary>
    public static (CompositionInteropState Next, long ConvertId) BeginConvert(CompositionInteropState state)
    {
        long id = state.NextConvertId + 1;
        return (state with { NextConvertId = id, ActiveConvertId = id }, id);
    }

    /// <summary>Completes a conversion on the UI thread, ignoring stale IDs after teardown.</summary>
    public static (CompositionInteropState Next, ConvertCompletionDecision Decision) CompleteConvert(
        CompositionInteropState state,
        long convertId,
        bool hasError,
        bool filled
    )
    {
        if (convertId != state.ActiveConvertId)
        {
            return (
                state,
                new ConvertCompletionDecision(
                    ConvertCompletionOutcome.Stale,
                    TriggerRedraw: false,
                    SchedulePresentIfPending: false
                )
            );
        }

        bool triggerRedraw = state.RedrawAfterConvert;
        var next = state with
        {
            ActiveConvertId = 0,
            RedrawAfterConvert = false,
        };
        var outcome = hasError
            ? ConvertCompletionOutcome.WarnAndDispose
            : filled
                ? ConvertCompletionOutcome.KeepAndHandOff
                : ConvertCompletionOutcome.DisposeOnly;
        return (
            next,
            new ConvertCompletionDecision(outcome, triggerRedraw, SchedulePresentIfPending: true)
        );
    }

    /// <summary>Requests posting a layout redraw if one is not already queued and a GPU converter holds a frame.</summary>
    public static (CompositionInteropState Next, bool ShouldPost) RequestRedraw(
        CompositionInteropState state,
        bool hasLastPresented
    )
    {
        if (state.RedrawPosted || state.Backend == ActiveGpuBackend.None || !hasLastPresented)
            return (state, false);
        return (state with { RedrawPosted = true }, true);
    }

    /// <summary>Clears the redraw-posted latch when dispatcher posting fails.</summary>
    public static CompositionInteropState ClearRedrawPosted(CompositionInteropState state) =>
        state with { RedrawPosted = false };

    /// <summary>Marks whether the current present is a layout redraw of the last presented frame.</summary>
    public static CompositionInteropState SetRedrawing(CompositionInteropState state, bool redrawing) =>
        state with { Redrawing = redrawing };

    /// <summary>Evaluates a posted layout redraw on the UI thread.</summary>
    public static (CompositionInteropState Next, RedrawKind Kind) BeginRedraw(
        CompositionInteropState state,
        bool presenting,
        bool interopReady,
        bool sinkHasPending,
        bool hasRingConverter,
        bool lastPresentedIsGpu,
        bool ringFollowsView,
        RingSize currentRing,
        SourceRect currentSource,
        in RingPlan plan
    )
    {
        var next = state with { RedrawPosted = false };
        if (next.ActiveConvertId != 0)
            return (next with { RedrawAfterConvert = true }, RedrawKind.DeferUntilConvertDone);
        if (!presenting || !interopReady || sinkHasPending || !hasRingConverter || !lastPresentedIsGpu)
            return (next, RedrawKind.NoOp);

        bool tooSmall = ringFollowsView
            && plan.Wanted is { } wanted
            && (wanted.Width > currentRing.Width || wanted.Height > currentRing.Height);
        if (!tooSmall && plan.Source == currentSource)
            return (next, RedrawKind.NoOp);

        return (next, RedrawKind.PresentLastFrame);
    }

    /// <summary>Resets all per-attachment transient state when <c>StopPresenting</c> takes ownership of producers.</summary>
    public static (CompositionInteropState Next, StopPresentingDecision Decision) OnStopPresenting(
        CompositionInteropState state
    )
    {
        bool hadConvert = state.ActiveConvertId != 0;
        bool gateD3D12 = state.Backend == ActiveGpuBackend.D3D12;
        var next = state with
        {
            ActiveConvertId = 0,
            RedrawAfterConvert = false,
            Backend = ActiveGpuBackend.None,
            HasCpuUploader = false,
            Present = state.Present.WithActiveSource(null).WithNextBuffer(0),
            OutputSettle = default,
            RingSettle = default,
        };
        return (next, new StopPresentingDecision(hadConvert, gateD3D12, ReleaseSuperResolutionLease: true));
    }

    /// <summary>Decides teardown drain action, metrics, and combined fault reporting (#804).</summary>
    public static TeardownDrainDecision EvaluateTeardownDrain(
        bool drainedBeforeTimeout,
        bool hasConversionFault,
        bool hasDisposeFault
    )
    {
        var faultKind = (hasConversionFault, hasDisposeFault) switch
        {
            (true, true) => TeardownFaultKind.Aggregate,
            (false, true) => TeardownFaultKind.DisposeOnly,
            (true, false) => TeardownFaultKind.ConversionOnly,
            _ => TeardownFaultKind.None,
        };
        return new TeardownDrainDecision(
            Action: drainedBeforeTimeout ? TeardownDrainAction.DisposeOffThread : TeardownDrainAction.DeferToReaper,
            RecordCompleted: drainedBeforeTimeout && !hasDisposeFault,
            RecordDeferred: !drainedBeforeTimeout,
            FaultKind: faultKind
        );
    }

    /// <summary>Whether a committed present should raise <c>FramePresented</c> on the sink.</summary>
    public static bool ShouldRaiseFramePresented(long capturedBinding, long currentBinding, bool presenting) =>
        capturedBinding == currentBinding && presenting;

    /// <summary>Claims the one-shot "path live" log flag for <paramref name="source"/>.</summary>
    public static (CompositionInteropState Next, bool ShouldLog) RecordPathLive(
        CompositionInteropState state,
        PresentSource source
    ) => source switch
    {
        PresentSource.D3D11 when !state.LoggedGpuLive => (state with { LoggedGpuLive = true }, true),
        PresentSource.D3D12 when !state.LoggedD3D12Live => (state with { LoggedD3D12Live = true }, true),
        PresentSource.Cpu when !state.LoggedCpuLive => (state with { LoggedCpuLive = true }, true),
        _ => (state, false),
    };

    /// <summary>Claims the one-shot unpresentable frame warning latch.</summary>
    public static (CompositionInteropState Next, bool ShouldWarn) TryClaimUnpresentableWarning(
        CompositionInteropState state
    ) => state.WarnedUnpresentable ? (state, false) : (state with { WarnedUnpresentable = true }, true);

    /// <summary>Claims the one-shot present failure warning latch.</summary>
    public static (CompositionInteropState Next, bool ShouldWarn) TryClaimPresentFailureWarning(
        CompositionInteropState state
    ) => state.WarnedPresentFailure ? (state, false) : (state with { WarnedPresentFailure = true }, true);
}

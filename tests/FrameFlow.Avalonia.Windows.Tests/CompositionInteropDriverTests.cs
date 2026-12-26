// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Avalonia.Windows.Core;
using FrameFlow.Media;

namespace FrameFlow.Avalonia.Windows.Tests;

/// <summary>
/// Pure unit tests and exhaustive state-space walk for <see cref="CompositionInteropDriver"/>.
/// </summary>
public sealed class CompositionInteropDriverTests
{
    private const nint DevA = 0x1000;
    private const nint DevB = 0x2000;

    private readonly record struct CanonicalKey(
        ActiveGpuBackend Backend,
        bool HasCpuUploader,
        bool DriverSuperResolution,
        bool SuperResolutionToggled,
        bool SuperResolutionFailed,
        bool HasActiveConvert,
        bool RedrawPosted,
        bool RedrawAfterConvert,
        bool Redrawing,
        bool? ActiveIsGpu,
        int NextBuffer
    );

    private static CanonicalKey KeyOf(CompositionInteropState s) =>
        new(
            s.Backend,
            s.HasCpuUploader,
            s.DriverSuperResolution,
            s.SuperResolutionToggled,
            s.SuperResolutionFailed,
            s.ActiveConvertId != 0,
            s.RedrawPosted,
            s.RedrawAfterConvert,
            s.Redrawing,
            s.Present.ActiveIsGpu,
            s.Present.NextBuffer
        );

    [Fact]
    public void ExhaustiveWalk_OnStopPresentingAlwaysResetsTransientState()
    {
        var visited = new HashSet<CanonicalKey>();
        var queue = new Queue<CompositionInteropState>();
        var initial = CompositionInteropState.Initial(ringSize: 3);
        visited.Add(KeyOf(initial));
        queue.Enqueue(initial);

        var whole = SourceRect.Whole(1920, 1080);
        var plan = new RingPlan(whole, new RingSize(640, 360), new RingSize(1920, 1080));

        while (queue.Count > 0 && visited.Count < 10_000)
        {
            var s = queue.Dequeue();

            // From every reachable state, OnStopPresenting must leave a clean resting state.
            var (stopped, stopDecision) = CompositionInteropDriver.OnStopPresenting(s);
            Assert.Equal(0L, stopped.ActiveConvertId);
            Assert.False(stopped.RedrawAfterConvert);
            Assert.Equal(ActiveGpuBackend.None, stopped.Backend);
            Assert.False(stopped.HasCpuUploader);
            Assert.Null(stopped.Present.ActiveIsGpu);
            Assert.Equal(0, stopped.Present.NextBuffer);
            Assert.Equal(default, stopped.OutputSettle);
            Assert.Equal(default, stopped.RingSettle);
            Assert.Equal(s.ActiveConvertId != 0, stopDecision.HadInFlightConvert);
            Assert.Equal(s.Backend == ActiveGpuBackend.D3D12, stopDecision.GateD3D12NextAttachment);
            Assert.True(stopDecision.ReleaseSuperResolutionLease);

            foreach (var next in Expand(s, plan))
            {
                if (visited.Add(KeyOf(next)))
                    queue.Enqueue(next);
            }
        }

        Assert.True(visited.Count > 100, $"Expected rich reachable state space, got {visited.Count}.");
    }

    private static IEnumerable<CompositionInteropState> Expand(CompositionInteropState s, RingPlan plan)
    {
        yield return CompositionInteropDriver.SetDriverSuperResolution(s, !s.DriverSuperResolution).Next;
        yield return CompositionInteropDriver.OnBuiltGpuConverter(s, ActiveGpuBackend.D3D11);
        yield return CompositionInteropDriver.OnBuiltGpuConverter(s, ActiveGpuBackend.D3D12);
        yield return CompositionInteropDriver.OnBuiltCpuUploader(s);
        yield return CompositionInteropDriver.OnDropGpuConverter(s).Next;
        yield return CompositionInteropDriver.OnDropCpuUploader(s);
        yield return CompositionInteropDriver.OnResizeGpuConverter(s, succeeded: true, hasRetiredRing: false, deviceLost: false).Next;
        yield return CompositionInteropDriver.OnResizeGpuConverter(s, succeeded: true, hasRetiredRing: true, deviceLost: false).Next;
        yield return CompositionInteropDriver.OnResizeGpuConverter(s, succeeded: false, hasRetiredRing: false, deviceLost: true).Next;
        yield return CompositionInteropDriver.OnViewRingResized(s);
        yield return CompositionInteropDriver.AdvancePresentRing(s, PresentSource.D3D11, 1920, 1080, _ => true).Next;
        yield return CompositionInteropDriver.AdvancePresentRing(s, PresentSource.Cpu, 1920, 1080, _ => true).Next;
        yield return CompositionInteropDriver.BeginConvert(s).Next;
        if (s.ActiveConvertId != 0)
            yield return CompositionInteropDriver.CompleteConvert(s, s.ActiveConvertId, hasError: false, filled: true).Next;
        yield return CompositionInteropDriver.RequestRedraw(s, hasLastPresented: true).Next;
        yield return CompositionInteropDriver.BeginRedraw(
            s, presenting: true, interopReady: true, sinkHasPending: false, hasRingConverter: true,
            lastPresentedIsGpu: true, ringFollowsView: true, new RingSize(320, 180), SourceRect.Whole(1920, 1080), in plan).Next;
        yield return CompositionInteropDriver.OnStopPresenting(s).Next;
    }

    [Theory]
    [InlineData(true, false, false, TeardownDrainAction.DisposeOffThread, true, false, TeardownFaultKind.None)]
    [InlineData(true, true, false, TeardownDrainAction.DisposeOffThread, true, false, TeardownFaultKind.ConversionOnly)]
    [InlineData(true, false, true, TeardownDrainAction.DisposeOffThread, false, false, TeardownFaultKind.DisposeOnly)]
    [InlineData(true, true, true, TeardownDrainAction.DisposeOffThread, false, false, TeardownFaultKind.Aggregate)]
    [InlineData(false, false, false, TeardownDrainAction.DeferToReaper, false, true, TeardownFaultKind.None)]
    [InlineData(false, true, false, TeardownDrainAction.DeferToReaper, false, true, TeardownFaultKind.ConversionOnly)]
    [InlineData(false, false, true, TeardownDrainAction.DeferToReaper, false, true, TeardownFaultKind.DisposeOnly)]
    [InlineData(false, true, true, TeardownDrainAction.DeferToReaper, false, true, TeardownFaultKind.Aggregate)]
    public void EvaluateTeardownDrain_CoversAllEightCombinations(
        bool drained,
        bool convFault,
        bool dispFault,
        object expectedAction,
        bool expectedCompleted,
        bool expectedDeferred,
        object expectedFaultKind
    )
    {
        var decision = CompositionInteropDriver.EvaluateTeardownDrain(drained, convFault, dispFault);
        Assert.Equal((TeardownDrainAction)expectedAction, decision.Action);
        Assert.Equal(expectedCompleted, decision.RecordCompleted);
        Assert.Equal(expectedDeferred, decision.RecordDeferred);
        Assert.Equal((TeardownFaultKind)expectedFaultKind, decision.FaultKind);
    }

    [Fact]
    public void StaleConversionCompletion_AfterStopPresenting_IsIgnored()
    {
        var s = CompositionInteropState.Initial(ringSize: 3);
        (s, var id1) = CompositionInteropDriver.BeginConvert(s);
        Assert.False(CompositionInteropDriver.TryBeginPresentPending(s, presenting: true, interopReady: true));

        (s, var stop) = CompositionInteropDriver.OnStopPresenting(s);
        Assert.True(stop.HadInFlightConvert);
        Assert.True(CompositionInteropDriver.TryBeginPresentPending(s, presenting: true, interopReady: true));

        (s, var stale) = CompositionInteropDriver.CompleteConvert(s, id1, hasError: false, filled: true);
        Assert.Equal(ConvertCompletionOutcome.Stale, stale.Outcome);
        Assert.False(stale.SchedulePresentIfPending);
        Assert.False(stale.TriggerRedraw);
        Assert.Equal(0L, s.ActiveConvertId);
    }

    [Fact]
    public void DeferredRedraw_FiresWhenActiveConversionCompletes()
    {
        var s = CompositionInteropDriver.OnBuiltGpuConverter(CompositionInteropState.Initial(3), ActiveGpuBackend.D3D11);
        (s, var id) = CompositionInteropDriver.BeginConvert(s);

        var plan = new RingPlan(SourceRect.Whole(1920, 1080), new RingSize(1280, 720), new RingSize(1920, 1080));
        (s, var redrawKind) = CompositionInteropDriver.BeginRedraw(
            s, presenting: true, interopReady: true, sinkHasPending: false, hasRingConverter: true,
            lastPresentedIsGpu: true, ringFollowsView: true, new RingSize(640, 360), SourceRect.Whole(1920, 1080), in plan);
        Assert.Equal(RedrawKind.DeferUntilConvertDone, redrawKind);
        Assert.True(s.RedrawAfterConvert);

        (s, var done) = CompositionInteropDriver.CompleteConvert(s, id, hasError: false, filled: true);
        Assert.Equal(ConvertCompletionOutcome.KeepAndHandOff, done.Outcome);
        Assert.True(done.TriggerRedraw);
        Assert.True(done.SchedulePresentIfPending);
        Assert.False(s.RedrawAfterConvert);
    }

    [Fact]
    public void BackendSwitch_And_SuperResolutionToggle_And_AdapterVendor_BehaveAsDesigned()
    {
        var s = CompositionInteropDriver.OnBuiltGpuConverter(CompositionInteropState.Initial(3), ActiveGpuBackend.D3D12);
        (s, var toggled, var statusToWrite) = CompositionInteropDriver.SetDriverSuperResolution(s, true);
        Assert.True(toggled);
        Assert.Null(statusToWrite);

        var d11Spec = new D3D11FrameSpec(DevA, 1920, 1080, PixelFormat.Nv12);
        var cached = new CachedConverterMetadata(false, 0, false, 0, 0, null, false);
        (s, var pre) = CompositionInteropDriver.DecideD3D11PreStep(s, in d11Spec, in cached);
        Assert.True(pre.DropBackendFirst);
        Assert.True(pre.DropForSuperResolutionToggle);

        (s, var drop) = CompositionInteropDriver.OnDropGpuConverter(s);
        Assert.True(drop.HoldsDecoderFrames);
        Assert.True(drop.ReleaseSuperResolutionLease);
        Assert.Equal(ActiveGpuBackend.None, s.Backend);

        s = CompositionInteropDriver.RecordAdapterVendor(s, DevA, 0x10DE);
        s = s with { SuperResolutionFailed = true };
        s = CompositionInteropDriver.RecordAdapterVendor(s, DevA, 0x10DE);
        Assert.True(s.SuperResolutionFailed);
        s = CompositionInteropDriver.RecordAdapterVendor(s, DevB, 0x10DE);
        Assert.False(s.SuperResolutionFailed);
    }

    [Fact]
    public void D3D12Resize_HandlesNullAndNonNullRetiredRing()
    {
        var s = CompositionInteropDriver.OnBuiltGpuConverter(CompositionInteropState.Initial(3), ActiveGpuBackend.D3D12);
        s = s with { Present = s.Present.WithActiveSource(true).WithNextBuffer(2) };

        var (sameRing, d1) = CompositionInteropDriver.OnResizeGpuConverter(s, succeeded: true, hasRetiredRing: false, deviceLost: false);
        Assert.Null(d1.FallbackDropReason);
        Assert.True(d1.RecordResizeMetric);
        Assert.False(d1.RetireOldRing);
        Assert.Equal(2, sameRing.Present.NextBuffer);
        Assert.True(sameRing.Present.ActiveIsGpu);

        var (newRing, d2) = CompositionInteropDriver.OnResizeGpuConverter(s, succeeded: true, hasRetiredRing: true, deviceLost: false);
        Assert.True(d2.RetireOldRing);
        Assert.Equal(0, newRing.Present.NextBuffer);
        Assert.Null(newRing.Present.ActiveIsGpu);

        var (_, d3) = CompositionInteropDriver.OnResizeGpuConverter(s, succeeded: false, hasRetiredRing: false, deviceLost: true);
        Assert.Equal(GpuConverterDropReason.DeviceLost, d3.FallbackDropReason);
        var (_, d4) = CompositionInteropDriver.OnResizeGpuConverter(s, succeeded: false, hasRetiredRing: false, deviceLost: false);
        Assert.Equal(GpuConverterDropReason.ResolutionChange, d4.FallbackDropReason);
    }

    [Fact]
    public void OneShotLogLatches_And_ShouldRaiseFramePresented_Hold()
    {
        var s = CompositionInteropState.Initial(3);
        (s, var first) = CompositionInteropDriver.RecordPathLive(s, PresentSource.D3D11);
        (s, var second) = CompositionInteropDriver.RecordPathLive(s, PresentSource.D3D11);
        Assert.True(first);
        Assert.False(second);

        (s, var w1) = CompositionInteropDriver.TryClaimUnpresentableWarning(s);
        (s, var w2) = CompositionInteropDriver.TryClaimUnpresentableWarning(s);
        Assert.True(w1);
        Assert.False(w2);

        (s, var p1) = CompositionInteropDriver.TryClaimPresentFailureWarning(s);
        (s, var p2) = CompositionInteropDriver.TryClaimPresentFailureWarning(s);
        Assert.True(p1);
        Assert.False(p2);

        Assert.True(CompositionInteropDriver.ShouldRaiseFramePresented(5, 5, presenting: true));
        Assert.False(CompositionInteropDriver.ShouldRaiseFramePresented(4, 5, presenting: true));
        Assert.False(CompositionInteropDriver.ShouldRaiseFramePresented(5, 5, presenting: false));
    }
}

using FrameFlow.Avalonia.Core;
using FrameFlow.Media;

namespace FrameFlow.Avalonia.Tests;

public sealed class SurfaceLifecycleShellTests
{
    [Fact]
    public void Apply_RunsAllStepsInSurfaceWorkOrder()
    {
        var steps = new List<string>();
        var transition = new SurfaceTransition(
            SurfaceLifecycle.Initial with { Phase = SurfacePhase.Live, Target = SurfaceTarget.Borrowed, Binding = 2 },
            SurfaceWork.TakeOffScreen
                | SurfaceWork.PublishState
                | SurfaceWork.Unbind
                | SurfaceWork.StopPresenting
                | SurfaceWork.DisposeTarget
                | SurfaceWork.ForgetTarget
                | SurfaceWork.Create
                | SurfaceWork.Borrow
                | SurfaceWork.Bind
                | SurfaceWork.StartPresenting
        );

        var result = SurfaceLifecycleShell.Apply(
            this,
            transition,
            new SurfaceWorkHandlers(
                TakeOffScreen: () => steps.Add("TakeOffScreen"),
                PublishState: next => steps.Add($"PublishState:{next.Binding}"),
                Unbind: () => steps.Add("Unbind"),
                StopPresenting: () =>
                {
                    steps.Add("StopPresenting");
                    return Task.CompletedTask;
                },
                AfterStopPresenting: keeps => steps.Add($"AfterStopPresenting:{keeps}"),
                BeforeReleaseTarget: () => steps.Add("BeforeReleaseTarget"),
                DisposeTarget: () => steps.Add("DisposeTarget"),
                ForgetTarget: () => steps.Add("ForgetTarget"),
                Create: () => steps.Add("Create"),
                Borrow: () => steps.Add("Borrow"),
                Bind: () => steps.Add("Bind"),
                StartPresenting: () => steps.Add("StartPresenting"),
                AfterTransition: next => steps.Add($"AfterTransition:{next.Binding}")
            )
        );

        Assert.Null(result.Fault);
        Assert.True(result.Teardown.IsCompletedSuccessfully);
        Assert.Equal(
            [
                "TakeOffScreen",
                "PublishState:2",
                "Unbind",
                "StopPresenting",
                "AfterStopPresenting:False",
                "BeforeReleaseTarget",
                "DisposeTarget",
                "ForgetTarget",
                "Create",
                "Borrow",
                "Bind",
                "StartPresenting",
                "AfterTransition:2",
            ],
            steps
        );
    }

    [Fact]
    public void Apply_RunsEveryStepAndAggregatesFaultsWhenEarlierStepsThrow()
    {
        var steps = new List<string>();
        var err1 = new InvalidOperationException("first");
        var err2 = new InvalidOperationException("second");
        var transition = new SurfaceTransition(
            SurfaceLifecycle.Initial with { Phase = SurfacePhase.Disposed, Binding = 1 },
            SurfaceWork.TakeOffScreen | SurfaceWork.PublishState | SurfaceWork.Unbind | SurfaceWork.DisposeTarget
        );

        var result = SurfaceLifecycleShell.Apply(
            this,
            transition,
            new SurfaceWorkHandlers(
                TakeOffScreen: () =>
                {
                    steps.Add("TakeOffScreen");
                    throw err1;
                },
                PublishState: _ => steps.Add("PublishState"),
                Unbind: () =>
                {
                    steps.Add("Unbind");
                    throw err2;
                },
                DisposeTarget: () => steps.Add("DisposeTarget"),
                AfterTransition: _ => steps.Add("AfterTransition")
            )
        );

        Assert.Equal(["TakeOffScreen", "PublishState", "Unbind", "DisposeTarget", "AfterTransition"], steps);
        var aggregate = Assert.IsType<AggregateException>(result.Fault);
        Assert.Equal([err1, err2], aggregate.InnerExceptions);
    }

    [Fact]
    public void Apply_CapturesSyncThrowFromStopPresentingIntoTeardownTask()
    {
        var teardownFault = new InvalidOperationException("teardown");
        var afterRan = false;
        var transition = new SurfaceTransition(
            SurfaceLifecycle.Initial with { Phase = SurfacePhase.Detached, Target = SurfaceTarget.Owned, Binding = 2 },
            SurfaceWork.TakeOffScreen | SurfaceWork.PublishState | SurfaceWork.Unbind | SurfaceWork.StopPresenting
        );

        var result = SurfaceLifecycleShell.Apply(
            this,
            transition,
            new SurfaceWorkHandlers(
                StopPresenting: () => throw teardownFault,
                AfterStopPresenting: keeps => afterRan = keeps
            )
        );

        Assert.True(afterRan);
        Assert.Null(result.Fault);
        Assert.True(result.Teardown.IsFaulted);
        Assert.Same(teardownFault, result.Teardown.Exception!.InnerException);
    }

    [Fact]
    public async Task Combined_WaitsForTeardownAndAggregatesBothFaults()
    {
        var tcs = new TaskCompletionSource();
        var stepFault = new InvalidOperationException("step");
        var teardownFault = new InvalidOperationException("teardown");

        var combined = SurfaceLifecycleShell.Combined(new SurfaceTransitionResult(tcs.Task, stepFault));
        Assert.False(combined.IsCompleted);

        tcs.SetException(teardownFault);

        var aggregate = await Assert.ThrowsAsync<AggregateException>(async () => await combined);
        Assert.Equal([stepFault, teardownFault], aggregate.InnerExceptions);
    }

    [Fact]
    public void Apply_ThrowsObjectDisposedExceptionWhenRefused()
    {
        var refused = SurfaceLifecycle.Initial.Dispose().Next.EnsureOwned();
        var ran = false;

        Assert.Throws<ObjectDisposedException>(() =>
            SurfaceLifecycleShell.Apply(
                this,
                refused,
                new SurfaceWorkHandlers(Create: () => ran = true)
            )
        );
        Assert.False(ran);
    }

    [Fact]
    public void Apply_FiltersIgnoredFaultPerStep_WithoutUnwrappingSingleAggregate()
    {
        var singleAggregate = new AggregateException(new ObjectDisposedException("inner"));
        var transition = new SurfaceTransition(
            SurfaceLifecycle.Initial with { Phase = SurfacePhase.Live, Target = SurfaceTarget.Borrowed, Binding = 1 },
            SurfaceWork.PublishState | SurfaceWork.Bind | SurfaceWork.StartPresenting
        );

        var result = SurfaceLifecycleShell.Apply(
            this,
            transition,
            new SurfaceWorkHandlers(
                Bind: () => throw singleAggregate,
                StartPresenting: () => throw new ObjectDisposedException("direct")
            ),
            ignoreFault: static ex => ex is ObjectDisposedException
        );

        Assert.Same(singleAggregate, result.Fault);
    }

    [Fact]
    public void ClaimOutgoingSink_HandlesNullHeldAndDisposed()
    {
        Assert.Null(SurfaceLifecycleShell.ClaimOutgoingSink(null, "TestSink", "replacer"));

        var sink = new FakeClaimableSink();
        using (var first = SurfaceLifecycleShell.ClaimOutgoingSink(sink, "TestSink", "replacer"))
        {
            Assert.NotNull(first);
            Assert.Equal("replacer", sink.Claimant);

            var ex = Assert.Throws<InvalidOperationException>(() =>
                SurfaceLifecycleShell.ClaimOutgoingSink(sink, "TestSink", "other")
            );
            Assert.Contains("TestSink", ex.Message, StringComparison.Ordinal);
            Assert.Contains("replacer", ex.Message, StringComparison.Ordinal);
        }

        Assert.Null(sink.Claimant);
        sink.Close();
        Assert.Null(SurfaceLifecycleShell.ClaimOutgoingSink(sink, "TestSink", "replacer"));
    }

    private sealed class FakeClaimableSink : IClaimableSink
    {
        private readonly SinkClaimGate _gate = new(typeof(FakeClaimableSink));

        public string? Claimant => _gate.Claimant;
        public long ClaimOrder => _gate.ClaimOrder;
        public IDisposable? TryClaim(string claimant) => _gate.TryClaim(claimant);
        public void Close() => _gate.Close();
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using FrameFlow.Media.Core;
using Microsoft.Extensions.Time.Testing;

namespace FrameFlow.Media.Tests;

/// <summary>
/// Pins ADR-0086 decision 1 on the scope an owner starts its work through: work is held until it
/// ends and only its end lets it go; a stop cancels, then waits for every piece of work; a caller
/// that abandons its wait leaves the work held for the next stop; the faults come back, once each,
/// but not a cancellation the work was asked for; and a stopped scope starts nothing.
/// <see cref="WorkLedger"/> holds the rules and is tested as a value; the scope tests pin the shell
/// around it, each waiting on the work's own signals or on <see cref="WorkScope.WorkEnded"/>.
/// </summary>
public sealed class WorkScopeTests
{
    // ─── The core ───────────────────────────────────────────────────

    [Fact]
    public void Ledger_HoldsEachStart_UnderTheNextNumber_InTheOrderItStarted()
    {
        var (first, pump) = WorkLedger.Empty.Start("pump");
        var (second, graph) = first.Start("graph");

        Assert.Equal(1, pump);
        Assert.Equal(2, graph);
        Assert.Equal(["pump", "graph"], second.Pending);
        Assert.False(second.IsIdle);
    }

    [Fact]
    public void Ledger_OnlyTheEndLetsWorkGo()
    {
        var (held, pump) = WorkLedger.Empty.Start("pump");
        var (stopped, _) = held.Stop();

        Assert.Equal(["pump"], stopped.Pending);

        var ended = stopped.End(pump!.Value, error: null, cancellationRequested: true);
        Assert.True(ended.IsIdle);
        Assert.Empty(ended.Faults);
    }

    [Fact]
    public void Ledger_OnlyTheFirstStopCancels()
    {
        var (once, cancel) = WorkLedger.Empty.Start("pump").Next.Stop();
        var (twice, cancelAgain) = once.Stop();

        Assert.True(cancel);
        Assert.False(cancelAgain);
        Assert.True(twice.Stopped);
        Assert.Equal(["pump"], twice.Pending);
    }

    [Fact]
    public void Ledger_AStoppedLedger_RefusesAStart_AndHoldsNothingMore()
    {
        var stopped = WorkLedger.Empty.Stop().Next;

        var (next, work) = stopped.Start("late");

        Assert.Null(work);
        Assert.Same(stopped, next);
        Assert.True(next.IsIdle);
    }

    [Fact]
    public void Ledger_TheEndOfWorkItDoesNotHold_ChangesNothing()
    {
        var held = WorkLedger.Empty.Start("pump").Next;

        Assert.Same(held, held.End(7, new InvalidOperationException(), cancellationRequested: false));
    }

    [Fact]
    public void Ledger_AFault_IsKeptUnderTheWorksName_InTheOrderTheWorkEnded()
    {
        var (a, pump) = WorkLedger.Empty.Start("pump");
        var (b, graph) = a.Start("graph");
        var pumpFault = new InvalidOperationException("pump");
        var graphFault = new InvalidOperationException("graph");

        var ended = b.End(graph!.Value, graphFault, false).End(pump!.Value, pumpFault, false);

        Assert.Equal([new WorkFault("graph", graphFault), new WorkFault("pump", pumpFault)], ended.Faults);
    }

    [Fact]
    public void Ledger_AStopTakesEachFaultOnce()
    {
        var (held, pump) = WorkLedger.Empty.Start("pump");
        var fault = new InvalidOperationException("pump");
        var ended = held.End(pump!.Value, fault, cancellationRequested: false);

        var (once, first) = ended.TakeFaults();
        var (_, second) = once.TakeFaults();

        Assert.Equal([new WorkFault("pump", fault)], first);
        Assert.Empty(second);
    }

    public static TheoryData<Exception?, bool, bool> Outcomes =>
        new()
        {
            // error, cancellation requested, is a fault
            { null, false, false },
            { null, true, false },
            { new OperationCanceledException(), true, false },
            { new TaskCanceledException(), true, false },
            { new OperationCanceledException(), false, true },
            { new InvalidOperationException(), true, true },
            { new InvalidOperationException(), false, true },
        };

    [Theory]
    [MemberData(nameof(Outcomes))]
    public void Ledger_ACancellationTheWorkWasAskedFor_IsTheOnlyEndThatIsNotAFault(
        Exception? error,
        bool cancellationRequested,
        bool isFault
    )
    {
        Assert.Equal(isFault ? error : null, WorkLedger.FaultOf(error, cancellationRequested));
    }

    // ─── The scope ──────────────────────────────────────────────────

    [Fact]
    public async Task StartedWork_IsHeldUntilItEnds()
    {
        var scope = new WorkScope();
        var ended = new WorkEnds(scope);
        var release = Signal();

        Assert.True(scope.TryStart("pump", _ => release.Task));
        Assert.Equal(["pump"], scope.Pending);

        release.SetResult();
        await ended.For("pump");

        Assert.Empty(scope.Pending);
    }

    [Fact]
    public async Task Stop_CancelsTheWork_AndWaitsForItToEnd()
    {
        var scope = new WorkScope();
        var cancelled = Signal();
        var release = Signal();
        scope.TryStart(
            "pump",
            async ct =>
            {
                using var _ = ct.Register(() => cancelled.TrySetResult());
                await release.Task;
            }
        );

        var stopping = scope.StopAsync();
        await cancelled.Task.WaitAsync(Bound);

        // The work cannot end before it is released, so neither can the stop.
        Assert.Equal(["pump"], scope.Pending);
        Assert.False(stopping.IsCompleted);

        release.SetResult();
        Assert.Empty(await stopping.WaitAsync(Bound));
        Assert.Empty(scope.Pending);
    }

    [Fact]
    public async Task Stop_CancelsWorkStartedWithATokenOfItsOwn()
    {
        // The work's token is linked to the stop as well as to the token it was started with. Were
        // it linked to that one alone, the stop would not reach it and would wait for good.
        var scope = new WorkScope();
        using var run = new CancellationTokenSource();
        var cancelled = Signal();
        scope.TryStart(
            "pump",
            async ct =>
            {
                using var _ = ct.Register(() => cancelled.TrySetResult());
                await UntilCancelled(ct);
            },
            run.Token
        );

        var faults = await scope.StopAsync().WaitAsync(Bound);

        Assert.True(cancelled.Task.IsCompleted);
        Assert.False(run.IsCancellationRequested);
        Assert.Empty(faults);
        Assert.Empty(scope.Pending);
    }

    [Fact]
    public async Task Stop_WaitsForWorkThatIgnoresItsToken()
    {
        var scope = new WorkScope();
        var release = Signal();
        scope.TryStart("node", _ => release.Task);

        var stopping = scope.StopAsync();

        Assert.False(stopping.IsCompleted);
        Assert.Equal(["node"], scope.Pending);

        release.SetResult();
        await stopping.WaitAsync(Bound);
        Assert.Empty(scope.Pending);
    }

    [Fact]
    public async Task ACallerThatAbandonsItsWait_LeavesTheWorkHeld_AndTheNextStopWaitsForIt()
    {
        var scope = new WorkScope();
        var release = Signal();
        scope.TryStart(
            "pump",
            async _ =>
            {
                await release.Task;
                throw new InvalidOperationException("ended after the first stop gave up");
            }
        );
        using var impatient = new CancellationTokenSource();

        var first = scope.StopAsync(impatient.Token);
        impatient.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True(scope.IsStopped);
        Assert.Equal(["pump"], scope.Pending);

        var second = scope.StopAsync();
        Assert.False(second.IsCompleted);

        release.SetResult();
        var fault = Assert.Single(await second.WaitAsync(Bound));
        Assert.Equal("pump", fault.Work);
        Assert.Equal("ended after the first stop gave up", fault.Error.Message);
        Assert.Empty(scope.Pending);
    }

    [Fact]
    public async Task Stop_ReturnsTheFaults_ButNotACancellationTheWorkWasAskedFor()
    {
        var scope = new WorkScope();
        var ended = new WorkEnds(scope);
        using var linked = new CancellationTokenSource();

        // Two that end before the stop, in this order: a fault, and a cancellation nobody asked for.
        scope.TryStart("faulted", _ => throw new InvalidOperationException("faulted"));
        await ended.For("faulted");
        scope.TryStart("cancelled unasked", _ => throw new OperationCanceledException("unasked"));
        await ended.For("cancelled unasked");

        // One cancelled by the token it was started with, and one by the stop.
        scope.TryStart("cancelled by its token", UntilCancelled, linked.Token);
        await linked.CancelAsync();
        await ended.For("cancelled by its token");
        scope.TryStart("cancelled by the stop", UntilCancelled);

        var faults = await scope.StopAsync().WaitAsync(Bound);

        Assert.Equal(["faulted", "cancelled unasked"], faults.Select(f => f.Work));
        Assert.IsType<InvalidOperationException>(faults[0].Error);
        Assert.IsType<OperationCanceledException>(faults[1].Error);
    }

    [Fact]
    public async Task EachFault_IsReturnedByTheFirstStopThatCompletes_AndNotAgain()
    {
        // An owner that stops at a seek and again at its dispose raises the fault once (decision 3.4).
        var scope = new WorkScope();
        scope.TryStart("faulted", _ => throw new InvalidOperationException("faulted"));

        var first = await scope.StopAsync().WaitAsync(Bound);
        var second = await scope.StopAsync().WaitAsync(Bound);

        Assert.Equal("faulted", Assert.Single(first).Work);
        Assert.Empty(second);
    }

    [Fact]
    public async Task WorkThatAwaitsItsOwnScopesStop_EndsOnlyWhenThatWaitIsAbandoned()
    {
        // What the scope's remarks warn against: the stop waits for the work, which waits for the
        // stop, so neither ends until the work's own wait is abandoned.
        var scope = new WorkScope();
        using var abandon = new CancellationTokenSource();
        var stopping = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.TryStart(
            "stops its own scope",
            async _ =>
            {
                var own = scope.StopAsync(abandon.Token);
                stopping.SetResult(own);
                await own;
            }
        );

        var own = await stopping.Task.WaitAsync(Bound);

        Assert.False(own.IsCompleted);
        Assert.Equal(["stops its own scope"], scope.Pending);

        abandon.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => own.WaitAsync(Bound));
        // It ended with the cancellation its stop asked for, which is not a fault.
        Assert.Empty(await scope.StopAsync().WaitAsync(Bound));
        Assert.Empty(scope.Pending);
    }

    [Fact]
    public async Task AStoppedScope_StartsNothing()
    {
        var scope = new WorkScope();
        await scope.StopAsync().WaitAsync(Bound);
        var called = false;

        var started = scope.TryStart(
            "late",
            _ =>
            {
                called = true;
                return Task.CompletedTask;
            }
        );

        Assert.False(started);
        Assert.False(called);
        Assert.Empty(scope.Pending);
    }

    [Fact]
    public async Task WorkWhoseTokenIsCancelledBeforeItStarts_StillEnds_AndIsLetGo()
    {
        var scope = new WorkScope();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        scope.TryStart("pump", ct => Task.FromCanceled(ct), cancelled.Token);

        // The bound only turns a piece of work that is never let go into a failure.
        Assert.Empty(await scope.StopAsync().WaitAsync(Bound));
        Assert.Empty(scope.Pending);
    }

    [Fact]
    public async Task WorkWokenByItsTokensCancel_IsLetGo_WhileTheCancelIsStillRunningItsCallbacks()
    {
        // The work's wait resumes on a pool thread, as a Task.Delay's does, while the thread that
        // cancels is held inside the link from the caller's token to the work's. Letting the work
        // go removes that link, and must not wait for the canceller to leave it (#785).
        var scope = new WorkScope();
        var ends = new WorkEnds(scope);
        using var caller = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var waiting = Signal();
        var held = Signal();

        scope.TryStart(
            "pump",
            async ct =>
            {
                var woken = Signal();
                // Not disposed: that would wait for this callback, which is the one held.
                ct.Register(() =>
                {
                    woken.TrySetCanceled(ct);
                    held.TrySetResult();
                    release.Wait();
                });
                waiting.TrySetResult();
                await woken.Task;
            },
            caller.Token
        );
        await waiting.Task.WaitAsync(Bound);

        var cancelling = Task.Run(caller.Cancel);
        try
        {
            await held.Task.WaitAsync(Bound);
            await ends.For("pump");
        }
        finally
        {
            release.Set();
        }

        await cancelling.WaitAsync(Bound);
        Assert.Empty(await scope.StopAsync().WaitAsync(Bound));
    }

    // ─── Stop-with-warning & FaultCollector (#822) ──────────────────

    [Fact]
    public async Task StopAsync_WithWarning_WarnsOnceWhenSlow_AndReturnsFaults()
    {
        var scope = new WorkScope();
        var started = Signal();
        var release = Signal();
        var expected = new InvalidOperationException("work failed");

        Assert.True(scope.TryStart("slow-job", async _ =>
        {
            started.TrySetResult();
            await release.Task;
            throw expected;
        }));
        await started.Task.WaitAsync(Bound);

        var time = new FakeTimeProvider();
        var warned = Signal();
        var warnings = 0;
        var stopping = scope.StopAsync(
            TimeSpan.FromSeconds(5),
            time,
            () =>
            {
                Interlocked.Increment(ref warnings);
                warned.TrySetResult();
            }
        );

        time.Advance(TimeSpan.FromSeconds(5));
        await warned.Task.WaitAsync(Bound);
        Assert.Equal(1, Volatile.Read(ref warnings));

        time.Advance(TimeSpan.FromSeconds(10));
        release.TrySetResult();
        var faults = await stopping.WaitAsync(Bound);

        Assert.Equal(1, Volatile.Read(ref warnings));
        Assert.Equal([new WorkFault("slow-job", expected)], faults);
    }

    [Fact]
    public async Task StopAsync_WithWarning_DoesNotWarnWhenFast()
    {
        var scope = new WorkScope();
        var time = new FakeTimeProvider();
        var warnings = 0;

        var faults = await scope
            .StopAsync(TimeSpan.FromSeconds(5), time, () => Interlocked.Increment(ref warnings))
            .WaitAsync(Bound);

        Assert.Empty(faults);
        Assert.Equal(0, Volatile.Read(ref warnings));
    }

    [Fact]
    public void FaultCollector_Empty_DoesNotThrowOrAllocateException()
    {
        var collector = new FaultCollector();

        Assert.False(collector.HasFaults);
        Assert.Null(collector.ToException());
        collector.ThrowIfAny("unused");
    }

    [Fact]
    public void FaultCollector_SingleFault_ReturnsAndRethrowsSameInstance()
    {
        var collector = new FaultCollector();
        var err = new InvalidOperationException("boom");

        collector.Add(err);

        Assert.True(collector.HasFaults);
        Assert.Same(err, collector.ToException("ignored for single"));
        var thrown = Assert.Throws<InvalidOperationException>(() => collector.ThrowIfAny("ignored for single"));
        Assert.Same(err, thrown);
    }

    [Fact]
    public async Task FaultCollector_RunAndRunAsync_CaptureAllAndAggregateWithMessage()
    {
        var collector = new FaultCollector();
        var e1 = new InvalidOperationException("sync");
        var e2 = new InvalidOperationException("task");
        var e3 = new InvalidOperationException("valuetask");
        var e4 = new InvalidOperationException("workfault");
        var steps = new List<string>();

        collector.Run(() =>
        {
            steps.Add("sync");
            throw e1;
        });
        await collector.RunAsync(async Task () =>
        {
            await Task.Yield();
            steps.Add("task");
            throw e2;
        });
        await collector.RunAsync(async ValueTask () =>
        {
            await Task.Yield();
            steps.Add("valuetask");
            throw e3;
        });
        collector.AddRange([new WorkFault("job", e4)]);

        Assert.Equal(["sync", "task", "valuetask"], steps);

        var defaultAggregate = Assert.IsType<AggregateException>(collector.ToException());
        Assert.Equal([e1, e2, e3, e4], defaultAggregate.InnerExceptions);

        var customAggregate = Assert.Throws<AggregateException>(() => collector.ThrowIfAny("Teardown failed."));
        Assert.StartsWith("Teardown failed.", customAggregate.Message, StringComparison.Ordinal);
        Assert.Equal([e1, e2, e3, e4], customAggregate.InnerExceptions);
    }

    // ─── First-fault cancel, WaitForCompletionAsync, TryStartInline (#822) ─

    [Fact]
    public async Task CancelOnFirstFault_CancelsSiblingImmediately_AndWaitForCompletionWaitsForBoth()
    {
        var scope = new WorkScope(cancelOnFirstFault: true);
        var siblingWaiting = Signal();
        var siblingCancelled = Signal();
        var boom = new InvalidOperationException("first fault");

        Assert.True(scope.TryStart("sibling", async ct =>
        {
            siblingWaiting.TrySetResult();
            using var _ = ct.Register(() => siblingCancelled.TrySetResult());
            await UntilCancelled(ct);
        }));
        await siblingWaiting.Task.WaitAsync(Bound);

        Assert.True(scope.TryStart("faulter", _ => throw boom));

        await siblingCancelled.Task.WaitAsync(Bound);
        await scope.WaitForCompletionAsync().WaitAsync(Bound);

        Assert.True(scope.IsStopped);
        Assert.True(scope.AnyThrew);
        Assert.Empty(scope.Pending);
        var faults = await scope.StopAsync().WaitAsync(Bound);
        Assert.Equal([new WorkFault("faulter", boom)], faults);
    }

    [Fact]
    public async Task CancelOnFirstFault_DoesNotCancelSibling_OnCleanCompletionOrAskedCancellation()
    {
        var scope = new WorkScope(cancelOnFirstFault: true);
        var ended = new WorkEnds(scope);
        var siblingRelease = Signal();
        using var ownCts = new CancellationTokenSource();

        Assert.True(scope.TryStart("sibling", _ => siblingRelease.Task));
        Assert.True(scope.TryStart("clean", _ => Task.CompletedTask));
        await ended.For("clean");

        Assert.True(scope.TryStart("asked-cancel", UntilCancelled, ownCts.Token));
        await ownCts.CancelAsync();
        await ended.For("asked-cancel");

        Assert.False(scope.IsStopped);
        Assert.True(scope.AnyThrew); // asked-cancel threw OperationCanceledException

        siblingRelease.TrySetResult();
        await scope.WaitForCompletionAsync().WaitAsync(Bound);
        Assert.False(scope.IsStopped);
        Assert.Empty(await scope.StopAsync().WaitAsync(Bound));
    }

    [Fact]
    public async Task CancelOnFirstFault_TreatsUnaskedOceAsFault_AndCancelsSibling()
    {
        var scope = new WorkScope(cancelOnFirstFault: true);
        var siblingCancelled = Signal();
        var siblingWaiting = Signal();
        var unasked = new OperationCanceledException("unasked");

        Assert.True(scope.TryStart("sibling", async ct =>
        {
            siblingWaiting.TrySetResult();
            using var _ = ct.Register(() => siblingCancelled.TrySetResult());
            await UntilCancelled(ct);
        }));
        await siblingWaiting.Task.WaitAsync(Bound);

        Assert.True(scope.TryStart("unasked", _ => throw unasked));

        await siblingCancelled.Task.WaitAsync(Bound);
        await scope.WaitForCompletionAsync().WaitAsync(Bound);

        var faults = await scope.StopAsync().WaitAsync(Bound);
        Assert.Equal([new WorkFault("unasked", unasked)], faults);
    }

    [Fact]
    public async Task WaitForCompletionAsync_ReturnsImmediatelyWhenIdle_AndSetsAnyThrewFalseWhenClean()
    {
        var scope = new WorkScope();
        await scope.WaitForCompletionAsync().WaitAsync(Bound);
        Assert.False(scope.AnyThrew);

        Assert.True(scope.TryStart("ok", _ => Task.CompletedTask));
        await scope.WaitForCompletionAsync().WaitAsync(Bound);
        Assert.False(scope.AnyThrew);
        Assert.Empty(scope.Pending);
    }

    [Fact]
    public async Task TryStartInline_RunsPrefixOnCallerThread_HandlesSyncAndAsyncPaths()
    {
        var scope = new WorkScope();
        var ends = new WorkEnds(scope);
        var callerThread = Environment.CurrentManagedThreadId;
        int prefixThread = -1;
        bool syncRan = false;
        var release = Signal();

        // Sync prefix + async continuation.
        Assert.True(scope.TryStartInline("async-inline", async _ =>
        {
            prefixThread = Environment.CurrentManagedThreadId;
            await release.Task;
        }));
        Assert.Equal(callerThread, prefixThread);
        Assert.Equal(["async-inline"], scope.Pending);

        // Sync completion.
        Assert.True(scope.TryStartInline("sync-ok", _ =>
        {
            syncRan = true;
            return Task.CompletedTask;
        }));
        Assert.True(syncRan);
        Assert.Equal(["async-inline"], scope.Pending);

        // Sync throw.
        var syncBoom = new InvalidOperationException("sync throw");
        Assert.True(scope.TryStartInline("sync-throw", _ => throw syncBoom));
        await ends.For("sync-throw");
        Assert.True(scope.AnyThrew);

        // Async fault.
        var asyncBoom = new InvalidOperationException("async throw");
        Assert.True(scope.TryStartInline("async-throw", async _ =>
        {
            await Task.Yield();
            throw asyncBoom;
        }));
        await ends.For("async-throw");

        release.TrySetResult();
        var faults = await scope.StopAsync().WaitAsync(Bound);
        Assert.Equal(
            [new WorkFault("sync-throw", syncBoom), new WorkFault("async-throw", asyncBoom)],
            faults
        );

        // Stopped scope refuses start without calling work.
        bool lateCalled = false;
        Assert.False(scope.TryStartInline("late", _ =>
        {
            lateCalled = true;
            return Task.CompletedTask;
        }));
        Assert.False(lateCalled);
    }

    [Fact]
    public async Task TryStartInline_RacingStopAsync_HoldsWorkAndWaitsForPrefixToFinish()
    {
        var scope = new WorkScope();
        var enteredPrefix = Signal();
        var releasePrefix = Signal();
        var releaseAsync = Signal();
        var cancelledDuringPrefix = false;

        var startTask = Task.Run(() =>
            scope.TryStartInline("inline-race", ct =>
            {
                enteredPrefix.TrySetResult();
                releasePrefix.Task.GetAwaiter().GetResult();
                cancelledDuringPrefix = ct.IsCancellationRequested;
                return releaseAsync.Task;
            })
        );

        await enteredPrefix.Task.WaitAsync(Bound);
        var stopping = scope.StopAsync();

        // Stop cannot finish while the synchronous prefix still holds the slot.
        Assert.False(stopping.IsCompleted);
        Assert.Equal(["inline-race"], scope.Pending);

        releasePrefix.TrySetResult();
        Assert.True(await startTask.WaitAsync(Bound));
        Assert.True(cancelledDuringPrefix);
        Assert.False(stopping.IsCompleted);

        releaseAsync.TrySetResult();
        Assert.Empty(await stopping.WaitAsync(Bound));
        Assert.Empty(scope.Pending);
    }

    [Fact]
    public async Task TryStartInline_SyncThrowWithCancelOnFirstFault_CancelsSibling()
    {
        var scope = new WorkScope(cancelOnFirstFault: true);
        var siblingWaiting = Signal();
        var siblingCancelled = Signal();
        var boom = new InvalidOperationException("inline sync boom");

        Assert.True(scope.TryStart("sibling", async ct =>
        {
            siblingWaiting.TrySetResult();
            using var _ = ct.Register(() => siblingCancelled.TrySetResult());
            await UntilCancelled(ct);
        }));
        await siblingWaiting.Task.WaitAsync(Bound);

        Assert.True(scope.TryStartInline("sync-faulter", _ => throw boom));

        await siblingCancelled.Task.WaitAsync(Bound);
        await scope.WaitForCompletionAsync().WaitAsync(Bound);
        Assert.Equal([new WorkFault("sync-faulter", boom)], await scope.StopAsync().WaitAsync(Bound));
    }

    [Fact]
    public async Task TryReserve_ThenStopBeforeStart_HoldsSlotAndDeliversCancelledToken()
    {
        var scope = new WorkScope();
        var reservation = scope.TryReserve("reserved");
        Assert.NotNull(reservation);
        Assert.Equal(["reserved"], scope.Pending);

        var stopping = scope.StopAsync();
        Assert.False(stopping.IsCompleted);

        var sawCancelled = false;
        var invoked = false;
        reservation.Start(ct =>
        {
            invoked = true;
            sawCancelled = ct.IsCancellationRequested;
            return Task.CompletedTask;
        });

        Assert.True(invoked);
        Assert.True(sawCancelled);
        Assert.Empty(await stopping.WaitAsync(Bound));
        Assert.Empty(scope.Pending);
        Assert.Throws<InvalidOperationException>(() => reservation.Start(_ => Task.CompletedTask));
    }

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// A signal for each piece of work's end, by name, completed once the scope has let it go.
    /// </summary>
    private sealed class WorkEnds
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _ends = new();

        public WorkEnds(WorkScope scope) => scope.WorkEnded = name => Of(name).TrySetResult();

        /// <summary>Completes once the work named <paramref name="name"/> has been let go.</summary>
        public Task For(string name) => Of(name).Task.WaitAsync(Bound);

        private TaskCompletionSource Of(string name) => _ends.GetOrAdd(name, _ => Signal());
    }

    /// <summary>Work that ends only when its token is cancelled, with that cancellation.</summary>
    private static async Task UntilCancelled(CancellationToken ct)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var _ = ct.Register(() => cancelled.TrySetCanceled(ct));
        await cancelled.Task;
    }
}

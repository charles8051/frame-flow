using Xunit;

namespace FrameFlow.Graph.Tests;

public sealed class GraphOperatorsAndFastPathTests
{
    [Fact]
    public async Task InlineChainOperators_MapFilterTapSampleEveryToSink_ConserveRefCountsAndBudget()
    {
        int live = 0;
        int next = 0;
        var src = new SourceNode<RefBox<int>>("src", _ =>
        {
            if (next >= 10)
                return ValueTask.FromResult<RefBox<int>?>(null);
            Interlocked.Increment(ref live);
            return ValueTask.FromResult<RefBox<int>?>(RefBox.Of(next++, _ => Interlocked.Decrement(ref live)));
        });

        var tapped = new List<int>();
        var main = new List<int>();
        var sampled = new List<int>();

        var graph = new Graph();
        graph.Pipeline(src)
            .Tap("tap", x => tapped.Add(x.Value))
            .BranchLatest(capacity: 4)
            .SampleEvery("every3", 3)
            .ToSink("sample-sink", x => sampled.Add(x.Value));

        // Main trunk continues from src output; wire explicitly via fresh chain to test Map/Filter/ToSink.
        var g2 = new Graph();
        int live2 = 0;
        int n2 = 0;
        var src2 = new SourceNode<RefBox<int>>("src2", _ =>
        {
            if (n2 >= 10)
                return ValueTask.FromResult<RefBox<int>?>(null);
            Interlocked.Increment(ref live2);
            return ValueTask.FromResult<RefBox<int>?>(RefBox.Of(n2++, _ => Interlocked.Decrement(ref live2)));
        });

        var chain = g2.Pipeline(src2)
            .Filter("even", x => x.Value % 2 == 0)
            .Map("double", x => RefBox.Of(x.Value * 2));
        var budget = g2.FrameBudgetFor(src2.Output);
        Assert.NotNull(budget.Frames);
        chain.ToSink("main-sink", x => main.Add(x.Value));
        Assert.NotNull(g2.FrameBudgetFor(src2.Output).Frames);

        await g2.RunAsync();
        Assert.Equal([0, 4, 8, 12, 16], main);
        Assert.Equal(0, live2);

        // Attach a sink to src's trunk too so the first graph drains both branches.
        var trunk = new List<int>();
        graph.Pipeline(src.Output).ToSink("trunk-sink", x => trunk.Add(x.Value));
        await graph.RunAsync();
        Assert.Equal(0, live);
        Assert.NotEmpty(tapped);
        Assert.Equal(10, trunk.Count);
        Assert.NotEmpty(sampled);
    }

    [Fact]
    public async Task MergeNode_WaitsForAllInputsBeforeCompleting_AndConservesRefCounts()
    {
        int live = 0;
        int a = 0;
        int b = 0;
        var s1 = new SourceNode<RefBox<int>>("s1", _ =>
        {
            if (a >= 3)
                return ValueTask.FromResult<RefBox<int>?>(null);
            Interlocked.Increment(ref live);
            return ValueTask.FromResult<RefBox<int>?>(RefBox.Of(a++, _ => Interlocked.Decrement(ref live)));
        });
        var s2 = new SourceNode<RefBox<int>>("s2", async ct =>
        {
            if (b >= 5)
                return null;
            await Task.Yield();
            Interlocked.Increment(ref live);
            return RefBox.Of(100 + b++, _ => Interlocked.Decrement(ref live));
        });

        var merge = new MergeNode<RefBox<int>>("merge", inputCount: 2);
        var seen = new List<int>();
        var graph = new Graph();
        graph.Connect(s1.Output, merge.Inputs[0]);
        graph.Connect(s2.Output, merge.Inputs[1]);
        graph.Pipeline(merge.Output).ToSink("sink", x => seen.Add(x.Value));

        await graph.RunAsync();
        Assert.Equal(8, seen.Count);
        Assert.Equal(0, live);
    }

    [Fact]
    public async Task BatchNode_FlushesPartialTrailingBatch_AndScalesFrameBudget()
    {
        int live = 0;
        int n = 0;
        var src = new SourceNode<RefBox<int>>("src", _ =>
        {
            if (n >= 5)
                return ValueTask.FromResult<RefBox<int>?>(null);
            Interlocked.Increment(ref live);
            return ValueTask.FromResult<RefBox<int>?>(RefBox.Of(n++, _ => Interlocked.Decrement(ref live)));
        });

        var batch = new BatchNode<RefBox<int>, RefBox<int>>(
            "batch",
            batchSize: 2,
            (items, _) => ValueTask.FromResult<RefBox<int>?>(RefBox.Of(items.Sum(i => i.Value)))
        );

        var sums = new List<int>();
        var graph = new Graph();
        graph.Pipeline(src).Then(batch).ToSink("sink", x => sums.Add(x.Value));

        var budget = graph.FrameBudgetFor(src.Output);
        Assert.NotNull(budget.Frames);
        // batch output edge (1) + sink (1) each count FramesPerOutputItem=2 -> at least 4 more than batch input side.
        Assert.True(budget.Frames >= 8);

        await graph.RunAsync();
        Assert.Equal([1, 5, 4], sums);
        Assert.Equal(0, live);
    }

    [Fact]
    public async Task FanOut_WithOneSyncAndOneBlockedBranch_CancelsCleanlyWithoutLeaks()
    {
        int live = 0;
        var branch0Seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var src = new SourceNode<RefBox<int>>("src", _ =>
        {
            Interlocked.Increment(ref live);
            return ValueTask.FromResult<RefBox<int>?>(RefBox.Of(1, _ => Interlocked.Decrement(ref live)));
        });

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fast = new SinkNode<RefBox<int>>("fast", (_, _) =>
        {
            branch0Seen.TrySetResult();
            return ValueTask.CompletedTask;
        });
        var slow = new SinkNode<RefBox<int>>("slow", async (_, ct) =>
        {
            await gate.Task.WaitAsync(ct);
        });

        var graph = new Graph();
        graph.Connect(src.Output, fast.Input, EdgeOptions.LatestWins(1));
        graph.Connect(src.Output, slow.Input, new EdgeOptions { Capacity = 1, Overflow = Overflow.Block });

        using var cts = new CancellationTokenSource();
        var run = graph.RunAsync(cts.Token);
        await branch0Seen.Task;
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(0, live);
    }

    [Fact]
    public void SecondaryWindow_DisposeCallbackCanReadRetainedCountWithoutDeadlock()
    {
        var window = new SecondaryWindow<RefBox<int>>();
        int observed = -1;
        var box = RefBox.Of(1, _ => observed = window.Count);
        Assert.Null(window.TryAdmit(
            box,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(50),
            maxLead: null,
            maxRetained: 4,
            SyncMatch.Within,
            TimeSpan.MaxValue
        ));
        window.Clear();
        Assert.Equal(0, observed);
    }

    [Fact]
    public void TensorShape_OverflowThrows_AndDisposedPoolRejectsRent()
    {
        var huge = new TensorShape(int.MaxValue, int.MaxValue, 4);
        Assert.Throws<OverflowException>(() => _ = huge.ElementCount);

        var pool = new CpuTensorPool();
        pool.Dispose();
        Assert.Throws<ObjectDisposedException>(() => pool.Rent<float>(new TensorShape(2, 2)));
    }
}

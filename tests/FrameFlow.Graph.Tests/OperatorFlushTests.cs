// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Xunit;

using GraphRunner = FrameFlow.Graph.Graph;

namespace FrameFlow.Graph.Tests;

/// <summary>
/// End-of-input flush (<c>onInputCompleted</c>) on <see cref="OperatorNode{TIn, TOut}"/> and
/// <see cref="MultiOperatorNode{TIn, TOut}"/> (#556).
/// </summary>
public sealed class OperatorFlushTests
{
    private sealed class TrackedBatch(string label) : IRefCounted
    {
        private int _refs = 1;

        public string Label { get; } = label;
        public int RefCount => Volatile.Read(ref _refs);

        public IRefCounted AddRef()
        {
            Interlocked.Increment(ref _refs);
            return this;
        }

        public void Dispose() => Interlocked.Decrement(ref _refs);
    }

    [Fact]
    public async Task OperatorNode_FlushesPartialBatchOnCleanEos_WithNoLeakedRefs()
    {
        var created = new ConcurrentQueue<TrackedBatch>();
        var received = new List<string>();
        var pending = new List<int>();
        var events = new ConcurrentQueue<string>();

        TrackedBatch MakeBatch(IReadOnlyList<int> items)
        {
            var batch = new TrackedBatch(string.Join(",", items));
            created.Enqueue(batch);
            return batch;
        }

        var op = new OperatorNode<TrackedBatch, TrackedBatch>(
            "batch",
            (item, _) =>
            {
                pending.Add(int.Parse(item.Label));
                if (pending.Count < 2)
                    return ValueTask.FromResult<TrackedBatch?>(null);

                var batch = MakeBatch(pending);
                pending.Clear();
                return ValueTask.FromResult<TrackedBatch?>(batch);
            },
            cleanup: () =>
            {
                events.Enqueue("cleanup");
                pending.Clear();
                return ValueTask.CompletedTask;
            },
            onInputCompleted: FlushAsync
        );

        async IAsyncEnumerable<TrackedBatch> FlushAsync(
            [EnumeratorCancellation] CancellationToken _
        )
        {
            events.Enqueue("flush");
            await Task.Yield();
            if (pending.Count > 0)
            {
                var tail = MakeBatch(pending);
                pending.Clear();
                yield return tail;
            }
        }

        var sink = new SinkNode<TrackedBatch>(
            "sink",
            (item, _) =>
            {
                received.Add(item.Label);
                events.Enqueue($"sink:{item.Label}");
                return ValueTask.CompletedTask;
            }
        )
        {
            OnInputCompleted = () => events.Enqueue("sink-completed"),
        };

        var graph = new GraphRunner();
        graph.Pipeline(Source(created, 1, 2, 3)).Then(op).To(sink);

        await graph.RunAsync();

        var ordered = events.ToList();
        Assert.Equal(["1,2", "3"], received);
        Assert.True(ordered.IndexOf("flush") < ordered.IndexOf("cleanup"));
        Assert.True(ordered.IndexOf("flush") < ordered.IndexOf("sink-completed"));
        Assert.True(ordered.IndexOf("sink:3") < ordered.IndexOf("sink-completed"));
        Assert.All(created, item => Assert.Equal(0, item.RefCount));
    }

    [Fact]
    public async Task MultiOperatorNode_FlushesMultipleTailItemsBeforeOutputsComplete()
    {
        var created = new ConcurrentQueue<TrackedBatch>();
        var received = new List<string>();
        var events = new ConcurrentQueue<string>();

        TrackedBatch MakeItem(string label)
        {
            var item = new TrackedBatch(label);
            created.Enqueue(item);
            return item;
        }

        var op = new MultiOperatorNode<TrackedBatch, TrackedBatch>(
            "multi",
            (item, _) => EmitAsync(item.Label),
            cleanup: () =>
            {
                events.Enqueue("cleanup");
                return ValueTask.CompletedTask;
            },
            onInputCompleted: FlushAsync
        );

        async IAsyncEnumerable<TrackedBatch> EmitAsync(string label)
        {
            events.Enqueue($"body:{label}");
            await Task.Yield();
            yield return MakeItem($"out:{label}");
        }

        async IAsyncEnumerable<TrackedBatch> FlushAsync(
            [EnumeratorCancellation] CancellationToken _
        )
        {
            events.Enqueue("flush-start");
            await Task.Yield();
            yield return MakeItem("tail:1");
            yield return MakeItem("tail:2");
            events.Enqueue("flush-end");
        }

        var sink = new SinkNode<TrackedBatch>(
            "sink",
            (item, _) =>
            {
                received.Add(item.Label);
                events.Enqueue($"sink:{item.Label}");
                return ValueTask.CompletedTask;
            }
        )
        {
            OnInputCompleted = () => events.Enqueue("sink-completed"),
        };

        var graph = new GraphRunner();
        graph.Pipeline(Source(created, 1)).Then(op).To(sink);

        await graph.RunAsync();

        var ordered = events.ToList();
        Assert.Equal(["out:1", "tail:1", "tail:2"], received);
        Assert.True(ordered.IndexOf("body:1") < ordered.IndexOf("flush-start"));
        Assert.True(ordered.IndexOf("flush-start") < ordered.IndexOf("flush-end"));
        Assert.True(ordered.IndexOf("flush-end") < ordered.IndexOf("cleanup"));
        Assert.True(ordered.IndexOf("flush-end") < ordered.IndexOf("sink-completed"));
        Assert.True(ordered.IndexOf("sink:tail:2") < ordered.IndexOf("sink-completed"));
        Assert.All(created, item => Assert.Equal(0, item.RefCount));
    }

    [Fact]
    public async Task EmptyInput_InvokesOnInputCompletedOncePerRun()
    {
        var created = new ConcurrentQueue<TrackedBatch>();
        var received = new List<string>();
        int flushCalls = 0;

        async IAsyncEnumerable<TrackedBatch> FlushAsync(
            [EnumeratorCancellation] CancellationToken _
        )
        {
            flushCalls++;
            await Task.CompletedTask;
            var item = new TrackedBatch($"empty-tail-{flushCalls}");
            created.Enqueue(item);
            yield return item;
        }

        var op = new OperatorNode<TrackedBatch, TrackedBatch>(
            "op",
            (item, _) => ValueTask.FromResult<TrackedBatch?>(item),
            onInputCompleted: FlushAsync
        );
        var sink = new SinkNode<TrackedBatch>(
            "sink",
            (item, _) =>
            {
                received.Add(item.Label);
                return ValueTask.CompletedTask;
            }
        );

        var graph = new GraphRunner();
        graph.Pipeline(Source(created)).Then(op).To(sink);

        await graph.RunAsync();
        await graph.RunAsync();

        Assert.Equal(2, flushCalls);
        Assert.Equal(["empty-tail-1", "empty-tail-2"], received);
        Assert.All(created, item => Assert.Equal(0, item.RefCount));
    }

    [Fact]
    public async Task BodyFault_SkipsOnInputCompleted_AndStillRunsCleanup()
    {
        var created = new ConcurrentQueue<TrackedBatch>();
        var events = new List<string>();

        async IAsyncEnumerable<TrackedBatch> FlushAsync(
            [EnumeratorCancellation] CancellationToken _
        )
        {
            events.Add("flush");
            await Task.CompletedTask;
            yield break;
        }

        var op = new OperatorNode<TrackedBatch, TrackedBatch>(
            "op",
            (item, _) =>
            {
                events.Add($"body:{item.Label}");
                throw new InvalidOperationException("body boom");
            },
            cleanup: () =>
            {
                events.Add("cleanup");
                return ValueTask.CompletedTask;
            },
            onInputCompleted: FlushAsync
        );

        var graph = new GraphRunner();
        graph.Pipeline(Source(created, 1)).Then(op).To(Discard());

        var fault = await Assert.ThrowsAsync<GraphFaultException>(() => graph.RunAsync());
        Assert.IsType<InvalidOperationException>(fault.InnerException);
        Assert.Equal(["body:1", "cleanup"], events);
        Assert.All(created, item => Assert.Equal(0, item.RefCount));
    }

    [Fact]
    public async Task UpstreamFault_SkipsOnInputCompleted_AndStillRunsCleanup()
    {
        var events = new List<string>();

        async IAsyncEnumerable<TrackedBatch> FlushAsync(
            [EnumeratorCancellation] CancellationToken _
        )
        {
            events.Add("flush");
            await Task.CompletedTask;
            yield break;
        }

        var source = new SourceNode<TrackedBatch>(
            "src",
            _ => throw new InvalidOperationException("upstream boom")
        );
        var op = new MultiOperatorNode<TrackedBatch, TrackedBatch>(
            "op",
            (item, _) => PassThroughAsync(item),
            cleanup: () =>
            {
                events.Add("cleanup");
                return ValueTask.CompletedTask;
            },
            onInputCompleted: FlushAsync
        );

        var graph = new GraphRunner();
        graph.Pipeline(source).Then(op).To(Discard());

        var fault = await Assert.ThrowsAsync<GraphFaultException>(() => graph.RunAsync());
        Assert.IsType<InvalidOperationException>(fault.InnerException);
        Assert.Equal(["cleanup"], events);
    }

    [Fact]
    public async Task Cancellation_SkipsOnInputCompleted_AndStillRunsCleanup()
    {
        var events = new List<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<TrackedBatch> FlushAsync(
            [EnumeratorCancellation] CancellationToken _
        )
        {
            events.Add("flush");
            await Task.CompletedTask;
            yield break;
        }

        var source = new SourceNode<TrackedBatch>(
            "src",
            async ct =>
            {
                entered.TrySetResult();
                await new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                )
                    .Task.WaitAsync(ct)
                    .ConfigureAwait(false);
                return null;
            }
        );
        var op = new OperatorNode<TrackedBatch, TrackedBatch>(
            "op",
            (item, _) => ValueTask.FromResult<TrackedBatch?>(item),
            cleanup: () =>
            {
                events.Add("cleanup");
                return ValueTask.CompletedTask;
            },
            onInputCompleted: FlushAsync
        );

        var graph = new GraphRunner();
        graph.Pipeline(source).Then(op).To(Discard());

        using var cts = new CancellationTokenSource();
        var run = graph.RunAsync(cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(["cleanup"], events);
    }

    [Fact]
    public async Task FaultInOnInputCompleted_Propagates_AndStillRunsCleanup()
    {
        var created = new ConcurrentQueue<TrackedBatch>();
        var events = new List<string>();

        async IAsyncEnumerable<TrackedBatch> FlushAsync(
            [EnumeratorCancellation] CancellationToken _
        )
        {
            events.Add("flush-before-throw");
            await Task.CompletedTask;
            throw new InvalidOperationException("flush boom");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        var op = new OperatorNode<TrackedBatch, TrackedBatch>(
            "op",
            (item, _) => ValueTask.FromResult<TrackedBatch?>(item),
            onError: FailureResponse.Propagate,
            cleanup: () =>
            {
                events.Add("cleanup");
                return ValueTask.CompletedTask;
            },
            onInputCompleted: FlushAsync
        );

        var graph = new GraphRunner();
        graph.Pipeline(Source(created, 1)).Then(op).To(Discard());

        var fault = await Assert.ThrowsAsync<GraphFaultException>(() => graph.RunAsync());
        Assert.IsType<InvalidOperationException>(fault.InnerException);
        Assert.Equal(["flush-before-throw", "cleanup"], events);
        Assert.All(created, item => Assert.Equal(0, item.RefCount));
    }

    [Fact]
    public async Task FaultInOnInputCompleted_WithDiscard_DeliversEarlierFlushItemsAndRunsCleanup()
    {
        var created = new ConcurrentQueue<TrackedBatch>();
        var received = new List<string>();
        var events = new ConcurrentQueue<string>();

        async IAsyncEnumerable<TrackedBatch> FlushAsync(
            [EnumeratorCancellation] CancellationToken _
        )
        {
            events.Enqueue("flush-yield");
            var first = new TrackedBatch("tail-ok");
            created.Enqueue(first);
            yield return first;
            await Task.Yield();
            throw new InvalidOperationException("flush discarded boom");
        }

        var op = new MultiOperatorNode<TrackedBatch, TrackedBatch>(
            "op",
            (item, _) => PassThroughAsync(item),
            onError: FailureResponse.Discard,
            cleanup: () =>
            {
                events.Enqueue("cleanup");
                return ValueTask.CompletedTask;
            },
            onInputCompleted: FlushAsync
        );
        var sink = new SinkNode<TrackedBatch>(
            "sink",
            (item, _) =>
            {
                received.Add(item.Label);
                return ValueTask.CompletedTask;
            }
        )
        {
            OnInputCompleted = () => events.Enqueue("sink-completed"),
        };

        var graph = new GraphRunner();
        graph.Pipeline(Source(created, 1)).Then(op).To(sink);

        await graph.RunAsync();

        var ordered = events.ToList();
        Assert.Equal(["1", "tail-ok"], received);
        Assert.True(ordered.IndexOf("flush-yield") < ordered.IndexOf("cleanup"));
        Assert.True(ordered.IndexOf("flush-yield") < ordered.IndexOf("sink-completed"));
        Assert.All(created, item => Assert.Equal(0, item.RefCount));
    }

    private static SourceNode<TrackedBatch> Source(ConcurrentQueue<TrackedBatch> created, params int[] values)
    {
        int next = 0;
        return new SourceNode<TrackedBatch>(
            "source",
            _ =>
            {
                if (next >= values.Length)
                    return ValueTask.FromResult<TrackedBatch?>(null);
                var item = new TrackedBatch(values[next++].ToString());
                created.Enqueue(item);
                return ValueTask.FromResult<TrackedBatch?>(item);
            },
            cleanup: () =>
            {
                next = 0;
                return ValueTask.CompletedTask;
            }
        );
    }

    private static async IAsyncEnumerable<TrackedBatch> PassThroughAsync(TrackedBatch item)
    {
        await Task.CompletedTask;
        item.AddRef();
        yield return item;
    }

    private static SinkNode<TrackedBatch> Discard() =>
        new("sink", (_, _) => ValueTask.CompletedTask);
}

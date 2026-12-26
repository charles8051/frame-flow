// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using Xunit;

namespace FrameFlow.Graph.Tests;

public sealed class SinkInputCompletedTests
{
    private sealed class Item : IRefCounted
    {
        public IRefCounted AddRef() => this;
        public void Dispose() { }
    }

    [Fact]
    public async Task OnInputCompleted_FiresAfterAllItems_AndNotOnCancellation()
    {
        int delivered = 0;
        int deliveredWhenCompleted = -1;
        int sent = 0;
        var graph = new Graph();
        var source = new SourceNode<Item>("src", _ =>
            sent++ < 2 ? ValueTask.FromResult<Item?>(new Item()) : ValueTask.FromResult<Item?>(null));
        var sink = new SinkNode<Item>("sink", (_, _) =>
        {
            delivered++;
            return ValueTask.CompletedTask;
        })
        {
            OnInputCompleted = () => deliveredWhenCompleted = delivered,
        };
        graph.Connect(source.Output, sink.Input);
        await graph.RunAsync(CancellationToken.None);
        Assert.Equal(2, deliveredWhenCompleted);

        bool completedOnCancel = false;
        var cancelGraph = new Graph();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelSource = new SourceNode<Item>("src", async ct =>
        {
            entered.TrySetResult();
            await new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
                .Task.WaitAsync(ct)
                .ConfigureAwait(false);
            return null;
        });
        var cancelSink = new SinkNode<Item>("sink", (_, _) => ValueTask.CompletedTask)
        {
            OnInputCompleted = () => completedOnCancel = true,
        };
        cancelGraph.Connect(cancelSource.Output, cancelSink.Input);
        using var cts = new CancellationTokenSource();
        var run = cancelGraph.RunAsync(cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(completedOnCancel);
    }
}

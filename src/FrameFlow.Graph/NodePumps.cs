// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Threading.Channels;
using FrameFlow.Graph.Core;

namespace FrameFlow.Graph;

/// <summary>
/// Per-node pump loop implementations. Each pump:
/// (a) drives the node's body to completion or cancellation,
/// (b) implements the always-refcount ownership protocol (substrate
///     handles AddRef/Dispose around each operator invocation),
/// (c) on exit (success or failure):
///       - if exiting on a fault, records it in the <see cref="GraphRun"/>,
///         which cancels the run so siblings (esp. upstream sources) stop
///         producing,
///       - async-drains input ports so items still in upstream
///         buffers get disposed,
///       - completes output ports so downstream pumps terminate.
/// </summary>
/// <remarks>
/// An exception from a body is the run's cancellation only when the run's token is cancelled
/// (<see cref="FaultRules.IsCancellation"/>). Any other one, an
/// <see cref="OperationCanceledException"/> included, takes the node's
/// <see cref="FailureResponse"/> (#489).
/// </remarks>
internal static class NodePumps
{
    // ─────────────────────────────────────────────────────────────
    // Source
    // ─────────────────────────────────────────────────────────────

    public static async Task PumpSourceAsync<TOut>(SourceNode<TOut> node, GraphRun run)
        where TOut : class, IRefCounted
    {
        var ct = run.Token;
        var outputs = node.Output.Writers;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TOut? item;
                try
                {
                    var vt = node.Body(ct);
                    item = vt.IsCompletedSuccessfully
                        ? vt.Result
                        : await vt.ConfigureAwait(false);
                }
                catch (Exception ex) when (FaultRules.IsCancellation(ex, ct.IsCancellationRequested))
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (node.OnError == FailureResponse.Propagate)
                    {
                        run.Fault(node, ex);
                        throw;
                    }
                    run.Discarded(node, ex);
                    continue;
                }

                if (item is null)
                    break; // EOS

                var fwd = ForwardAsync(item, outputs, ct);
                if (!fwd.IsCompletedSuccessfully)
                    await fwd.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            run.Ended(node, ex);
            throw;
        }
        finally
        {
            foreach (var edge in outputs)
                edge.Writer.TryComplete();
            await RunCleanupAsync(node.Cleanup).ConfigureAwait(false);
        }
    }

    // A node's cleanup is best-effort: a throw from it must not mask the fault that ended the
    // pump, or turn a clean end into a failed run.
    private static async ValueTask RunCleanupAsync(Func<ValueTask>? cleanup)
    {
        if (cleanup is null)
            return;
        try
        {
            await cleanup().ConfigureAwait(false);
        }
        catch
        {
            // Swallowed; see above.
        }
    }

    // ─────────────────────────────────────────────────────────────
    // 1→0..1 Operator
    // ─────────────────────────────────────────────────────────────

    public static async Task PumpOperatorAsync<TIn, TOut>(
        OperatorNode<TIn, TOut> node,
        GraphRun run
    )
        where TIn : class, IRefCounted
        where TOut : class, IRefCounted
    {
        var ct = run.Token;
        var input = RequireConnected(node.Input);
        var outputs = node.Output.Writers;

        try
        {
            while (await input.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (input.TryRead(out var item))
                {
                    TOut? result;
                    try
                    {
                        var vt = node.Body(item, ct);
                        result = vt.IsCompletedSuccessfully
                            ? vt.Result
                            : await vt.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (FaultRules.IsCancellation(ex, ct.IsCancellationRequested))
                    {
                        item.Dispose();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        item.Dispose();
                        if (node.OnError == FailureResponse.Propagate)
                        {
                            run.Fault(node, ex);
                            throw;
                        }
                        run.Discarded(node, ex);
                        continue;
                    }

                    if (!ReferenceEquals(item, result))
                        item.Dispose();

                    if (result is null)
                        continue;

                    var fwd = ForwardAsync(result, outputs, ct);
                    if (!fwd.IsCompletedSuccessfully)
                        await fwd.ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            // A fault stops sibling pumps (esp. upstream) BEFORE the
            // async-drain below. Otherwise the drain would wait forever for
            // upstream to complete its writer.
            run.Ended(node, ex);
            throw;
        }
        finally
        {
            await DrainUntilCompletedAsync(input).ConfigureAwait(false);
            foreach (var edge in outputs)
                edge.Writer.TryComplete();
            await RunCleanupAsync(node.Cleanup).ConfigureAwait(false);
        }
    }

    // ─────────────────────────────────────────────────────────────
    // 1→N MultiOperator
    // ─────────────────────────────────────────────────────────────

    public static async Task PumpMultiOperatorAsync<TIn, TOut>(
        MultiOperatorNode<TIn, TOut> node,
        GraphRun run
    )
        where TIn : class, IRefCounted
        where TOut : class, IRefCounted
    {
        var ct = run.Token;
        var input = RequireConnected(node.Input);
        var outputs = node.Output.Writers;

        try
        {
            while (await input.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (input.TryRead(out var item))
                {
                    try
                    {
                        await foreach (
                            var output in node.Body(item, ct).WithCancellation(ct).ConfigureAwait(false)
                        )
                        {
                            var fwd = ForwardAsync(output, outputs, ct);
                            if (!fwd.IsCompletedSuccessfully)
                                await fwd.ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (FaultRules.IsCancellation(ex, ct.IsCancellationRequested))
                    {
                        item.Dispose();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        item.Dispose();
                        if (node.OnError == FailureResponse.Propagate)
                        {
                            run.Fault(node, ex);
                            throw;
                        }
                        run.Discarded(node, ex);
                        continue;
                    }

                    item.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            run.Ended(node, ex);
            throw;
        }
        finally
        {
            await DrainUntilCompletedAsync(input).ConfigureAwait(false);
            foreach (var edge in outputs)
                edge.Writer.TryComplete();
            await RunCleanupAsync(node.Cleanup).ConfigureAwait(false);
        }
    }

    // ─────────────────────────────────────────────────────────────
    // Sink
    // ─────────────────────────────────────────────────────────────

    public static async Task PumpSinkAsync<TIn>(SinkNode<TIn> node, GraphRun run)
        where TIn : class, IRefCounted
    {
        var ct = run.Token;
        var input = RequireConnected(node.Input);

        try
        {
            while (await input.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (input.TryRead(out var item))
                {
                    try
                    {
                        var vt = node.Body(item, ct);
                        if (!vt.IsCompletedSuccessfully)
                            await vt.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (FaultRules.IsCancellation(ex, ct.IsCancellationRequested))
                    {
                        item.Dispose();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        item.Dispose();
                        if (node.OnError == FailureResponse.Propagate)
                        {
                            run.Fault(node, ex);
                            throw;
                        }
                        run.Discarded(node, ex);
                        continue;
                    }
                    item.Dispose();
                }
            }
            if (!ct.IsCancellationRequested)
                node.OnInputCompleted?.Invoke();
        }
        catch (Exception ex)
        {
            run.Ended(node, ex);
            throw;
        }
        finally
        {
            await DrainUntilCompletedAsync(input).ConfigureAwait(false);
        }
    }

    // ─────────────────────────────────────────────────────────────
    // Sync join (2→0..1, primary-driven)
    // ─────────────────────────────────────────────────────────────

    public static async Task PumpSyncJoinAsync<TPrimary, TSecondary, TOut>(
        SyncJoinNode<TPrimary, TSecondary, TOut> node,
        GraphRun run
    )
        where TPrimary : class, IRefCounted
        where TSecondary : class, IRefCounted
        where TOut : class, IRefCounted
    {
        var ct = run.Token;
        var primary = RequireConnected(node.Primary);
        var secondary = RequireConnected(node.Secondary);
        var outputs = node.Output.Writers;
        var retained = node.Retained;

        // The pump's teardown clears the window, so a run starts with an empty one. Cleared here
        // as well because a run that never reached that teardown — a graph abandoned mid-run —
        // must not leave its secondaries to match the next run's primaries.
        retained.Clear();

        // After primary EOS the secondary loop keeps reading, but discards
        // instead of admitting. It must keep reading: a secondary upstream with
        // more pending items than the edge's free capacity blocks in WriteAsync
        // forever if nobody drains it, and Graph.RunAsync would never return.
        // Cancelling the run here instead would be wrong the other way — the
        // join sits on one branch, and video EOS is not audio EOS.
        //
        // A finite secondary therefore completes its writer and ends this loop
        // on its own. An unbounded one (a live camera) keeps it alive until the
        // graph token fires, which is the same deal every consumer of an
        // unbounded source gets.
        var primaryDone = false;

        // Cancelled when the primary ends. A secondary held on the lead bound waits on
        // this, because after EOS no primary will advance to release it, and the drain
        // below has to reach the rest of the edge.
        using var primaryEnded = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var secondaryLoop = Task.Run(
            async () =>
            {
                // The secondary's own timeline, followed on its own: the two inputs need not come
                // from one player, so neither is compared with the other (ADR-0084).
                var secondaryTimeline = default(TimelineFollower);
                try
                {
                    while (await secondary.WaitToReadAsync(ct).ConfigureAwait(false))
                    {
                        while (secondary.TryRead(out var item))
                        {
                            if (Volatile.Read(ref primaryDone))
                            {
                                item.Dispose();
                                continue;
                            }

                            try
                            {
                                // The constructor refuses a frame-typed secondary without a lead;
                                // this catches a frame arriving through a broader declared type.
                                node.ThrowIfFrameWithoutLead(item);

                                var (from, to) = node.Keys.SecondaryInterval(item);

                                // A new timeline on the secondary: what the window holds is from the
                                // one it left.
                                var timeline = node.Keys.TimelineOfSecondary(item);
                                if (secondaryTimeline.Step(timeline) == TimelineStep.NewTimeline)
                                    retained.ReleaseEntries();
                                secondaryTimeline = secondaryTimeline.Follow(timeline);

                                // Past MaxLead, or at MaxRetained with every entry still a
                                // candidate, stop reading the edge until the primary catches
                                // up. The edge fills, and its overflow policy decides what the
                                // producer does.
                                while (
                                    retained.TryAdmit(
                                        item,
                                        from,
                                        to,
                                        node.Window,
                                        node.MaxLead,
                                        node.MaxRetained,
                                        node.MatchPolicy,
                                        node.MaxStaleness
                                    ) is { } room
                                )
                                    await room.WaitAsync(primaryEnded.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException held)
                                when (held.CancellationToken == primaryEnded.Token)
                            {
                                // Held when the primary ended or the graph tore down. The
                                // window never took it. After EOS the loop carries on
                                // discarding; on teardown it exits. Matched on the wait's own
                                // token, so a key selector's own cancellation is not taken
                                // for this one.
                                item.Dispose();
                                if (ct.IsCancellationRequested)
                                    throw;
                            }
                            catch (Exception ex)
                                when (FaultRules.IsCancellation(ex, ct.IsCancellationRequested))
                            {
                                item.Dispose();
                                throw;
                            }
                            catch (Exception ex)
                            {
                                // The key selector or the frame check threw. The window
                                // never took ownership, so this ref is still ours.
                                item.Dispose();
                                if (node.OnError == FailureResponse.Propagate)
                                {
                                    // Record, and so cancel, at the fault site. Deferring
                                    // to the primary's exit means "never" while the
                                    // primary is live: nobody reads this edge any more,
                                    // so its upstream blocks once the edge fills, and the
                                    // join emits every primary unmatched in the meantime.
                                    run.Fault(node, ex);
                                    return;
                                }
                                run.Discarded(node, ex);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    // The graph tearing down, or a fault outside the key selector, which
                    // is the join's whatever its failure response.
                    run.Ended(node, ex);
                }
            },
            CancellationToken.None
        );

        // The primary's timeline. A new one releases the secondary window; one it continues is not
        // judged by its time (ADR-0084, decision 5).
        var primaryTimeline = default(TimelineFollower);
        try
        {
            while (await primary.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (primary.TryRead(out var item))
                {
                    TSecondary? match;
                    try
                    {
                        var t = node.Keys.PrimaryTime(item);
                        var timeline = node.Keys.TimelineOfPrimary(item);
                        var step = primaryTimeline.Step(timeline);
                        primaryTimeline = primaryTimeline.Follow(timeline);
                        match = retained.AdvanceAndMatch(
                            t,
                            node.MatchPolicy,
                            node.Window,
                            node.MaxStaleness,
                            step
                        );
                    }
                    catch (Exception ex) when (FaultRules.IsCancellation(ex, ct.IsCancellationRequested))
                    {
                        item.Dispose();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        item.Dispose();
                        if (node.OnError == FailureResponse.Propagate)
                        {
                            run.Fault(node, ex);
                            throw;
                        }
                        run.Discarded(node, ex);
                        continue;
                    }

                    TOut? result;
                    try
                    {
                        var vt = node.Body(item, match, ct);
                        result = vt.IsCompletedSuccessfully
                            ? vt.Result
                            : await vt.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (FaultRules.IsCancellation(ex, ct.IsCancellationRequested))
                    {
                        item.Dispose();
                        match?.Dispose();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        item.Dispose();
                        match?.Dispose();
                        if (node.OnError == FailureResponse.Propagate)
                        {
                            run.Fault(node, ex);
                            throw;
                        }
                        run.Discarded(node, ex);
                        continue;
                    }

                    // Pass-through applies to either input: a body may return the
                    // primary, or the secondary, and the substrate then forwards
                    // that same ref instead of releasing it here. Every other input
                    // ref is released, including the second of two refs on one
                    // instance: when a fork feeds the same item to both inputs, the
                    // primary and the match are one object, and only one of its two
                    // refs goes downstream (ADR-0080, decision 3).
                    bool forwarded = false;
                    if (match is not null)
                    {
                        if (ReferenceEquals(match, result))
                            forwarded = true;
                        else
                            match.Dispose();
                    }
                    if (!forwarded && ReferenceEquals(item, result))
                        forwarded = true;
                    else
                        item.Dispose();

                    if (result is null)
                        continue;

                    var fwd = ForwardAsync(result, outputs, ct);
                    if (!fwd.IsCompletedSuccessfully)
                        await fwd.ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            // A cancellation, including the one a secondary fault requested, which the run
            // already holds; or a fault of the primary side, recorded before the teardown below.
            run.Ended(node, ex);
            throw;
        }
        finally
        {
            // Flip the secondary loop to discard-only, then let it run to the
            // secondary's own EOS (or graph cancellation). Completing the
            // output first would be premature: downstream EOS is signalled
            // below, once nothing else can be emitted.
            Volatile.Write(ref primaryDone, true);
            primaryEnded.Cancel();
            try
            {
                await secondaryLoop.ConfigureAwait(false);
            }
            catch
            {
                // Best-effort. The secondary loop records its own fault in the run, which is
                // where the graph surfaces it from.
            }

            // The secondary loop exits early on teardown, and a lead bound can leave
            // the edge full when it does. Whatever is still on it is ours to dispose.
            await DrainUntilCompletedAsync(secondary).ConfigureAwait(false);
            await DrainUntilCompletedAsync(primary).ConfigureAwait(false);
            retained.Clear();

            foreach (var edge in outputs)
                edge.Writer.TryComplete();
        }
    }

    // ─────────────────────────────────────────────────────────────
    // Merge (N→1 fan-in)
    // ─────────────────────────────────────────────────────────────

    public static async Task PumpMergeAsync<T>(MergeNode<T> node, GraphRun run)
        where T : class, IRefCounted
    {
        var ct = run.Token;
        var outputs = node.Output.Writers;
        var connected = new List<System.Threading.Channels.ChannelReader<T>>(node.Inputs.Count);
        for (int i = 0; i < node.Inputs.Count; i++)
        {
            if (node.Inputs[i].Reader is { } reader)
                connected.Add(reader);
        }

        if (connected.Count == 0)
        {
            foreach (var edge in outputs)
                edge.Writer.TryComplete();
            return;
        }

        // Serializes multi-input forwarding onto Output's SingleWriter channels without altering
        // single-writer channel guarantees on downstream edges.
        using var writeGate = new SemaphoreSlim(1, 1);

        async Task PumpInputAsync(System.Threading.Channels.ChannelReader<T> input)
        {
            try
            {
                while (await input.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    while (input.TryRead(out var item))
                    {
                        try
                        {
                            await writeGate.WaitAsync(ct).ConfigureAwait(false);
                        }
                        catch
                        {
                            item.Dispose();
                            throw;
                        }
                        try
                        {
                            var fwd = ForwardAsync(item, outputs, ct);
                            if (!fwd.IsCompletedSuccessfully)
                                await fwd.ConfigureAwait(false);
                        }
                        catch
                        {
                            // ForwardAsync already disposed or transferred item on error.
                            throw;
                        }
                        finally
                        {
                            writeGate.Release();
                        }
                    }
                }
            }
            catch (Exception ex) when (FaultRules.IsCancellation(ex, ct.IsCancellationRequested))
            {
                run.Ended(node, ex);
                throw;
            }
            catch (Exception ex)
            {
                run.Fault(node, ex);
                throw;
            }
            finally
            {
                await DrainUntilCompletedAsync(input).ConfigureAwait(false);
            }
        }

        try
        {
            var tasks = new Task[connected.Count];
            for (int i = 0; i < connected.Count; i++)
                tasks[i] = PumpInputAsync(connected[i]);
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            foreach (var edge in outputs)
                edge.Writer.TryComplete();
        }
    }

    // ─────────────────────────────────────────────────────────────
    // Batch (N→0..1)
    // ─────────────────────────────────────────────────────────────

    public static async Task PumpBatchAsync<TIn, TOut>(BatchNode<TIn, TOut> node, GraphRun run)
        where TIn : class, IRefCounted
        where TOut : class, IRefCounted
    {
        var ct = run.Token;
        var input = RequireConnected(node.Input);
        var outputs = node.Output.Writers;
        var batch = new List<TIn>(node.BatchSize);

        async ValueTask FlushAsync()
        {
            if (batch.Count == 0)
                return;

            TOut? result;
            try
            {
                var vt = node.Body(batch, ct);
                result = vt.IsCompletedSuccessfully
                    ? vt.Result
                    : await vt.ConfigureAwait(false);
            }
            catch (Exception ex) when (FaultRules.IsCancellation(ex, ct.IsCancellationRequested))
            {
                for (int i = 0; i < batch.Count; i++)
                    batch[i].Dispose();
                batch.Clear();
                throw;
            }
            catch (Exception ex)
            {
                for (int i = 0; i < batch.Count; i++)
                    batch[i].Dispose();
                batch.Clear();
                if (node.OnError == FailureResponse.Propagate)
                {
                    run.Fault(node, ex);
                    throw;
                }
                run.Discarded(node, ex);
                return;
            }

            bool forwarded = false;
            for (int i = 0; i < batch.Count; i++)
            {
                var item = batch[i];
                if (!forwarded && ReferenceEquals(item, result))
                    forwarded = true;
                else
                    item.Dispose();
            }
            batch.Clear();

            if (result is null)
                return;

            var fwd = ForwardAsync(result, outputs, ct);
            if (!fwd.IsCompletedSuccessfully)
                await fwd.ConfigureAwait(false);
        }

        try
        {
            while (await input.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (input.TryRead(out var item))
                {
                    batch.Add(item);
                    if (batch.Count >= node.BatchSize)
                        await FlushAsync().ConfigureAwait(false);
                }
            }

            await FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            run.Ended(node, ex);
            throw;
        }
        finally
        {
            for (int i = 0; i < batch.Count; i++)
                batch[i].Dispose();
            batch.Clear();
            await DrainUntilCompletedAsync(input).ConfigureAwait(false);
            foreach (var edge in outputs)
                edge.Writer.TryComplete();
            await RunCleanupAsync(node.Cleanup).ConfigureAwait(false);
        }
    }

    // ─────────────────────────────────────────────────────────────
    // Shared infrastructure
    // ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Distributes one upstream item across all outgoing branches. The first branch takes the
    /// incoming reference and every other branch an <c>AddRef</c> of it, which returns the same
    /// instance (ADR-0080), so every branch holds the one item.
    /// </summary>
    private static ValueTask ForwardAsync<T>(
        T item,
        List<OutputEdge<T>> outputs,
        CancellationToken ct
    )
        where T : class, IRefCounted
    {
        int count = outputs.Count;
        if (count == 0)
        {
            item.Dispose();
            return ValueTask.CompletedTask;
        }

        // Fast path for the common 1->1 edge: zero AddRef, zero async state machine on sync write.
        if (count == 1)
        {
            var writer = outputs[0].Writer;
            return writer.TryWriteOwned(item, ct)
                ? ValueTask.CompletedTask
                : WriteOrDisposeAsync(writer, item, ct);
        }

        // Take every branch's reference before any write. A branch that is written first and
        // read at once releases its reference, which must not be the last one while a later
        // branch still has to be written. If an AddRef throws, nothing has been written: release
        // the references taken so far and the incoming one, and rethrow.
        int taken = 0;
        try
        {
            for (; taken < count - 1; taken++)
                item.AddRef();
        }
        catch
        {
            for (int i = 0; i <= taken; i++)
                item.Dispose();
            throw;
        }

        // Fast path for 1->N fan-out: allocate slow-write list only if at least one branch cannot
        // take the item synchronously (backpressured, closed, or cancelled).
        List<Task>? slow = null;
        for (int i = 0; i < count; i++)
        {
            var writer = outputs[i].Writer;
            if (!writer.TryWriteOwned(item, ct))
            {
                var vt = WriteOrDisposeAsync(writer, item, ct);
                if (!vt.IsCompletedSuccessfully)
                {
                    slow ??= new List<Task>(count - i);
                    slow.Add(vt.AsTask());
                }
            }
        }

        return slow is null ? ValueTask.CompletedTask : new ValueTask(Task.WhenAll(slow));
    }

    private static async ValueTask WriteOrDisposeAsync<T>(
        ChannelWriter<T> writer,
        T item,
        CancellationToken ct
    )
        where T : class, IRefCounted
    {
        try
        {
            await writer.WriteOwnedAsync(item, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            item.Dispose();
        }
        catch (OperationCanceledException)
        {
            item.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Async-drains a channel reader until upstream signals completion.
    /// Uses <see cref="CancellationToken.None"/> so the drain itself
    /// isn't short-circuited by a cancelled graph; upstream's pump
    /// (cancelled separately) will complete its writer, ending the
    /// drain naturally.
    /// </summary>
    private static async Task DrainUntilCompletedAsync<T>(ChannelReader<T> reader)
        where T : class, IRefCounted
    {
        try
        {
            while (reader.TryRead(out var item))
                item.Dispose();

            while (await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (reader.TryRead(out var item))
                    item.Dispose();
            }
        }
        catch
        {
            // Best-effort cleanup. Swallow secondary exceptions so the
            // primary cause surfaces.
        }
    }

    private static ChannelReader<T> RequireConnected<T>(InputPort<T> port)
        where T : class, IRefCounted =>
        port.Reader
        ?? throw new InvalidOperationException(
            $"Input port '{port.Owner.Id}/{port.Name}' has no upstream edge connected."
        );
}

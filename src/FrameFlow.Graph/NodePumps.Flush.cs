// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph.Core;

namespace FrameFlow.Graph;

internal static partial class NodePumps
{
    /// <summary>
    /// Runs an operator's optional end-of-input flush after its read loop exits cleanly, before
    /// outputs are completed and before <see cref="RunCleanupAsync"/> runs.
    /// </summary>
    private static async ValueTask FlushOnInputCompletedAsync<TOut>(
        INode node,
        Func<CancellationToken, IAsyncEnumerable<TOut>>? onInputCompleted,
        FailureResponse onError,
        List<OutputEdge<TOut>> outputs,
        GraphRun run,
        CancellationToken ct
    )
        where TOut : class, IRefCounted
    {
        if (onInputCompleted is null || ct.IsCancellationRequested)
            return;

        try
        {
            await foreach (
                var output in onInputCompleted(ct).WithCancellation(ct).ConfigureAwait(false)
            )
            {
                var fwd = ForwardAsync(output, outputs, ct);
                if (!fwd.IsCompletedSuccessfully)
                    await fwd.ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (FaultRules.IsCancellation(ex, ct.IsCancellationRequested))
        {
            throw;
        }
        catch (Exception ex)
        {
            if (onError == FailureResponse.Propagate)
            {
                run.Fault(node, ex);
                throw;
            }
            run.Discarded(node, ex);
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
}

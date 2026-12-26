// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Graph;

/// <summary>
/// Batches consecutive input items into chunks of up to <see cref="BatchSize"/> and invokes a
/// batch transform to emit zero or one output item per chunk. Any partial trailing batch is
/// flushed on end-of-stream.
/// </summary>
/// <remarks>
/// <para>
/// Declares <see cref="FrameHolding.AtMost(int, bool, int?)"/> with both <c>maxHeld</c> and
/// <c>framesPerOutputItem</c> set to <see cref="BatchSize"/> by default so ADR-0081 frame budgets
/// stay exact even downstream of the batch boundary.
/// </para>
/// <para>
/// The node owns every input item in the slice passed to the batch transform and disposes any
/// input not returned as the output (by reference identity). The transform must not retain the
/// passed list after returning.
/// </para>
/// </remarks>
public sealed class BatchNode<TIn, TOut> : IPumpableNode, IDeclaresHolding, IDeclaresDomains
    where TIn : class, IRefCounted
    where TOut : class, IRefCounted
{
    public string Id { get; }
    public int BatchSize { get; }
    public FailureResponse OnError { get; }
    public Func<IReadOnlyList<TIn>, CancellationToken, ValueTask<TOut?>> Body { get; }
    public InputPort<TIn> Input { get; }
    public OutputPort<TOut> Output { get; }
    public FrameHolding Holding { get; }
    public FrameDomainRule Domains { get; }
    internal FrameDomainRule? DeclaredDomains { get; }
    public Func<ValueTask>? Cleanup { get; }

    public BatchNode(
        string id,
        int batchSize,
        Func<IReadOnlyList<TIn>, CancellationToken, ValueTask<TOut?>> body,
        bool forwardsStorage = true,
        FailureResponse onError = FailureResponse.Propagate,
        FrameDomainRule? domains = null,
        Func<ValueTask>? cleanup = null
    )
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentNullException.ThrowIfNull(body);
        Id = id;
        BatchSize = batchSize;
        Body = body;
        OnError = onError;
        Holding = FrameHolding.AtMost(batchSize, forwardsStorage, framesPerOutputItem: batchSize);
        DeclaredDomains = domains;
        Domains = domains ?? FrameDomainRule.Any;
        Cleanup = cleanup;
        Input = new InputPort<TIn>(this, "input");
        Output = new OutputPort<TOut>(this, "output");
    }

    FrameHolding IDeclaresHolding.HoldingAt(IPort input) => Holding;

    FrameDomainRule? IDeclaresDomains.DomainsAt(IPort input) => DeclaredDomains;

    Task IPumpableNode.RunPumpAsync(GraphRun run) => NodePumps.PumpBatchAsync(this, run);
}

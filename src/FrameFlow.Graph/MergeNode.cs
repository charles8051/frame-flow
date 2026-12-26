// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Graph;

/// <summary>
/// N-to-1 fan-in node: reads from multiple <see cref="InputPort{T}"/>s concurrently and forwards
/// every received item onto its single <see cref="Output"/> port. Outputs complete only after all
/// connected inputs reach end-of-stream.
/// </summary>
/// <remarks>
/// Because <see cref="InputPort{T}"/> accepts exactly one upstream edge, <see cref="MergeNode{T}"/>
/// exposes an explicit list of <see cref="Inputs"/> (one per upstream branch). Every connected
/// input is drained fairly with zero extra reference-count increments: ownership transfers straight
/// from each upstream edge to <see cref="Output"/>.
/// </remarks>
public sealed class MergeNode<T> : IPumpableNode, IDeclaresHolding, IDeclaresDomains
    where T : class, IRefCounted
{
    public string Id { get; }
    public FailureResponse OnError { get; }
    public IReadOnlyList<InputPort<T>> Inputs { get; }
    public OutputPort<T> Output { get; }
    public FrameHolding Holding { get; }
    public FrameDomainRule Domains { get; }
    internal FrameDomainRule? DeclaredDomains { get; }

    public MergeNode(
        string id,
        int inputCount,
        FailureResponse onError = FailureResponse.Propagate,
        FrameHolding? holding = null,
        FrameDomainRule? domains = null
    )
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentOutOfRangeException.ThrowIfLessThan(inputCount, 2);
        Id = id;
        OnError = onError;
        Holding = holding ?? FrameHolding.InFlight;
        DeclaredDomains = domains;
        Domains = domains ?? FrameDomainRule.Any;

        var inputs = new InputPort<T>[inputCount];
        for (int i = 0; i < inputCount; i++)
            inputs[i] = new InputPort<T>(this, $"input[{i}]");
        Inputs = inputs;
        Output = new OutputPort<T>(this, "output");
    }

    FrameHolding IDeclaresHolding.HoldingAt(IPort input) => Holding;

    FrameDomainRule? IDeclaresDomains.DomainsAt(IPort input) => DeclaredDomains;

    Task IPumpableNode.RunPumpAsync(GraphRun run) => NodePumps.PumpMergeAsync(this, run);
}

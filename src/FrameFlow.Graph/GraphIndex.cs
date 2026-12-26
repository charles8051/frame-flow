// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Graph;

/// <summary>
/// Precomputed adjacency index over a graph's <see cref="EdgeSpec"/> list so topology, budget,
/// and memory-domain walks run in O(V + E) instead of rescanning every edge per port.
/// </summary>
internal sealed class GraphIndex
{
    private readonly Dictionary<IPort, List<EdgeSpec>> _byFrom = new();
    private readonly Dictionary<IPort, List<EdgeSpec>> _byTo = new();
    private readonly Dictionary<INode, List<EdgeSpec>> _outgoingByOwner = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<INode, List<EdgeSpec>> _incomingByOwner = new(ReferenceEqualityComparer.Instance);

    public IReadOnlyList<EdgeSpec> Edges { get; }

    public GraphIndex(IReadOnlyList<EdgeSpec> edges)
    {
        Edges = edges;
        for (int i = 0; i < edges.Count; i++)
        {
            var e = edges[i];
            Add(_byFrom, e.From, e);
            Add(_byTo, e.To, e);
            Add(_outgoingByOwner, e.From.Owner, e);
            Add(_incomingByOwner, e.To.Owner, e);
        }
    }

    public IReadOnlyList<EdgeSpec> OutgoingFrom(IPort port) =>
        _byFrom.TryGetValue(port, out var list) ? list : [];

    public IReadOnlyList<EdgeSpec> IncomingTo(IPort port) =>
        _byTo.TryGetValue(port, out var list) ? list : [];

    public IReadOnlyList<EdgeSpec> OutgoingFrom(INode node) =>
        _outgoingByOwner.TryGetValue(node, out var list) ? list : [];

    public IReadOnlyList<EdgeSpec> IncomingTo(INode node) =>
        _incomingByOwner.TryGetValue(node, out var list) ? list : [];

    private static void Add<TKey>(Dictionary<TKey, List<EdgeSpec>> map, TKey key, EdgeSpec edge)
        where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<EdgeSpec>(2);
            map[key] = list;
        }
        list.Add(edge);
    }
}

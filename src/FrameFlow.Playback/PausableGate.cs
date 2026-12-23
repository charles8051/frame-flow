// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Graph;
using FrameFlow.Media;

namespace FrameFlow.Playback;

/// <summary>
/// A 1→1 substrate operator that pauses item flow without cancelling
/// upstream. When the gate is open, items pass through synchronously;
/// when closed, the operator awaits the gate before forwarding,
/// causing the downstream sink pump to idle and the upstream source
/// to backpressure naturally (the bounded edge buffer fills, then the
/// upstream's <see cref="FrameFlow.Graph.SourceNode{TOut}"/>
/// body call blocks on the channel write).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> The first cut of
/// <see cref="SubstrateSession"/> implemented pause/resume by
/// cancelling the entire graph CTS and rebuilding the graph on
/// resume. That works for in-memory test stubs but native-faults on
/// real FFmpeg decoders — the codec context is left in an unstable
/// state by cancel-mid-decode and the next decode call faults the
/// host. The pausable gate keeps the decoder running (and the demux
/// pump feeding it) but parks the data on the sink-side of the
/// gate; nothing gets cancelled mid-decode.
/// </para>
/// <para>
/// <b>Why not put this in <c>FrameFlow.Graph</c>.</b> The
/// gate is fully generic over <c>T : class, IRefCounted</c> and would
/// fit in the substrate. It lives here for now because (a) it's
/// only used by the playback controller and (b) keeping playback-
/// specific shapes out of the substrate matches the Phase-0 minimum-
/// primitive-set philosophy until a second consumer shows up.
/// Promotable to the substrate later without a public-surface change.
/// </para>
/// <para>
/// <b>One value decides.</b> What the gate does and the signal of its next change are one
/// reference, swapped whole. An item reads it once, and again after each change, so one that waited
/// while the gate was shut takes what the gate does now, not what woke it: a gate opened and shut
/// again lets nothing out, and an item that a gate has begun to release never passes it.
/// </para>
/// </remarks>
public sealed class PausableGate<T>
    where T : class, IRefCounted
{
    private enum Mode
    {
        Closed,
        Open,
        Releasing,
    }

    private sealed class State(Mode mode)
    {
        public Mode Mode { get; } = mode;

        public TaskCompletionSource Changed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private State _state;

    /// <summary>
    /// Creates a gate in the given initial state.
    /// </summary>
    /// <param name="initiallyOpen">
    /// When <see langword="true"/>, items pass through immediately
    /// until <see cref="Close"/> is called. When <see langword="false"/>,
    /// items block at the gate until <see cref="Open"/> is called.
    /// </param>
    public PausableGate(bool initiallyOpen = true)
    {
        _state = new State(initiallyOpen ? Mode.Open : Mode.Closed);
    }

    /// <summary>Whether the gate is currently open (items pass through).</summary>
    public bool IsOpen => Volatile.Read(ref _state).Mode == Mode.Open;

    /// <summary>Opens the gate. Any items blocked at the gate proceed.</summary>
    public void Open() => Set(Mode.Open);

    /// <summary>
    /// Closes the gate. Subsequent items block at the gate until
    /// <see cref="Open"/> is called.
    /// </summary>
    public void Close() => Set(Mode.Closed);

    /// <summary>
    /// Has the gate release every item that reaches it, and any blocked at it, rather than pass it on,
    /// until <see cref="Open"/> or <see cref="Close"/> is called.
    /// </summary>
    internal void Release() => Set(Mode.Releasing);

    private void Set(Mode mode)
    {
        if (Volatile.Read(ref _state).Mode != mode)
            Interlocked.Exchange(ref _state, new State(mode)).Changed.TrySetResult();
    }

    /// <summary>
    /// Builds the substrate operator node that gates items through
    /// this gate. Use one node per stream (i.e. one gate instance per
    /// video / audio stream pair); a single gate instance can be the
    /// source of multiple operator nodes for fan-out patterns.
    /// </summary>
    /// <param name="id">Node id for graph diagnostics.</param>
    public OperatorNode<T, T> AsOperator(string id) =>
        new(
            id,
            async (item, ct) =>
            {
                // Wait until the gate opens (or cancellation aborts the
                // wait). The substrate ensures the item is disposed by
                // the standard 1→1 ownership protocol, also when it is
                // dropped by returning null — we don't touch refcounts
                // here; the item is just held until the gate changes.
                while (true)
                {
                    var state = Volatile.Read(ref _state);
                    switch (state.Mode)
                    {
                        case Mode.Open:
                            return item;
                        case Mode.Releasing:
                            return null;
                        default:
                            await state.Changed.Task.WaitAsync(ct).ConfigureAwait(false);
                            break;
                    }
                }
            },
            // One item, however long the gate stays shut.
            holding: FrameHolding.InFlight,
            // Passes the item on untouched, so it takes a frame in either memory domain (#294).
            domains: FrameDomainRule.Any
        );
}

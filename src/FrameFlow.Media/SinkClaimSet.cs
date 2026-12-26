// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.CompilerServices;

namespace FrameFlow.Media;

/// <summary>
/// The claims one claimant holds on several sinks, taken all or none in one process-wide claim
/// order (ADR-0085, decisions 6 and 8). Disposing it releases them all.
/// </summary>
/// <remarks>
/// The controller factories and the pass builder claim a build's video and audio sinks through it,
/// and <see cref="FanOutVideoSink"/> claims its targets through it when it is claimed itself.
/// It replaces each <see cref="IClaimForwardingSink"/> with its targets, flattened through nested
/// ones, assigns each distinct sink identity a process-unique order via
/// <see cref="ConditionalWeakTable{TKey, TValue}"/>, and takes what remains in that order (#803).
/// So two builds racing for overlapping sets cannot both fail, a sink reached twice is claimed once,
/// and no caller-supplied order can collide or drop a claim.
/// </remarks>
internal sealed class SinkClaimSet : IDisposable
{
    private static long s_lastOrder;
    private static readonly ConditionalWeakTable<IClaimableSink, ClaimOrderBox> s_orders = new();

    private sealed class ClaimOrderBox(long value)
    {
        public long Value { get; } = value;
    }

    private static long OrderOf(IClaimableSink sink) =>
        s_orders.GetValue(sink, static _ => new ClaimOrderBox(Interlocked.Increment(ref s_lastOrder))).Value;

    private readonly IDisposable[] _leases;

    private SinkClaimSet(IDisposable[] leases) => _leases = leases;

    /// <summary>
    /// Tries to claim every sink in <paramref name="sinks"/> for <paramref name="claimant"/>,
    /// without waiting, in their claim order.
    /// </summary>
    /// <param name="sinks">
    /// The sinks to claim. A forwarding sink stands for its targets. A sink that appears twice, or
    /// two that share a claim order, are claimed once.
    /// </param>
    /// <param name="claimant">Who claims them.</param>
    /// <param name="held">
    /// When the claim fails, the first sink in the claim order that another claimant held, which is
    /// never a forwarding sink; otherwise <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The claims on all of them, or <see langword="null"/> when one was held, in which case none
    /// of them is claimed.
    /// </returns>
    /// <exception cref="ObjectDisposedException">
    /// One of them is disposed. None of them is claimed.
    /// </exception>
    public static SinkClaimSet? TryClaim(
        IEnumerable<IClaimableSink> sinks,
        string claimant,
        out IClaimableSink? held
    )
    {
        ArgumentNullException.ThrowIfNull(sinks);

        var leases = new List<IDisposable>();
        try
        {
            foreach (var sink in InClaimOrder(sinks))
            {
                if (sink.TryClaim(claimant) is not { } lease)
                {
                    held = sink;
                    ReleaseInReverse(leases);
                    return null;
                }
                leases.Add(lease);
            }
        }
        catch
        {
            ReleaseInReverse(leases);
            throw;
        }

        held = null;
        return new SinkClaimSet([.. leases]);
    }

    /// <summary>
    /// The sinks <see cref="TryClaim"/> takes for <paramref name="sinks"/>, in the order it takes
    /// them: each forwarding sink replaced by its targets, flattened, deduplicated by reference
    /// identity, and sorted by the library-assigned claim order.
    /// </summary>
    internal static IReadOnlyList<IClaimableSink> InClaimOrder(IEnumerable<IClaimableSink> sinks) =>
        [
            .. Flattened(sinks)
                .Distinct(ReferenceEqualityComparer.Instance)
                .Cast<IClaimableSink>()
                .OrderBy(OrderOf),
        ];

    // A forwarding sink stands for the sinks it claims, through any number of nested ones.
    private static IEnumerable<IClaimableSink> Flattened(IEnumerable<IClaimableSink> sinks) =>
        sinks.SelectMany(sink =>
            sink is IClaimForwardingSink forwarding ? Flattened(forwarding.ClaimTargets) : [sink]
        );

    /// <summary>
    /// Releases every claim, last taken first. Safe from any thread; a second call does nothing,
    /// because each lease releases only once.
    /// </summary>
    public void Dispose() => ReleaseInReverse(_leases);

    // Releases each lease even if one before it throws, then rethrows the first failure.
    private static void ReleaseInReverse(IReadOnlyList<IDisposable> leases)
    {
        Exception? first = null;
        for (var i = leases.Count - 1; i >= 0; i--)
        {
            try
            {
                leases[i].Dispose();
            }
            catch (Exception ex)
            {
                first ??= ex;
            }
        }

        if (first is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
}

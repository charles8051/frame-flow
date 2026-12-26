using CsCheck;
using FrameFlow.Graph.Core;
using Xunit;

namespace FrameFlow.Graph.Tests;

public sealed class GraphCorePropertyTests
{
    [Fact]
    public void PresentedTimeline_PreservesHistoryAndIdempotenceInvariants()
    {
        var ids = Enumerable.Range(0, 8).Select(_ => TimelineId.Next()).ToArray();
        var genId = Gen.Int[0, ids.Length].Select(i => i == 0 ? TimelineId.None : ids[i - 1]);
        var genSeq = genId.Array[1, 40];
        var genCap = Gen.Int[1, 6];

        Gen.Select(genCap, genSeq).Sample((cap, seq) =>
        {
            var pt = new PresentedTimeline(cap);
            var modelLeft = new List<TimelineId>();
            var current = TimelineId.None;

            foreach (var id in seq)
            {
                var next = pt.Present(id);
                if (id == TimelineId.None || id == current)
                {
                    Assert.Same(pt, next);
                }
                else
                {
                    if (current != TimelineId.None)
                    {
                        modelLeft.Insert(0, current);
                        modelLeft.RemoveAll(x => x == id);
                        if (modelLeft.Count > cap)
                            modelLeft.RemoveRange(cap, modelLeft.Count - cap);
                    }
                    current = id;
                }
                pt = next;

                Assert.Equal(current, pt.Current);
                Assert.Equal(TimelineRelation.Current, pt.Classify(TimelineId.None));
                if (current != TimelineId.None)
                    Assert.Equal(TimelineRelation.Current, pt.Classify(current));
                foreach (var old in modelLeft)
                    Assert.Equal(TimelineRelation.Past, pt.Classify(old));
            }
        });
    }

    [Fact]
    public void TimelineFollower_AndSteps_AgreeAcrossAllSequences()
    {
        var ids = Enumerable.Range(0, 5).Select(_ => TimelineId.Next()).ToArray();
        var genId = Gen.Int[0, ids.Length].Select(i => i == 0 ? TimelineId.None : ids[i - 1]);

        genId.Array[1, 50].Sample(seq =>
        {
            var follower = default(TimelineFollower);
            foreach (var id in seq)
            {
                var step = follower.Step(id);
                var startsNew = follower.StartsNewTimeline(id);
                Assert.Equal(startsNew, step == TimelineStep.NewTimeline);
                if (id == TimelineId.None || follower.Current == TimelineId.None)
                    Assert.Equal(TimelineStep.Untracked, step);
                else if (id == follower.Current)
                    Assert.Equal(TimelineStep.Continues, step);

                var next = follower.Follow(id);
                Assert.Equal(id == TimelineId.None ? follower.Current : id, next.Current);
                follower = next;
            }
        });
    }

    [Fact]
    public void SecondaryCandidates_IsFresh_HandlesExtremeTimeSpansWithoutOverflow()
    {
        var extremeTicks = new[]
        {
            TimeSpan.MinValue.Ticks,
            TimeSpan.MinValue.Ticks + 1,
            -1_000_000_000L,
            0L,
            1_000_000_000L,
            TimeSpan.MaxValue.Ticks - 1,
            TimeSpan.MaxValue.Ticks,
        };
        var genTs = Gen.OneOf(
            Gen.Int[0, extremeTicks.Length - 1].Select(i => TimeSpan.FromTicks(extremeTicks[i])),
            Gen.Long[-10_000_000, 10_000_000].Select(TimeSpan.FromTicks)
        );
        var genMaxStale = Gen.OneOf(
            Gen.Const(TimeSpan.MaxValue),
            Gen.Const(TimeSpan.Zero),
            Gen.Long[0, 10_000_000].Select(TimeSpan.FromTicks)
        );

        Gen.Select(genTs, genTs, genMaxStale).Sample((a, b, maxStale) =>
        {
            var primary = a >= b ? a : b;
            var from = a >= b ? b : a;
            bool actual = SecondaryCandidates.IsFresh(primary, from, maxStale);
            bool expected = maxStale == TimeSpan.MaxValue
                || (Int128)primary.Ticks - from.Ticks <= maxStale.Ticks;
            Assert.Equal(expected, actual);
        });
    }

    [Fact]
    public void SecondaryCandidates_WriteMask_MatchesMaskForAllPolicies()
    {
        var genEntry = Gen.Select(Gen.Int[-100, 100], Gen.Int[0, 50])
            .Select(p => (From: TimeSpan.FromMilliseconds(p.Item1), To: TimeSpan.FromMilliseconds(p.Item1 + p.Item2)));
        var genEntries = genEntry.Array[0, 20].Select(arr => arr.OrderBy(e => e.From).ToArray());
        var genPrimary = Gen.Int[-120, 180].Select(i => TimeSpan.FromMilliseconds(i));
        var genPolicy = Gen.Enum<SyncMatch>();
        var genStale = Gen.OneOf(Gen.Const(TimeSpan.MaxValue), Gen.Int[0, 100].Select(i => TimeSpan.FromMilliseconds(i)));

        Gen.Select(genEntries, genPrimary, genPolicy, genStale).Sample((entries, primary, policy, stale) =>
        {
            var mask = SecondaryCandidates.Mask(entries, primary, policy, stale);
            Span<bool> span = stackalloc bool[entries.Length];
            span.Fill(true); // Simulate uninitialized stackalloc memory.
            SecondaryCandidates.WriteMask(entries, primary, policy, stale, span);
            Assert.True(mask.AsSpan().SequenceEqual(span));
        });
    }

    [Fact]
    public void SecondaryWindow_StatefulSequences_ConserveRefCountsAndBounds()
    {
        var genOp = Gen.Int[0, 4]; // 0:admit, 1:advance, 2:release, 3:clear
        var genTime = Gen.Int[0, 500].Select(i => TimeSpan.FromMilliseconds(i));
        var genPolicy = Gen.Enum<SyncMatch>();
        var genMaxRetained = Gen.Int[1, 8];

        Gen.Select(genPolicy, genMaxRetained, Gen.Select(genOp, genTime).Array[1, 40]).Sample((policy, maxRetained, ops) =>
        {
            var window = new SecondaryWindow<RefBox<int>>();
            int created = 0;
            int disposed = 0;
            var windowSpan = TimeSpan.FromMilliseconds(100);
            var maxStaleness = TimeSpan.FromMilliseconds(80);

            foreach (var (op, t) in ops)
            {
                switch (op)
                {
                    case 0:
                        created++;
                        var box = RefBox.Of(created, _ => disposed++);
                        var wait = window.TryAdmit(box, t, t + TimeSpan.FromMilliseconds(20), windowSpan, maxLead: null, maxRetained, policy, maxStaleness);
                        if (wait is not null)
                            box.Dispose();
                        break;
                    case 1:
                        var match = window.AdvanceAndMatch(t, policy, windowSpan, maxStaleness);
                        match?.Dispose();
                        break;
                    case 2:
                        window.ReleaseEntries();
                        break;
                    default:
                        window.Clear();
                        break;
                }
            }
            window.Clear();
            Assert.Equal(created, disposed);
        });
    }

    [Fact]
    public void TensorShape_LawsAndSpanCtorParity()
    {
        Gen.Int[0, 12].Array[1, 4].Sample(dims =>
        {
            var fromArray = new TensorShape(dims);
            var fromSpan = new TensorShape(dims.AsSpan());
            Assert.Equal(fromArray, fromSpan);
            Assert.Equal(fromArray.GetHashCode(), fromSpan.GetHashCode());
            Assert.Equal(dims.Length, fromSpan.Rank);

            long expectedElements = dims.Aggregate(1L, (acc, d) => acc * d);
            Assert.Equal(expectedElements, fromSpan.ElementCount);
            Assert.Equal(expectedElements * DType.Float32.ByteSize(), fromSpan.ByteCount(DType.Float32));
            if (dims.Contains(0))
                Assert.Equal(0, fromSpan.ElementCount);
        });
    }

    [Fact]
    public void RefCounting_ConformsForGeneratedAddRefReleaseSequences()
    {
        Gen.Bool.Array[1, 40].Sample(ops =>
        {
            int count = 1;
            var owner = new object();
            int releases = 0;

            foreach (var isAdd in ops)
            {
                if (count == 0)
                    break;
                if (isAdd)
                    RefCounting.AddRef(ref count, owner);
                else if (RefCounting.Release(ref count, owner))
                    releases++;
            }

            if (count > 0)
            {
                while (count > 0)
                {
                    if (RefCounting.Release(ref count, owner))
                        releases++;
                }
            }

            Assert.Equal(1, releases);
            Assert.Equal(0, count);
        });
    }

    [Fact]
    public void FrameBudgets_AndDomainChecks_AreEdgeOrderIndependent()
    {
        var genCaps = Gen.Int[1, 5].Array[3, 3];
        var candidateDomains = new[]
        {
            FrameMemoryDomains.Cpu,
            FrameMemoryDomains.D3D11,
            FrameMemoryDomains.D3D12,
            FrameMemoryDomains.Cpu | FrameMemoryDomains.D3D11,
            FrameMemoryDomains.Gpu,
        };
        var genDomains = Gen.Int[0, candidateDomains.Length - 1].Select(i => candidateDomains[i]);

        Gen.Select(genCaps, genDomains).Sample((caps, candidate) =>
        {
            var src = new SourceNode<RefBox<int>>("src", _ => ValueTask.FromResult<RefBox<int>?>(null));
            var opA = new OperatorNode<RefBox<int>, RefBox<int>>("a", (x, _) => ValueTask.FromResult<RefBox<int>?>(x), holding: FrameHolding.InFlight, domains: FrameDomainRule.Any);
            var opB = new OperatorNode<RefBox<int>, RefBox<int>>("b", (x, _) => ValueTask.FromResult<RefBox<int>?>(x), holding: FrameHolding.InFlight, domains: FrameDomainRule.Accepting(FrameMemoryDomains.Cpu | FrameMemoryDomains.D3D11));
            var sink = new SinkNode<RefBox<int>>("s", (_, _) => ValueTask.CompletedTask, holding: FrameHolding.InFlight, domains: FrameDomainRule.Accepting(FrameMemoryDomains.Cpu | FrameMemoryDomains.D3D11 | FrameMemoryDomains.D3D12));

            var e1 = new EdgeSpec(src.Output, opA.Input, true, caps[0]);
            var e2 = new EdgeSpec(src.Output, opB.Input, true, caps[1]);
            var e3 = new EdgeSpec(opA.Output, sink.Input, true, caps[2]);

            var forward = new[] { e1, e2, e3 };
            var reverse = new[] { e3, e2, e1 };

            Assert.Equal(FrameBudgets.For(src.Output, forward).Frames, FrameBudgets.For(src.Output, reverse).Frames);
            Assert.Equal(1 + caps[0] + caps[1] + caps[2] + 3, FrameBudgets.For(src.Output, forward).Frames);

            var accFwd = FrameDomainChecks.Accepted(src.Output, candidate, forward);
            var accRev = FrameDomainChecks.Accepted(src.Output, candidate, reverse);
            Assert.Equal(accFwd, accRev);

            // Single-bit distributivity: every bit in accepted passes alone, every excluded bit fails alone.
            for (int bit = 1; bit <= (int)FrameMemoryDomains.Any; bit <<= 1)
            {
                var d = (FrameMemoryDomains)bit & candidate;
                if (d == FrameMemoryDomains.None)
                    continue;
                bool ok = FrameDomainChecks.For(src.Output, d, forward) is null;
                Assert.Equal(ok, (accFwd & d) != FrameMemoryDomains.None);
            }
        });
    }
}

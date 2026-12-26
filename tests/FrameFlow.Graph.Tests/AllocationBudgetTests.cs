// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph.Core;
using Xunit;

namespace FrameFlow.Graph.Tests;

/// <summary>Deterministic allocation-budget assertions for FrameFlow.Graph hot paths.</summary>
public sealed class AllocationBudgetTests
{
    [Fact]
    public void SecondaryCandidates_WriteMask_AllocatesZeroBytes()
    {
        var entries = new (TimeSpan From, TimeSpan To)[]
        {
            (TimeSpan.FromMilliseconds(0), TimeSpan.FromMilliseconds(33)),
            (TimeSpan.FromMilliseconds(33), TimeSpan.FromMilliseconds(66)),
            (TimeSpan.FromMilliseconds(66), TimeSpan.FromMilliseconds(100)),
            (TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(133)),
        };
        var mask = new bool[entries.Length];
        var primary = TimeSpan.FromMilliseconds(70);

        // Warm up.
        SecondaryCandidates.WriteMask(entries, primary, SyncMatch.Within, TimeSpan.FromMilliseconds(50), mask);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
            SecondaryCandidates.WriteMask(entries, primary, SyncMatch.Within, TimeSpan.FromMilliseconds(50), mask);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void PresentedTimeline_SteadyStateSameId_AllocatesZeroBytes()
    {
        var id = TimelineId.Next();
        var timeline = new PresentedTimeline(4).Present(id);

        // Warm up.
        _ = timeline.Present(id);
        _ = timeline.Classify(id);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            var next = timeline.Present(id);
            _ = next.Classify(id);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }
}

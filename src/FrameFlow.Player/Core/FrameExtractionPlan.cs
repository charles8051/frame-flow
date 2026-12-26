// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Player.Core;

/// <summary>
/// Resolves optional target frame dimensions while preserving aspect ratio when only one axis is
/// supplied.
/// </summary>
internal static class FrameExtractionSizing
{
    public static (int Width, int Height) Resolve(
        int srcWidth,
        int srcHeight,
        int? targetWidth,
        int? targetHeight
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(srcWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(srcHeight);

        if (targetWidth is { } w && targetHeight is { } h)
            return (w, h);
        if (targetWidth is { } onlyW)
            return (onlyW, Math.Max(1, (int)Math.Round(srcHeight * (double)onlyW / srcWidth)));
        if (targetHeight is { } onlyH)
            return (Math.Max(1, (int)Math.Round(srcWidth * (double)onlyH / srcHeight)), onlyH);
        return (srcWidth, srcHeight);
    }
}

/// <summary>One requested extraction timestamp paired with its caller-supplied output index.</summary>
internal readonly record struct ExtractionTarget(int OriginalIndex, TimeSpan Timestamp);

/// <summary>A contiguous range of sorted targets satisfied by a single pass traversal.</summary>
internal readonly record struct ExtractionGroup(
    TimeSpan RangeStart,
    IReadOnlyList<ExtractionTarget> Targets
);

/// <summary>
/// Pure grouping planner that sorts caller timestamps and merges nearby targets into a single
/// decode pass so thumbnail strips avoid redundant seeks.
/// </summary>
internal static class FrameExtractionPlanner
{
    public static readonly TimeSpan DefaultGroupGap = TimeSpan.FromSeconds(2);

    public static IReadOnlyList<ExtractionGroup> PlanGroups(
        IReadOnlyList<TimeSpan> timestamps,
        TimeSpan maxGroupGap
    )
    {
        ArgumentNullException.ThrowIfNull(timestamps);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxGroupGap, TimeSpan.Zero);

        if (timestamps.Count == 0)
            return [];

        var sorted = new ExtractionTarget[timestamps.Count];
        for (var i = 0; i < timestamps.Count; i++)
        {
            var ts = timestamps[i];
            ArgumentOutOfRangeException.ThrowIfLessThan(ts, TimeSpan.Zero, nameof(timestamps));
            sorted[i] = new ExtractionTarget(i, ts);
        }

        Array.Sort(
            sorted,
            static (a, b) =>
            {
                var cmp = a.Timestamp.CompareTo(b.Timestamp);
                return cmp != 0 ? cmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
            }
        );

        var groups = new List<ExtractionGroup>();
        var current = new List<ExtractionTarget> { sorted[0] };
        for (var i = 1; i < sorted.Length; i++)
        {
            if (sorted[i].Timestamp - sorted[i - 1].Timestamp <= maxGroupGap)
            {
                current.Add(sorted[i]);
            }
            else
            {
                groups.Add(new ExtractionGroup(current[0].Timestamp, current));
                current = [sorted[i]];
            }
        }

        groups.Add(new ExtractionGroup(current[0].Timestamp, current));
        return groups;
    }
}

/// <summary>
/// Pure state machine matching decoded frame presentation timestamps against sorted
/// <see cref="ExtractionTarget"/> entries within a group.
/// </summary>
internal readonly record struct FrameCaptureState(
    IReadOnlyList<ExtractionTarget> Targets,
    int NextTargetIndex
)
{
    public (
        FrameCaptureState Next,
        int MatchedStartIndex,
        int MatchedCount,
        bool AllSatisfied
    ) Advance(TimeSpan pts)
    {
        var start = NextTargetIndex;
        var index = start;
        while (index < Targets.Count && pts >= Targets[index].Timestamp)
            index++;

        var count = index - start;
        var next = count == 0 ? this : new FrameCaptureState(Targets, index);
        return (next, start, count, index >= Targets.Count);
    }
}

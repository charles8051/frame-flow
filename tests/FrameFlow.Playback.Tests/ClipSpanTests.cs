// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Media;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// Unit and property tests for <see cref="ClipSpan"/>, <see cref="PlaylistItem.Clip"/>,
/// clip-bounded <see cref="LoopRestarted.ItemDuration"/> (#813), and clip-bounded loop-stall
/// evaluation (#666).
/// </summary>
public sealed class ClipSpanTests
{
    [Fact]
    public void EffectiveEnd_AndDuration_ClampToSourceDuration()
    {
        var source = TimeSpan.FromSeconds(120);
        var clip = new ClipSpan(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(17));
        Assert.Equal(TimeSpan.FromSeconds(17), clip.EffectiveEnd(source));
        Assert.Equal(TimeSpan.FromSeconds(7), clip.EffectiveDuration(source));

        var pastEnd = new ClipSpan(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(200));
        Assert.Equal(source, pastEnd.EffectiveEnd(source));
        Assert.Equal(TimeSpan.FromSeconds(110), pastEnd.EffectiveDuration(source));

        var openEnd = new ClipSpan(TimeSpan.FromSeconds(10), null);
        Assert.Equal(source, openEnd.EffectiveEnd(source));
        Assert.Equal(TimeSpan.FromSeconds(110), openEnd.EffectiveDuration(source));

        var unknownDuration = new ClipSpan(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(17));
        Assert.Equal(TimeSpan.FromSeconds(17), unknownDuration.EffectiveEnd(TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromSeconds(7), unknownDuration.EffectiveDuration(TimeSpan.Zero));

        var emptySpan = new ClipSpan(TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(20));
        Assert.Equal(TimeSpan.Zero, emptySpan.EffectiveDuration(source));
    }

    [Fact]
    public void EffectiveEnd_AndDuration_SatisfyBoundsForGeneratedInputs()
    {
        var secGen = Gen.Int[0, 1000];
        var optSecGen = Gen.OneOf(Gen.Const((int?)null), secGen.Select(static s => (int?)s));
        Gen.Select(secGen, optSecGen, secGen).Sample((startS, endS, durS) =>
        {
            var start = TimeSpan.FromSeconds(startS);
            TimeSpan? end = endS is { } e ? TimeSpan.FromSeconds(e) : null;
            var duration = TimeSpan.FromSeconds(durS);
            var span = new ClipSpan(start, end);

            var effEnd = span.EffectiveEnd(duration);
            var effDur = span.EffectiveDuration(duration);

            Assert.True(effDur >= TimeSpan.Zero);
            if (duration > TimeSpan.Zero)
                Assert.True(effEnd <= duration);
            if (end is { } specified && (duration <= TimeSpan.Zero || specified < duration))
                Assert.Equal(specified, effEnd);
            else
                Assert.Equal(duration, effEnd);
        }, iter: 500);
    }

    [Fact]
    public void PlaylistItem_StoresMediaClip_AndExposesSpan()
    {
        var source = new NamedSource("movie.mp4");
        var clip = new MediaClip(source, TimeSpan.FromSeconds(83.2), TimeSpan.FromSeconds(90));
        var item = new PlaylistItem(clip);

        Assert.Equal(clip, item.Clip);
        Assert.Equal(new ClipSpan(clip.Start, clip.End), item.Span);
        Assert.Same(source, item.Source);
        Assert.Equal(clip.Start, item.Start);
        Assert.Equal(clip.End, item.End);
    }

    [Fact]
    public void LoopStallEvaluator_UsesClipEffectiveEnd_NotSourceDuration_OrDurationLength()
    {
        // Clip [10s, 17s) on a 120s source (#666).
        var span = new ClipSpan(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(17));
        var effectiveEnd = span.EffectiveEnd(TimeSpan.FromSeconds(120));
        var itemDuration = span.EffectiveDuration(TimeSpan.FromSeconds(120));
        Assert.Equal(TimeSpan.FromSeconds(17), effectiveEnd);
        Assert.Equal(TimeSpan.FromSeconds(7), itemDuration);

        var evaluator = LoopStallEvaluator.Create(
            stallTimeout: TimeSpan.FromSeconds(1),
            timestampFrequency: 1000
        );

        // At 11s (> 7s duration, < 17s effective end): must NOT stall.
        var at11 = new LoopStallSample(
            NowTicks: 0,
            PositionTicks: TimeSpan.FromSeconds(11).Ticks,
            DurationTicks: effectiveEnd.Ticks,
            ExpectsRepeat: true,
            Playing: true,
            LoopCount: 0
        );
        var o1 = evaluator.Observe(in at11);
        Assert.False(o1.Stalled);

        var at11Later = at11 with { NowTicks = 5000 };
        var o2 = o1.Next.Observe(in at11Later);
        Assert.False(o2.Stalled);

        // Past 17s (well before the 120s source duration): MUST stall after the timeout.
        var past17Start = at11 with { NowTicks = 6000, PositionTicks = TimeSpan.FromSeconds(17.5).Ticks };
        var o3 = o2.Next.Observe(in past17Start);
        Assert.False(o3.Stalled);

        var past17TimedOut = past17Start with { NowTicks = 7500 };
        var o4 = o3.Next.Observe(in past17TimedOut);
        Assert.True(o4.Stalled);
    }

    private sealed record NamedSource(string DisplayName) : IMediaSource
    {
        public Uri? Uri => null;
        public string? FilePath => null;
        public bool IsSeekable => true;
        public IReadOnlyDictionary<string, string>? DemuxerOptions => null;
        public string? InputFormat => null;
    }
}

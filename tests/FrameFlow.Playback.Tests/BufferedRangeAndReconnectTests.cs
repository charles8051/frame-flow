// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

public sealed class BufferedRangeAndReconnectTests
{
    [Fact]
    public void BufferedRange_ValidatesBoundsAndComputesAheadOf()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new BufferedRange(TimeSpan.FromMilliseconds(-1), TimeSpan.FromSeconds(1))
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new BufferedRange(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2))
        );

        Gen.Select(Gen.Int[0, 10_000], Gen.Int[0, 10_000], Gen.Int[0, 20_000])
            .Sample((startMs, lenMs, posMs) =>
            {
                var start = TimeSpan.FromMilliseconds(startMs);
                var end = TimeSpan.FromMilliseconds(startMs + lenMs);
                var pos = TimeSpan.FromMilliseconds(posMs);
                var range = new BufferedRange(start, end);

                Assert.Equal(TimeSpan.FromMilliseconds(lenMs), range.Duration);
                Assert.Equal(lenMs == 0, range.IsEmpty);
                var expectedAhead = end > pos ? end - pos : TimeSpan.Zero;
                Assert.Equal(expectedAhead, range.AheadOf(pos));
            });
    }

    [Fact]
    public void BufferedRangeCalculator_HandlesUnknownEofLiveAndClamping()
    {
        Assert.Null(
            BufferedRangeCalculator.Compute(
                position: TimeSpan.FromSeconds(1),
                duration: TimeSpan.FromSeconds(10),
                latestPacketPts: null,
                endOfStreamReached: false
            )
        );

        var eof = BufferedRangeCalculator.Compute(
            position: TimeSpan.FromSeconds(4),
            duration: TimeSpan.FromSeconds(10),
            latestPacketPts: null,
            endOfStreamReached: true
        );
        Assert.Equal(new BufferedRange(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(10)), eof);

        var live = BufferedRangeCalculator.Compute(
            position: TimeSpan.FromSeconds(5),
            duration: TimeSpan.Zero,
            latestPacketPts: TimeSpan.FromSeconds(12),
            endOfStreamReached: false
        );
        Assert.Equal(new BufferedRange(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(12)), live);

        var behind = BufferedRangeCalculator.Compute(
            position: TimeSpan.FromSeconds(6),
            duration: TimeSpan.FromSeconds(10),
            latestPacketPts: TimeSpan.FromSeconds(4),
            endOfStreamReached: false
        );
        Assert.Equal(new BufferedRange(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(6)), behind);

        var clamped = BufferedRangeCalculator.Compute(
            position: TimeSpan.FromSeconds(2),
            duration: TimeSpan.FromSeconds(10),
            latestPacketPts: TimeSpan.FromSeconds(15),
            endOfStreamReached: false
        );
        Assert.Equal(new BufferedRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)), clamped);
    }

    [Fact]
    public void ReconnectOptions_Validate_RejectsInvalidValues()
    {
        ReconnectOptions.Default.Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() => (new ReconnectOptions { MaxAttempts = -1 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new ReconnectOptions { InitialDelay = TimeSpan.Zero }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (new ReconnectOptions { InitialDelay = TimeSpan.FromSeconds(5), MaxDelay = TimeSpan.FromSeconds(2) }).Validate()
        );
        Assert.Throws<ArgumentOutOfRangeException>(() => (new ReconnectOptions { BackoffMultiplier = 0.5 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new ReconnectOptions { BackoffMultiplier = double.NaN }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new ReconnectOptions { JitterRatio = 1.1 }).Validate());
    }

    [Fact]
    public void ReconnectPolicy_BackoffBoundsRetriesAndNonTransientCategories()
    {
        var opts = new ReconnectOptions
        {
            MaxAttempts = 4,
            InitialDelay = TimeSpan.FromMilliseconds(500),
            MaxDelay = TimeSpan.FromSeconds(2),
            BackoffMultiplier = 2.0,
            JitterRatio = 0.0,
        };

        var d1 = ReconnectPolicy.EvaluateFailure(opts, 1, ErrorCategory.Network);
        var d2 = ReconnectPolicy.EvaluateFailure(opts, 2, ErrorCategory.Network);
        var d3 = ReconnectPolicy.EvaluateFailure(opts, 3, ErrorCategory.Source);
        var d4 = ReconnectPolicy.EvaluateFailure(opts, 4, ErrorCategory.Network);
        var d5 = ReconnectPolicy.EvaluateFailure(opts, 5, ErrorCategory.Network);

        Assert.Equal(ReconnectAction.ReconnectAfterDelay, d1.Action);
        Assert.Equal(TimeSpan.FromMilliseconds(500), d1.Delay);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), d2.Delay);
        Assert.Equal(TimeSpan.FromMilliseconds(2000), d3.Delay);
        Assert.Equal(TimeSpan.FromMilliseconds(2000), d4.Delay);
        Assert.Equal(ReconnectAction.GiveUp, d5.Action);

        Assert.Equal(
            ReconnectAction.GiveUp,
            ReconnectPolicy.EvaluateFailure(opts, 1, ErrorCategory.InvalidOperation).Action
        );
        Assert.Equal(
            ReconnectAction.GiveUp,
            ReconnectPolicy.EvaluateFailure(opts with { Enabled = false }, 1, ErrorCategory.Network).Action
        );

        Gen.Select(Gen.Int[1, 100], Gen.Double[0.0, 1.0])
            .Sample((attempt, jitter) =>
            {
                var jOpts = opts with { MaxAttempts = 100, JitterRatio = 0.5 };
                var decision = ReconnectPolicy.EvaluateFailure(jOpts, attempt, ErrorCategory.Network, jitter);
                Assert.Equal(ReconnectAction.ReconnectAfterDelay, decision.Action);
                Assert.InRange(decision.Delay, TimeSpan.Zero, jOpts.MaxDelay);
            });
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Tests.Shared;

namespace FrameFlow.Playback.Tests;

public sealed class PlaybackClockContractSuiteTests : PlaybackClockContractTests
{
    protected override IPlaybackClock CreateClock(TimeProvider timeProvider) =>
        new PlaybackClock(timeProvider);
}

public sealed class HoldingPlaybackClockContractSuiteTests : PlaybackClockContractTests
{
    protected override IPlaybackClock CreateClock(TimeProvider timeProvider) =>
        new HoldingPlaybackClock(new PlaybackClock(timeProvider));
}

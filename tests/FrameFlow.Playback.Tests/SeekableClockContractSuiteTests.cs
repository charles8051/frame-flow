// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Tests.Shared;

namespace FrameFlow.Playback.Tests;

public sealed class SeekableClockContractSuiteTests : SeekableClockContractTests
{
    protected override ISeekableClock CreateClock(TimeProvider timeProvider) =>
        new WallClockSource(timeProvider);

    protected override void StartClock(ISeekableClock clock) =>
        ((WallClockSource)clock).Start();
}

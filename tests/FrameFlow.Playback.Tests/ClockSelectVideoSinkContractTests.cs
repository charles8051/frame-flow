// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Tests.Shared;
using Microsoft.Extensions.Time.Testing;

namespace FrameFlow.Playback.Tests;

public sealed class ClockSelectVideoSinkContractTests : VideoSinkContractTests
{
    protected override IVideoSink CreateSink()
    {
        var time = new FakeTimeProvider();
        var clock = new WallClockSource(time);
        return new ClockSelectVideoSink(new NullVideoSink(), clock, timeProvider: time);
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.CompilerServices;
using FrameFlow.Audio.TestKit;
using FrameFlow.Media;
using FrameFlow.Tests.Shared;
using Microsoft.Extensions.Time.Testing;

namespace FrameFlow.Audio.Tests;

public sealed class OpenAlAudioSinkContractTests : AudioSinkContractTests
{
    private readonly ConditionalWeakTable<IAudioSink, FakeTimeProvider> _clocks = [];

    protected override bool SupportsClaiming => true;
    protected override bool SupportsClock => true;

    protected override IAudioSink CreateSink()
    {
        var time = new FakeTimeProvider();
        var sink = FakeOpenAlSink.Create(new FakeOpenAlDevice(), timeProvider: time);
        _clocks.Add(sink, time);
        return sink;
    }

    protected override void AdvanceClockWhilePaused(IAudioSink sink, TimeSpan elapsed)
    {
        if (_clocks.TryGetValue(sink, out var time))
            time.Advance(elapsed);
    }
}

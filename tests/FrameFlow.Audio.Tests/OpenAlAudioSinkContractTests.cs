// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Audio.TestKit;
using FrameFlow.Media;
using FrameFlow.Tests.Shared;
using Microsoft.Extensions.Time.Testing;

namespace FrameFlow.Audio.Tests;

public sealed class OpenAlAudioSinkContractTests : AudioSinkContractTests
{
    protected override bool SupportsClaiming => true;
    protected override bool SupportsClock => true;

    protected override IAudioSink CreateSink() =>
        FakeOpenAlSink.Create(new FakeOpenAlDevice(), timeProvider: new FakeTimeProvider());
}

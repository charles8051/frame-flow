// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Tests.Shared;

namespace FrameFlow.Player.Tests;

public sealed class DrainAudioSinkContractTests : AudioSinkContractTests
{
    protected override IAudioSink CreateSink() => new BranchComposition.DrainAudioSink();
}

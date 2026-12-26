// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Tests.Shared;

namespace FrameFlow.Sdl.Tests;

public sealed class SdlVideoSinkContractTests : VideoSinkContractTests
{
    protected override bool SupportsClaiming => true;

    protected override IVideoSink CreateSink() => SdlVideoSink.CreateHeadless();
}

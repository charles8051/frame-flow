// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Tests.Shared;

namespace FrameFlow.Media.Tests;

public sealed class NullVideoSinkContractTests : VideoSinkContractTests
{
    protected override IVideoSink CreateSink() => new NullVideoSink();
}

public sealed class HeadlessVideoSinkContractTests : VideoSinkContractTests
{
    protected override bool SupportsClaiming => true;

    protected override IVideoSink CreateSink() => new HeadlessVideoSink();
}

public sealed class DelegatingVideoSinkContractTests : VideoSinkContractTests
{
    protected override IVideoSink CreateSink() =>
        new DelegatingVideoSink(
            static (frame, _) =>
            {
                frame.Dispose();
                return ValueTask.CompletedTask;
            }
        );
}

public sealed class FanOutVideoSinkContractTests : VideoSinkContractTests
{
    protected override bool SupportsClaiming => true;

    protected override IVideoSink CreateSink() => new FanOutVideoSink(new HeadlessVideoSink());
}

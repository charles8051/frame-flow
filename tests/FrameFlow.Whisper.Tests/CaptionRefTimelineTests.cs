// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Whisper.Tests;

public sealed class CaptionRefTimelineTests
{
    [Fact]
    public void CaptionRef_ImplementsIHasTimeline_ForDefaultAndExplicitTimelines()
    {
        var caption = new Caption(TimeSpan.Zero, TimeSpan.FromSeconds(1), "hello");

        using var untagged = new CaptionRef(caption);
        Assert.Equal(TimelineId.None, Assert.IsAssignableFrom<IHasTimeline>(untagged).Timeline);

        var timeline = TimelineId.Next();
        using var tagged = new CaptionRef(caption, timeline);
        Assert.Equal(timeline, Assert.IsAssignableFrom<IHasTimeline>(tagged).Timeline);
    }
}

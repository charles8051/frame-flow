using CsCheck;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

/// <summary>Where the walks of a still run aim (frame-step decision 3).</summary>
public sealed class StillFrameWalkTests
{
    [Fact]
    public void EachWalkGoesTwiceAsMuchFurtherBack_DownToTheSourceStart()
    {
        var aims = new List<double>();
        var walk = StillFrameWalk.From(TimeSpan.FromSeconds(10));
        for (; !walk.FromSourceStart; walk = walk.Back())
            aims.Add(walk.Aim.TotalSeconds);

        Assert.Equal([10, 9, 7, 3], aims);
        Assert.Equal(TimeSpan.Zero, walk.Aim);
    }

    [Fact]
    public void AnAimBeforeTheSourceStart_IsTheSourceStart()
    {
        var walk = StillFrameWalk.From(TimeSpan.FromTicks(-1));

        Assert.True(walk.FromSourceStart);
        Assert.Equal(TimeSpan.Zero, walk.Aim);
    }

    [Fact]
    public void TheFirstWalkToAFrame_AimsAtItsBound_OrJustBelowForOneBefore()
    {
        var time = TimeSpan.FromSeconds(4);

        Assert.Equal(StillFrameWalk.From(time), StillFrameWalk.Toward(StillFrameBound.Covering(time)));
        Assert.Equal(StillFrameWalk.From(time), StillFrameWalk.Toward(StillFrameBound.After(time)));
        // So a keyframe being left is not where it starts.
        Assert.Equal(time - TimeSpan.FromTicks(1), StillFrameWalk.Toward(StillFrameBound.Before(time)).Aim);
        Assert.True(StillFrameWalk.Toward(StillFrameBound.Before(TimeSpan.Zero)).FromSourceStart);
    }

    [Fact]
    public void FromAnyAim_TheWalksReachTheSourceStart_AndNeverPassIt()
    {
        Gen.Long[0, long.MaxValue].Sample(ticks =>
        {
            var walk = StillFrameWalk.From(TimeSpan.FromTicks(ticks));
            // One for each doubling of a second that a TimeSpan can hold, and the last to the start.
            for (var walks = 0; !walk.FromSourceStart; walks++)
            {
                Assert.InRange(walks, 0, 41);
                var next = walk.Back();
                Assert.InRange(next.Aim, TimeSpan.Zero, walk.Aim - TimeSpan.FromTicks(1));
                walk = next;
            }

            Assert.Equal(TimeSpan.Zero, walk.Aim);
            Assert.Equal(TimeSpan.Zero, walk.Back().Aim);
        });
    }
}

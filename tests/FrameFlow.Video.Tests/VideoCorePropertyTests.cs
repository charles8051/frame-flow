using CsCheck;
using FrameFlow.Media;
using Xunit;

namespace FrameFlow.Video.Tests;

public sealed class VideoCorePropertyTests
{
    [Fact]
    public void SwsPlan_Decide_ReusesOnlyWhenEveryFieldMatches()
    {
        var genFmt = Gen.OneOf(
            Gen.Const(PixelFormat.Bgra32),
            Gen.Const(PixelFormat.Rgba32),
            Gen.Const(PixelFormat.Yuv420P),
            Gen.Const(PixelFormat.Nv12)
        );
        var genKey = Gen.Select(Gen.Int[1, 4096], Gen.Int[1, 2160], genFmt, Gen.Int[1, 4096], Gen.Int[1, 2160], genFmt)
            .Select(t => new SwsConfigKey(t.Item1, t.Item2, t.Item3, t.Item4, t.Item5, t.Item6));

        Gen.Select(genKey, genKey).Sample((a, b) =>
        {
            Assert.Equal(SwsPlanDecision.Rebuild, SwsPlan.Decide(null, a));
            Assert.Equal(SwsPlanDecision.Reuse, SwsPlan.Decide(a, a));
            Assert.Equal(
                a == b ? SwsPlanDecision.Reuse : SwsPlanDecision.Rebuild,
                SwsPlan.Decide(a, b)
            );
        });
    }
}

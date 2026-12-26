using CsCheck;
using FrameFlow.Player.Core;

namespace FrameFlow.Player.Tests;

public sealed class PlayerCorePropertyTests
{
    [Fact]
    public void PassRange_DeliversIsMonotonicInsideHalfOpenInterval()
    {
        var genStart = Gen.Int[0, 1000].Select(ms => TimeSpan.FromMilliseconds(ms));
        var genLen = Gen.OneOf(Gen.Const((TimeSpan?)null), Gen.Int[1, 1000].Select(ms => (TimeSpan?)TimeSpan.FromMilliseconds(ms)));
        var genT = Gen.Int[-100, 2500].Select(ms => TimeSpan.FromMilliseconds(ms));

        Gen.Select(genStart, genLen, genT).Sample((start, len, t) =>
        {
            TimeSpan? end = len is { } d ? start + d : null;
            var range = new PassRange(start, end);
            bool expected = t >= start && (end is null || t < end.Value);
            Assert.Equal(expected, range.Delivers(t));
            Assert.Equal(start == TimeSpan.Zero && end is null, range.IsWhole);
        });
    }

    [Fact]
    public void PassLifecycle_StartsAtMostOnce_AndNeverStartsAfterDispose()
    {
        // 0: StartRun, 1: EndRun, 2: Dispose
        Gen.Int[0, 2].Array[1, 30].Sample(ops =>
        {
            var life = PassLifecycle.Built;
            int starts = 0;
            bool disposed = false;

            foreach (var op in ops)
            {
                switch (op)
                {
                    case 0:
                        var (nextStart, startOutcome) = life.StartRun();
                        if (startOutcome == PassRunStart.Started)
                        {
                            starts++;
                            Assert.False(disposed);
                        }
                        life = nextStart;
                        break;

                    case 1:
                        life = life.EndRun();
                        break;

                    case 2:
                        disposed = true;
                        var (nextDisp, _) = life.Dispose();
                        life = nextDisp;
                        break;
                }
            }

            Assert.True(starts <= 1);
        });
    }
}

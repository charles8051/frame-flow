using CsCheck;
using FrameFlow.Encoding.Core;
using FrameFlow.Encoding.Internal;
using FrameFlow.Native.Interop;
using Xunit;

namespace FrameFlow.Encoding.Tests;

public sealed class EncodingCorePropertyTests
{
    [Fact]
    public void Mp4Muxer_RescaleTimestamp_HandlesNanosecondAndNegativeSymmetryWithoutOverflow()
    {
        var genTs = Gen.OneOf(
            Gen.Long[-10_000_000_000L, 10_000_000_000L],
            Gen.Const(0L),
            Gen.Const(1_000_000_000_000L),
            Gen.Const(-1_000_000_000_000L)
        );
        var genTb = Gen.OneOf(
            Gen.Const((1, 30)),
            Gen.Const((1, 90_000)),
            Gen.Const((1, 1_000_000_000)),
            Gen.Const((1001, 30_000))
        );

        Gen.Select(genTs, genTb, genTb).Sample((ts, src, dst) =>
        {
            Assert.Equal(
                FFAvUtil.AvNoPtsValue,
                Mp4Muxer.RescaleTimestamp(FFAvUtil.AvNoPtsValue, src.Item1, src.Item2, dst.Item1, dst.Item2)
            );
            Assert.Equal(ts, Mp4Muxer.RescaleTimestamp(ts, 0, src.Item2, dst.Item1, dst.Item2));
            Assert.Equal(ts, Mp4Muxer.RescaleTimestamp(ts, src.Item1, 0, dst.Item1, dst.Item2));

            long pos = Mp4Muxer.RescaleTimestamp(ts, src.Item1, src.Item2, dst.Item1, dst.Item2);
            long neg = Mp4Muxer.RescaleTimestamp(-ts, src.Item1, src.Item2, dst.Item1, dst.Item2);
            if (pos != long.MaxValue && pos != long.MinValue)
                Assert.Equal(-pos, neg);
        });
    }

    [Fact]
    public void EncodeProtocol_DoneIsTerminalAcrossAllInputs()
    {
        foreach (var r in Enum.GetValues<CodecReturn>())
            Assert.Throws<InvalidOperationException>(() => EncodeProtocol.Advance(new EncodeState(EncodePhase.Done), r));
    }
}

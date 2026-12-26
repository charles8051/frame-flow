using CsCheck;
using FrameFlow.Decoding.Core;
using FrameFlow.Decoding.Internal;
using FrameFlow.Native.Core;
using Xunit;

namespace FrameFlow.Decoding.Tests;

public sealed class DecodingCorePropertyTests
{
    [Fact]
    public void ChromaSplit_Nv12Row_MatchesScalarReferenceAcrossSimdBoundaries()
    {
        Gen.Select(Gen.Int[0, 160], Gen.Byte.Array[320]).Sample((samples, seed) =>
        {
            var uv = seed.AsSpan(0, samples * 2);
            var u = new byte[samples];
            var v = new byte[samples];
            ChromaSplit.Nv12Row(uv, u, v, samples);

            for (int i = 0; i < samples; i++)
            {
                Assert.Equal(uv[2 * i], u[i]);
                Assert.Equal(uv[2 * i + 1], v[i]);
            }
        });
    }

    [Fact]
    public void ConversionPitch_IsMinimalMultipleOfPassPixels()
    {
        Gen.Select(Gen.Int[1, 8192], Gen.Int[1, 8]).Sample((width, bpp) =>
        {
            int pitch = ConversionPitch.For(width, bpp);
            int unit = ConversionPitch.PassPixels * bpp;
            Assert.True(pitch >= width * bpp);
            Assert.Equal(0, pitch % unit);
            Assert.True(pitch - unit < width * bpp);
        });
    }

    [Fact]
    public void MediaTimeOrigin_ToMediaTimestamp_NeverWrapsOnExtremeValues()
    {
        var extremes = new[] { long.MinValue, long.MinValue + 1, -1_000, 0, 1_000, long.MaxValue - 1, long.MaxValue };
        var genTs = Gen.OneOf(Gen.Int[0, extremes.Length - 1].Select(i => extremes[i]), Gen.Long);
        var genOffset = Gen.OneOf(Gen.Const(0L), Gen.Long[0, long.MaxValue]);

        Gen.Select(genTs, genOffset, Gen.Bool).Sample((raw, offset, hasTs) =>
        {
            long actual = MediaTimeOrigin.ToMediaTimestamp(raw, hasTs, offset);
            if (!hasTs)
                Assert.Equal(raw, actual);
            else
                Assert.Equal((long)Int128.Clamp((Int128)raw - offset, long.MinValue, long.MaxValue), actual);
        });
    }

    [Fact]
    public void AudioPtsSynthesis_AlignedValidAndSynthetic_StaysMonotonicAndClampsSafely()
    {
        var genRate = Gen.OneOf(Gen.Const(44100), Gen.Const(48000), Gen.Const(16000));
        var genPattern = Gen.Bool.Array[1, 30];

        Gen.Select(genRate, genPattern).Sample((rate, hasPtsFlags) =>
        {
            var state = PtsSynthesisState.Initial;
            long framePts = 0;
            TimeSpan prev = TimeSpan.MinValue;
            const int frameSamples = 1024;

            foreach (var hasPts in hasPtsFlags)
            {
                var step = AudioPtsSynthesis.Advance(state, hasPts, framePts, 1, rate, frameSamples, rate);
                Assert.True(step.Pts >= prev, $"PTS jumped backwards: {prev} -> {step.Pts}");
                prev = step.Pts;
                framePts += frameSamples;
                state = step.State;
            }
        });

        // Extreme PTS values clamp to TimeSpan bounds instead of throwing OverflowException.
        Assert.Equal(
            TimeSpan.MaxValue,
            AudioPtsSynthesis.PtsFor(PtsSynthesisState.Initial, true, long.MaxValue, 1, 1, 48000)
        );
        Assert.Equal(
            TimeSpan.MinValue,
            AudioPtsSynthesis.PtsFor(PtsSynthesisState.Initial, true, long.MinValue, 1, 1, 48000)
        );
    }

    [Fact]
    public void GopShedGate_NeverAdmitsNonKeyframeWhileAwaitingKeyframe()
    {
        var genOp = Gen.Int[0, 2]; // 0:non-key offer, 1:key offer, 2:shed
        genOp.Array[1, 40].Sample(ops =>
        {
            var state = GopShedState.Intact;
            foreach (var op in ops)
            {
                if (op == 2)
                {
                    state = new GopShedState(AwaitingKeyframe: true);
                    continue;
                }

                bool isKey = op == 1;
                var (next, admission) = GopShedGate.Offer(state, isKey);
                if (state.AwaitingKeyframe && !isKey)
                    Assert.Equal(PacketAdmission.Shed, admission);
                if (isKey)
                {
                    Assert.Equal(PacketAdmission.Admit, admission);
                    Assert.False(next.AwaitingKeyframe);
                }
                state = next;
            }
        });
    }

    [Fact]
    public void DecodePoolGuard_TracksOutstandingAndFiresReportOncePerBreach()
    {
        Gen.Select(Gen.Int[1, 8], Gen.Bool.Array[1, 50]).Sample((budget, ops) =>
        {
            var state = PoolGuardState.Initial(budget);
            foreach (var handOut in ops)
            {
                if (handOut)
                {
                    bool wasReported = state.OverBudgetReported;
                    var (next, report) = DecodePoolGuard.HandedOut(state);
                    Assert.Equal(state.Outstanding + 1, next.Outstanding);
                    if (report)
                    {
                        Assert.False(wasReported);
                        Assert.True(next.Outstanding > budget);
                    }
                    state = next;
                }
                else
                {
                    var next = DecodePoolGuard.Released(state);
                    Assert.True(next.Outstanding >= 0);
                    state = next;
                }

                Assert.Equal(state.Outstanding < budget, DecodePoolGuard.MayDecode(state));
            }
        });
    }

    [Fact]
    public void DecodeProtocol_DoneIsTerminalAcrossAllInputs()
    {
        var returns = Enum.GetValues<CodecReturn>();
        foreach (var r in returns)
            Assert.Throws<InvalidOperationException>(() => DecodeProtocol.Advance(new DecodeState(DecodePhase.Done), r));
    }
}

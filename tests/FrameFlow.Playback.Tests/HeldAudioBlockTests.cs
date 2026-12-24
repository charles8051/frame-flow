using CsCheck;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

/// <summary>When the audio a run holds is in the way of its video (<see cref="HeldAudioBlock"/>).</summary>
public sealed class HeldAudioBlockTests
{
    private static readonly Gen<HeldAudioEdge> Edge = Gen.Enum<HeldAudioEdge>();

    [Fact]
    public void ForEveryOrderOfTheEdges_ItAnswersOnce_ExactlyWhenAllThreeFirstHold() =>
        Gen.Select(Gen.Bool, Edge.List[0, 40])
            .Sample(
                (holdsAudio, edges) =>
                {
                    var block = HeldAudioBlock.Start(holdsAudio);
                    var answers = new List<int>();
                    for (var i = 0; i < edges.Count; i++)
                    {
                        (block, var blocks) = block.Step(edges[i]);
                        if (blocks)
                            answers.Add(i);
                    }

                    // Each of the three read from the list alone: the last word on it so far.
                    bool Holds(int upTo, HeldAudioEdge begins, HeldAudioEdge ends) =>
                        edges.Take(upTo + 1).LastOrDefault(e => e == begins || e == ends, ends) == begins;
                    var first = Enumerable
                        .Range(0, edges.Count)
                        .Where(i =>
                            Holds(i, HeldAudioEdge.PumpWaits, HeldAudioEdge.PumpGoesOn)
                            && Holds(i, HeldAudioEdge.VideoRunsOut, HeldAudioEdge.VideoHasInput)
                            && (holdsAudio || edges.Take(i + 1).Contains(HeldAudioEdge.AudioReachesStart))
                        )
                        .Take(1);

                    Assert.Equal(first, answers);
                }
            );

    [Fact]
    public void WhicheverComesLast_Answers()
    {
        HeldAudioEdge[] edges = [HeldAudioEdge.PumpWaits, HeldAudioEdge.VideoRunsOut, HeldAudioEdge.AudioReachesStart];
        foreach (var last in edges)
        {
            var block = HeldAudioBlock.Start(holdsAudio: false);
            foreach (var edge in edges.Where(e => e != last))
            {
                (block, var early) = block.Step(edge);
                Assert.False(early);
            }

            Assert.True(block.Step(last).Blocks);
        }
    }

    // The usual paused seek: the pump fills the audio queue while the video decoder still walks to the
    // target, and the decoder then stops at the full path in front of the pacer, with packets left.
    [Fact]
    public void AWaitingPump_IsNotEnough_WhileTheVideoDecoderHasPackets()
    {
        var (block, blocks) = HeldAudioBlock.Start(holdsAudio: true).Step(HeldAudioEdge.VideoRunsOut);
        Assert.False(blocks);
        (block, blocks) = block.Step(HeldAudioEdge.VideoHasInput);
        Assert.False(blocks);
        (block, blocks) = block.Step(HeldAudioEdge.PumpWaits);
        Assert.False(blocks);

        Assert.True(block.Step(HeldAudioEdge.VideoRunsOut).Blocks);
    }
}

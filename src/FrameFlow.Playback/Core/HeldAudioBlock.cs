// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

namespace FrameFlow.Playback.Core;

/// <summary>What <see cref="HeldAudioBlock"/> is told of a run's pump and decoders.</summary>
internal enum HeldAudioEdge
{
    /// <summary>The pump began to wait for room in the audio decoder's queue.</summary>
    PumpWaits,

    /// <summary>That wait ended.</summary>
    PumpGoesOn,

    /// <summary>The video decoder began to wait for a packet, with all it had read decoded and passed on.</summary>
    VideoRunsOut,

    /// <summary>That wait ended.</summary>
    VideoHasInput,

    /// <summary>The audio at the run's start was decoded, so what follows it is kept, not thrown away.</summary>
    AudioReachesStart,
}

/// <summary>
/// Whether the audio a run holds behind its gate keeps the run's next video frame from being decoded.
/// </summary>
/// <remarks>
/// <para>
/// One pump feeds both decoders. It reads far faster than the video decoder decodes, so its wait on a full
/// audio queue says little by itself: packets that lead to the frame may still be queued. The audio is in
/// the way once the video decoder has none left as well. The two begin on two threads, in either order.
/// </para>
/// <para>
/// A wait that ends by itself can overlap with the other for a moment, and then the answer comes early.
/// That costs a run its held audio. An answer that never came would leave the frame waiting for good, so
/// each wait counts until its own thread has said that it ended.
/// </para>
/// </remarks>
// [[frame-step-adr/D2]]
internal readonly record struct HeldAudioBlock
{
    /// <summary>Whether the pump waits on the audio decoder's queue.</summary>
    public bool PumpWaits { get; init; }

    /// <summary>Whether the video decoder waits for a packet.</summary>
    public bool VideoWaits { get; init; }

    /// <summary>Whether the audio being decoded is kept.</summary>
    public bool HoldsAudio { get; init; }

    /// <summary>Whether the run has been answered. It is once at most.</summary>
    public bool Answered { get; init; }

    /// <summary>A run about to start.</summary>
    /// <param name="holdsAudio">Whether it keeps its audio from the first, having no start to trim it to.</param>
    public static HeldAudioBlock Start(bool holdsAudio) => new() { HoldsAudio = holdsAudio };

    /// <summary>Takes in <paramref name="edge"/>. <c>Blocks</c> is true the first time all three hold.</summary>
    public (HeldAudioBlock Next, bool Blocks) Step(HeldAudioEdge edge)
    {
        var next = edge switch
        {
            HeldAudioEdge.PumpWaits => this with { PumpWaits = true },
            HeldAudioEdge.PumpGoesOn => this with { PumpWaits = false },
            HeldAudioEdge.VideoRunsOut => this with { VideoWaits = true },
            HeldAudioEdge.VideoHasInput => this with { VideoWaits = false },
            HeldAudioEdge.AudioReachesStart => this with { HoldsAudio = true },
            _ => throw new ArgumentOutOfRangeException(nameof(edge), edge, null),
        };
        var blocks = next is { PumpWaits: true, VideoWaits: true, HoldsAudio: true, Answered: false };
        return (next with { Answered = next.Answered || blocks }, blocks);
    }
}

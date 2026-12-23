using FFmpeg.AutoGen.Abstractions;
using FrameFlow.Media;
using FrameFlow.Native.Interop;

namespace FrameFlow.Decoding.Tests;

/// <summary>
/// The time of a frame that carries no PTS: FFmpeg's estimate when it has one, and otherwise not
/// known, which is not the same as zero (#544).
/// </summary>
/// <remarks>
/// The packets are a real stream's with their timestamps taken off, as AVI and raw elementary
/// streams deliver them. Decoding them is also what verifies where <c>best_effort_timestamp</c>
/// is read: FFmpeg wrote it at its own offset, and a wrong one here would not give back the
/// stream's times.
/// </remarks>
public sealed class UnknownFrameTimeTests : IClassFixture<FfmpegBootstrapFixture>
{
    // No B-frames, so each packet's decode time is its presentation time.
    private const string Clip = "test-video-h264-yuv420p.mp4";

    private const int H264 = 27;

    private readonly FfmpegBootstrapFixture _fixture;

    public UnknownFrameTimeTests(FfmpegBootstrapFixture fixture) => _fixture = fixture;

    private enum Stripped
    {
        Nothing,
        PresentationTimes,
        AllTimes,
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task AFrameWithNoPts_TakesFFmpegsEstimate()
    {
        var timed = await DecodeAsync(Clip, Stripped.Nothing);
        var estimated = await DecodeAsync(Clip, Stripped.PresentationTimes);

        Assert.Equal(72, timed.Count);
        Assert.DoesNotContain(null, timed.Select(f => f.Known));
        Assert.Equal(timed, estimated);
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task AFrameWithNoTimeAtAll_SaysSo_AndItsPtsIsZero()
    {
        var frames = await DecodeAsync(Clip, Stripped.AllTimes);

        Assert.Equal(72, frames.Count);
        Assert.All(frames, f => Assert.Equal((null, TimeSpan.Zero), f));
    }

    /// <summary>A file whose packets have no times as they are read: MP4 gives a cover image none.</summary>
    [RequiresFfmpegAndCorpusFact]
    public async Task ACoverImage_HasNoTime()
    {
        var frames = await DecodeAsync("test-audio-cover.m4a", Stripped.Nothing);

        Assert.Equal((null, TimeSpan.Zero), Assert.Single(frames));
    }

    /// <summary>The first frame of a stream is at zero, and that is a time it has.</summary>
    [RequiresFfmpegAndCorpusFact]
    public async Task AFrameAtZero_HasATime()
    {
        var frames = await DecodeAsync(Clip, Stripped.Nothing);

        Assert.Equal((TimeSpan.Zero, TimeSpan.Zero), frames[0]);
    }

    /// <summary>
    /// The transfer off the GPU copies no timing field, so the estimate has to be carried to the
    /// CPU frame. A frame left on the GPU is built on a path of its own.
    /// </summary>
    [RequiresHardwareDecodeFact(H264)]
    public async Task AHardwareFrame_TakesTheSameTimes()
    {
        var timed = await DecodeAsync(Clip, Stripped.Nothing);

        foreach (var onGpu in (bool[])[false, true])
        {
            Assert.Equal(timed, await DecodeAsync(Clip, Stripped.PresentationTimes, _fixture.Capabilities, onGpu));
            Assert.All(
                await DecodeAsync(Clip, Stripped.AllTimes, _fixture.Capabilities, onGpu),
                f => Assert.Equal((null, TimeSpan.Zero), f)
            );
        }
    }

    [RequiresFfmpegFact]
    public void AnEmptyFrame_HasNoTime()
    {
        nint frame = FFAvUtil.av_frame_alloc();
        try
        {
            Assert.Null(new AvFrameAccessor(frame).ComputePresentationTime(1, 24));
        }
        finally
        {
            FFAvUtil.av_frame_free(ref frame);
        }
    }

    /// <summary>A PTS stands even where FFmpeg's estimate disagrees with it.</summary>
    [RequiresFfmpegFact]
    public unsafe void AFrameWithAPts_IsNotGivenTheEstimate()
    {
        nint frame = FFAvUtil.av_frame_alloc();
        try
        {
            ((AVFrame*)frame)->pts = 24;
            ((AVFrame*)frame)->best_effort_timestamp = 48;

            Assert.Equal(TimeSpan.FromSeconds(1), new AvFrameAccessor(frame).ComputePresentationTime(1, 24));
        }
        finally
        {
            FFAvUtil.av_frame_free(ref frame);
        }
    }

    /// <summary>Every frame's time, as the layer above reads it and as the frame reports it.</summary>
    private static async Task<List<(TimeSpan? Known, TimeSpan Pts)>> DecodeAsync(
        string clip,
        Stripped stripped,
        HardwareDecodeCapabilities? hardware = null,
        bool onGpu = false
    )
    {
        var file = TestEnvironment.GetCorpusFile(clip);
        Assert.True(file is not null, $"Corpus is present but {clip} is missing.");

        await using var demux = (DemuxSession)
            await new DemuxSessionFactory().OpenAsync(MediaSource.FromFile(file!));
        var stream = demux.MediaInfo.VideoStreams[0].StreamIndex;
        await using var decoder = VideoDecoder.Open(
            demux.FormatContextPtr,
            stream,
            new HardwareDecodeOptions
            {
                Mode = hardware is null ? HardwareDecodeMode.Disabled : HardwareDecodeMode.Required,
            },
            hardware ?? HardwareDecodeCapabilities.Empty,
            loggerFactory: null
        );
        decoder.YieldHardwareFrames = onGpu;

        // The clip is shorter than the decoder's packet queue, so it is queued whole.
        nint read = FFAvCodec.av_packet_alloc();
        try
        {
            while (FFAvFormat.av_read_frame(demux.FormatContextPtr, read) >= 0)
            {
                if (new AvPacketAccessor(read).StreamIndex == stream)
                {
                    nint clone = FFAvCodec.av_packet_alloc();
                    FFAvCodec.av_packet_ref(clone, read);
                    Strip(clone, stripped);
                    await decoder.SendPacketAsync(clone);
                }

                FFAvCodec.av_packet_unref(read);
            }
        }
        finally
        {
            FFAvCodec.av_packet_free(ref read);
        }

        decoder.CompletePacketQueue();

        var times = new List<(TimeSpan?, TimeSpan)>();
        await foreach (var frame in decoder.DecodeAsync())
        {
            using (frame)
                times.Add((DecodedFrameTime.Of(frame), frame.Pts));
        }

        return times;
    }

    private static unsafe void Strip(nint packet, Stripped stripped)
    {
        var p = (AVPacket*)packet;
        if (stripped != Stripped.Nothing)
            p->pts = FFAvUtil.AvNoPtsValue;
        if (stripped == Stripped.AllTimes)
            p->dts = FFAvUtil.AvNoPtsValue;
    }
}

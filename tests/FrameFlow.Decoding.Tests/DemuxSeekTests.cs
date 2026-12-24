using FrameFlow.Tests.Shared;

namespace FrameFlow.Decoding.Tests;

/// <summary>
/// <see cref="DemuxSession.SeekAsync"/> over real containers (#483, #495): after it, the first
/// packet of the video stream is the last keyframe at or before the position. On the MPEG-TS
/// clip, the container's own seek to a mid-GOP position lands on a packet that is not a keyframe.
/// </summary>
public sealed class DemuxSeekTests : IClassFixture<FfmpegBootstrapFixture>
{
    public DemuxSeekTests(FfmpegBootstrapFixture _) { }

    /// <summary>MPEG-TS with a keyframe a second, at 0, 1 and 2 s in media time, at 24 fps.</summary>
    private const string Ts = "test-video-h264-start-offset.ts";

    [RequiresFfmpegAndCorpusTheory]
    [InlineData(Ts, 1.52, 1.0)]
    [InlineData(Ts, 1.2, 1.0)]
    [InlineData(Ts, 1.0, 1.0)]
    [InlineData(Ts, 0.99, 0.0)]
    [InlineData(Ts, 0.0, 0.0)]
    [InlineData(Ts, 2.9, 2.0)]
    [InlineData(Ts, 10.0, 2.0)]
    [InlineData("test-video-h265-yuv420p.mp4", 2.8, 2.6666666)]
    [InlineData("test-video-h265-yuv420p.mp4", 2.0, 0.0)]
    [InlineData("test-av-h264-aac.mp4", 1.5, 0.0)]
    [InlineData("test-video-h265-yuv420p.mp4", 60.0, 2.6666666)]
    [InlineData("test-av-h264-aac.mp4", 60.0, 0.0)]
    public async Task TheFirstVideoPacketAfterIt_IsTheLastKeyframeAtOrBeforeThePosition(
        string clip,
        double position,
        double keyframe
    )
    {
        await using var session = await OpenAsync(clip);
        var video = session.MediaInfo.VideoStreams[0].StreamIndex;

        await session.SeekAsync(TimeSpan.FromSeconds(position));

        var first = await FirstPacketAsync(session, video);
        Assert.True(first.IsKeyFrame, $"The first packet, at {first.Pts}, is not a keyframe.");
        Assert.Equal(keyframe, first.Pts.TotalSeconds, 3);
    }

    /// <summary>
    /// A seek to the time a keyframe's own frame reports lands on that keyframe (#544). The time is
    /// cut to a microsecond, so a packet time that is not could look later than its own frame, and
    /// the search would go back a whole group of pictures. The HEVC clip's keyframe at 2.6666666 s
    /// is such a time.
    /// </summary>
    [RequiresFfmpegAndCorpusTheory]
    [InlineData("test-video-h265-yuv420p.mp4", 2)]
    [InlineData("test-video-h264-vfr.mp4", 4)]
    [InlineData(Ts, 3)]
    public async Task ASeekToAKeyframesFrameTime_LandsOnThatKeyframe(string clip, int keyframes)
    {
        await using var session = await OpenAsync(clip);
        var video = session.MediaInfo.VideoStreams[0].StreamIndex;
        var times = await KeyframeTimesAsync(clip);
        Assert.Equal(keyframes, times.Count);

        foreach (var (frame, packet) in times)
        {
            await session.SeekAsync(frame);

            var first = await FirstPacketAsync(session, video);
            Assert.Equal(packet, first.Pts);
        }
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task EachCountsAsOneSeek_AndThePacketsItReadsAreNotCounted()
    {
        await using var session = await OpenAsync(Ts);

        // The second searches from past the end, so its probes read to the end of the source.
        await session.SeekAsync(TimeSpan.FromSeconds(1.52));
        await session.SeekAsync(TimeSpan.FromSeconds(10));

        var diagnostics = session.GetDiagnostics();
        Assert.Equal(2, diagnostics.SeeksPerformed);
        Assert.Equal(0, diagnostics.PacketsRead);
        Assert.False(diagnostics.EndOfStreamReached);
    }

    [RequiresFfmpegAndCorpusTheory]
    [InlineData(Ts)]
    [InlineData("test-av-h264-aac.mp4")]
    public async Task ALocalFile_SaysItCanBeSought_UntilItIsDisposed(string clip)
    {
        var session = await OpenAsync(clip);
        Assert.True(session.CanSeek);
        await session.DisposeAsync();
        Assert.False(session.CanSeek);
    }

    /// <summary>The same server, asked with FFmpeg's option that says it serves no byte ranges.</summary>
    [RequiresFfmpegTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANetworkSource_SaysItCanBeSought_OnlyWhereItsServerSendsRanges(bool ranges)
    {
        await using var server = StalledHttpSource.StallingAfterTheHeader();
        var source = server.Source;
        if (!ranges)
        {
            source = source with
            {
                DemuxerOptions = new Dictionary<string, string>(source.DemuxerOptions!, StringComparer.Ordinal)
                {
                    ["seekable"] = "0",
                },
            };
        }

        await using var session = (DemuxSession)await new DemuxSessionFactory().OpenAsync(source, CancellationToken.None);
        Assert.Equal(ranges, session.CanSeek);
    }

    /// <summary>Each keyframe's time, as its decoded frame reports it and as its packet does.</summary>
    private static async Task<List<(TimeSpan Frame, TimeSpan Packet)>> KeyframeTimesAsync(string clip)
    {
        var packets = new List<TimeSpan>();
        await using (var session = await OpenAsync(clip))
        {
            var video = session.MediaInfo.VideoStreams[0].StreamIndex;
            while (await session.ReadPacketAsync() is { } packet)
            {
                if (packet.StreamIndex == video && packet.IsKeyFrame)
                    packets.Add(packet.Pts);
            }
        }

        // The pipeline moves the packets to media time, which the decoder's frames are then in.
        var frames = new List<TimeSpan>();
        await using (var session = await OpenAsync(clip))
        {
            await using var decoder = VideoDecoder.Open(
                session.FormatContextPtr,
                session.MediaInfo.VideoStreams[0].StreamIndex,
                new HardwareDecodeOptions { Mode = HardwareDecodeMode.Disabled },
                HardwareDecodeCapabilities.Empty,
                loggerFactory: null
            );
            await using var pipeline = new DecodingPipeline(session, decoder, audioDecoder: null);
            var pump = Task.Run(async () =>
            {
                await pipeline.RunDemuxPumpAsync(CancellationToken.None);
                await pipeline.FinalizeDecodersAsync(CancellationToken.None);
            });
            await foreach (var frame in decoder.DecodeAsync())
            {
                using (frame)
                    frames.Add(frame.Pts);
            }
            await pump;
        }

        return
        [
            .. packets.Select(p =>
                (frames.Single(f => (f - p).Duration() < TimeSpan.FromMicroseconds(2)), p)
            ),
        ];
    }

    private static async Task<DemuxSession> OpenAsync(string clip)
    {
        var file = TestEnvironment.GetCorpusFile(clip);
        Assert.NotNull(file);
        return (DemuxSession)await new DemuxSessionFactory().OpenAsync(MediaSource.FromFile(file!));
    }

    private static async Task<DemuxPacket> FirstPacketAsync(DemuxSession session, int stream)
    {
        while (await session.ReadPacketAsync() is { } packet)
        {
            if (packet.StreamIndex == stream)
                return packet;
        }
        throw new InvalidOperationException("No packet of the stream after the seek.");
    }
}

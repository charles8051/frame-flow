using FrameFlow.Media;

namespace FrameFlow.Decoding.Tests;

/// <summary>
/// The video decoder says when it waits for a packet, having passed on every frame it could decode.
/// </summary>
public sealed class VideoDecoderInputWaitingTests : IClassFixture<FfmpegBootstrapFixture>
{
    private const string File = "test-av-h264-aac.mp4";

    public VideoDecoderInputWaitingTests(FfmpegBootstrapFixture _) { }

    [RequiresFfmpegAndCorpusFact]
    public async Task AnEmptyQueue_IsReported_UntilItsWaitEnds_AndAQueuedPacketIsNot()
    {
        await using var demux = (DemuxSession)
            await new DemuxSessionFactory().OpenAsync(MediaSource.FromFile(TestEnvironment.GetCorpusFile(File)!));
        await using var video = VideoDecoder.Open(
            demux.FormatContextPtr,
            demux.MediaInfo.VideoStreams[0].StreamIndex
        );
        var waits = new List<bool>();
        video.InputWaiting = waits.Add;

        await using var frames = video.DecodeAsync().GetAsyncEnumerator();

        // The report comes on the reader's own call, before it returns.
        var next = frames.MoveNextAsync().AsTask();
        Assert.Equal([true], waits);

        await video.FlushAsync();
        Assert.False(await next);
        Assert.Equal([true, false], waits);

        // The queue is not empty this time: nothing to report.
        await video.FlushAsync();
        await using var again = video.DecodeAsync().GetAsyncEnumerator();
        Assert.False(await again.MoveNextAsync());
        Assert.Equal([true, false], waits);
    }
}

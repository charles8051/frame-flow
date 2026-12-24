using FrameFlow.Media;
using FrameFlow.Native.Interop;

namespace FrameFlow.Decoding.Tests;

/// <summary>
/// The audio decoder says when a packet waits for room in its queue, which keeps the pump that sent
/// it from reading the video behind it.
/// </summary>
public sealed class AudioDecoderSendWaitingTests : IClassFixture<FfmpegBootstrapFixture>
{
    private const string AvFile = "test-av-h264-aac.mp4";

    public AudioDecoderSendWaitingTests(FfmpegBootstrapFixture _) { }

    [RequiresFfmpegAndCorpusFact]
    public async Task APacketThatWaitsForRoom_IsReported_UntilItsWaitEnds_AndTheFlushIsNot()
    {
        await using var demux = (DemuxSession)
            await new DemuxSessionFactory().OpenAsync(MediaSource.FromFile(TestEnvironment.GetCorpusFile(AvFile)!));
        await using var audio = new AudioDecoder(
            demux.FormatContextPtr,
            demux.MediaInfo.AudioStreams[0].StreamIndex,
            new AudioDecoderOptions { PacketQueueCapacity = 2 }
        );
        var waits = new List<bool>();
        audio.SendWaiting = waits.Add;
        using var stop = new CancellationTokenSource();

        await audio.SendPacketAsync(FFAvCodec.av_packet_alloc(), stop.Token);
        await audio.SendPacketAsync(FFAvCodec.av_packet_alloc(), stop.Token);
        Assert.Empty(waits);

        // Nothing decodes, so the queue stays full. The report comes on the sender's own call.
        var unsent = FFAvCodec.av_packet_alloc();
        var send = audio.SendPacketAsync(unsent, stop.Token).AsTask();
        Assert.Equal([true], waits);
        Assert.False(send.IsCompleted);

        var flush = audio.FlushAsync(stop.Token).AsTask();
        Assert.Equal([true], waits);
        Assert.False(flush.IsCompleted);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        Assert.Equal([true, false], waits);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flush);
        FFAvCodec.av_packet_free(ref unsent);
    }
}

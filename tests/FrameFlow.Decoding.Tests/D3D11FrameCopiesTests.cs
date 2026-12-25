using System.Runtime.InteropServices;
using FrameFlow.Decoding.Diagnostics;
using FrameFlow.Media;
using FrameFlow.Media.Diagnostics;
using FrameFlow.Native.Interop;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Decoding.Tests;

/// <summary>
/// <see cref="D3D11FrameCopies"/> on a real device: a copy holds the decoded samples and says what the frame said,
/// the decoder has its surface back, and a surface is used again only once its last holder let go (#56).
/// Runs alone: it reads the process-wide pool gauges and copy counts.
/// </summary>
[Collection(DecodePoolCollection.Name)]
public sealed class D3D11FrameCopiesTests(FfmpegBootstrapFixture fixture) : IClassFixture<FfmpegBootstrapFixture>
{
    private const string EightBit = "test-video-h264-yuv420p.mp4";

    // The decoder pads both: 1080 rows to 1088, and VP9's 320 by 240 to a multiple of 64 or 128.
    private const string Padded = "test-1080p-h264-aac.mp4";
    private const string TenBit = "test-video-vp9-yuv420p10.webm";

    private const uint BindShaderResource = 0x8;

    [RequiresHardwareDecodeBackendFact(HardwareDecodeBackendKind.D3D11Va, EightBit)]
    public Task AnEightBitCopy_HoldsTheDecodedSamples() => ACopy_HoldsTheDecodedSamples(EightBit, PixelFormat.Nv12);

    [RequiresHardwareDecodeBackendFact(HardwareDecodeBackendKind.D3D11Va, Padded)]
    public Task ACopyOfAPaddedSurface_HoldsTheDecodedSamples() => ACopy_HoldsTheDecodedSamples(Padded, PixelFormat.Nv12);

    [RequiresHardwareDecodeBackendFact(HardwareDecodeBackendKind.D3D11Va, TenBit)]
    public Task ATenBitCopy_HoldsTheDecodedSamples() => ACopy_HoldsTheDecodedSamples(TenBit, PixelFormat.P010);

    private async Task ACopy_HoldsTheDecodedSamples(string clip, PixelFormat format)
    {
        await using var video = await Video.OpenAsync(clip, fixture);
        var copies = new D3D11FrameCopies(NullLogger.Instance);
        var before = FrameCopyMetrics.Snapshot();

        // Not only the first: its slice of the decoder's texture can be 0, where a copy that ignored slices would pass.
        for (var i = 0; i < 4; i++)
        {
            using var decoded = await video.NextAsync();
            Assert.True(copies.Takes(decoded));
            using var copy = copies.Copy(decoded);

            Assert.NotNull(copy);
            Assert.Equal(format, copy.Format);
            Assert.Equal(Samples(decoded), Samples(copy));
            Assert.Equal(
                (decoded.Width, decoded.Height, decoded.Pts, decoded.HasPts, decoded.Duration, decoded.Timeline),
                (copy.Width, copy.Height, copy.Pts, copy.HasPts, copy.Duration, copy.Timeline)
            );
            Assert.Equal(
                (decoded.Matrix, decoded.SampleAspectRatio, decoded.Rotation, decoded.Backend),
                (copy.Matrix, copy.SampleAspectRatio, copy.Rotation, copy.Backend)
            );
            Assert.Equal(decoded.HwDeviceContext, copy.HwDeviceContext);
            Assert.NotEqual(decoded.HwFramesContext, copy.HwFramesContext);

            Assert.True(copy.TryGetD3D11Texture(out var texture, out var slice, out var device));
            Assert.True(decoded.TryGetD3D11Texture(out _, out _, out var decodeDevice));
            Assert.Equal((0, decodeDevice), (slice, device));
            Assert.Equal(BindShaderResource, BindFlagsOf(texture) & BindShaderResource);
        }

        Assert.Equal(4, FrameCopyMetrics.Snapshot().Since(before)[FrameCopySite.PausedFrameCopy]);
        Assert.False(copies.DeviceLost);
        copies.Release();
    }

    [RequiresHardwareDecodeBackendFact(HardwareDecodeBackendKind.D3D11Va, EightBit)]
    public async Task ACopyThatIsHeld_HoldsNoSurfaceOfTheDecoder()
    {
        await using var video = await Video.OpenAsync(EightBit, fixture);
        var copies = new D3D11FrameCopies(NullLogger.Instance);
        var held = new List<GpuVideoFrame>();
        var outstanding = DecodePoolMetrics.Outstanding;

        // More than the decoder's pool has. Were they its surfaces, the decode would wait for one.
        for (var i = 0; i < 40; i++)
        {
            using var decoded = await video.NextAsync();
            held.Add(copies.Copy(decoded)!);
        }

        Assert.Equal(outstanding, DecodePoolMetrics.Outstanding);
        Assert.Equal(40, held.Select(static f => TextureOf(f)).Distinct().Count());

        held.ForEach(static f => f.Dispose());
        Assert.Equal(outstanding, DecodePoolMetrics.Outstanding);
        copies.Release();
    }

    [RequiresHardwareDecodeBackendFact(HardwareDecodeBackendKind.D3D11Va, EightBit)]
    public async Task ASurface_IsUsedAgain_OnlyOnceItsLastHolderLetGo()
    {
        await using var video = await Video.OpenAsync(EightBit, fixture);
        var copies = new D3D11FrameCopies(NullLogger.Instance);
        using var decoded = await video.NextAsync();

        var kept = copies.Copy(decoded)!;
        var surface = TextureOf(kept);
        var samples = Samples(kept);
        var shown = kept.OnTimeline(TimelineId.Next());
        kept.Dispose();

        // The window has let go and the sink has not.
        using var later = await video.NextAsync();
        using (var second = copies.Copy(later)!)
            Assert.NotEqual(surface, TextureOf(second));
        Assert.Equal(samples, Samples(shown));

        shown.Dispose();
        using var third = copies.Copy(later)!;
        using var fourth = copies.Copy(later)!;
        Assert.Contains(surface, new[] { TextureOf(third), TextureOf(fourth) });
        copies.Release();
    }

    [RequiresHardwareDecodeBackendFact(HardwareDecodeBackendKind.D3D11Va, EightBit)]
    public async Task AfterARelease_ACopyThatIsHeldStaysValid_AndTheNextTakesANewPool()
    {
        var copies = new D3D11FrameCopies(NullLogger.Instance);
        GpuVideoFrame held, next;
        byte[] samples;
        await using (var video = await Video.OpenAsync(EightBit, fixture))
        {
            using var decoded = await video.NextAsync();
            samples = Samples(decoded);
            held = copies.Copy(decoded)!;

            copies.Release();
            next = copies.Copy(decoded)!;
            Assert.NotEqual(held.HwFramesContext, next.HwFramesContext);
            copies.Release();
        }

        // The decoder is gone too, and with it every reference to the device but the two copies'.
        Assert.Equal(samples, Samples(held));
        Assert.Equal(samples, Samples(next));
        held.Dispose();
        next.Dispose();
    }

    [RequiresHardwareDecodeBackendFact(HardwareDecodeBackendKind.D3D12Va, EightBit)]
    public async Task AD3D12Frame_IsNotTaken()
    {
        await using var video = await Video.OpenAsync(EightBit, fixture, HardwareDecodeBackendKind.D3D12Va);
        using var decoded = await video.NextAsync();

        Assert.False(new D3D11FrameCopies(NullLogger.Instance).Takes(decoded));
    }

    private static nint TextureOf(GpuVideoFrame frame)
    {
        Assert.True(frame.TryGetD3D11Texture(out var texture, out _, out _));
        return texture;
    }

    // ID3D11Texture2D::GetDesc is vtable slot 10: IUnknown's three, ID3D11DeviceChild's four, ID3D11Resource's three.
    private static unsafe uint BindFlagsOf(nint texture)
    {
        TextureDescription description;
        ((delegate* unmanaged[Stdcall]<nint, TextureDescription*, void>)(*(nint**)texture)[10])(texture, &description);
        return description.BindFlags;
    }

    /// <summary>Both planes of the frame, downloaded and tightly packed.</summary>
    private static unsafe byte[] Samples(GpuVideoFrame frame)
    {
        nint cpu = FFAvUtil.av_frame_alloc();
        try
        {
            Assert.Equal(0, FFAvUtil.av_hwframe_transfer_data(cpu, frame.NativeAvFrame, 0));
            var planes = new AvFrameAccessor(cpu);
            var rowBytes = frame.Width * (frame.Format == PixelFormat.P010 ? 2 : 1);
            var chromaRows = frame.Height / 2;
            var samples = new byte[rowBytes * (frame.Height + chromaRows)];
            for (var y = 0; y < frame.Height; y++)
                new ReadOnlySpan<byte>(planes.GetDataPointer(0) + (y * planes.GetLineSize(0)), rowBytes)
                    .CopyTo(samples.AsSpan(y * rowBytes));
            for (var y = 0; y < chromaRows; y++)
                new ReadOnlySpan<byte>(planes.GetDataPointer(1) + (y * planes.GetLineSize(1)), rowBytes)
                    .CopyTo(samples.AsSpan((frame.Height + y) * rowBytes));
            Assert.Equal(samples.Length, frame.PixelBytes);
            return samples;
        }
        finally
        {
            FFAvUtil.av_frame_free(ref cpu);
        }
    }

    /// <summary><c>D3D11_TEXTURE2D_DESC</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDescription
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public int Format;
        public uint SampleCount;
        public uint SampleQuality;
        public int Usage;
        public uint BindFlags;
        public uint CpuAccessFlags;
        public uint MiscFlags;
    }

    /// <summary>A clip's frames, decoded on hardware and left there.</summary>
    private sealed class Video : IAsyncDisposable
    {
        private readonly DemuxSession _demux;
        private readonly VideoDecoder _decoder;
        private readonly Task _feeding;
        private readonly IAsyncEnumerator<IVideoFrame> _frames;

        private Video(DemuxSession demux, VideoDecoder decoder)
        {
            (_demux, _decoder) = (demux, decoder);
            _feeding = FeedAsync();
            _frames = decoder.DecodeAsync().GetAsyncEnumerator();
        }

        public static async Task<Video> OpenAsync(
            string clip,
            FfmpegBootstrapFixture fixture,
            HardwareDecodeBackendKind backend = HardwareDecodeBackendKind.D3D11Va
        )
        {
            var demux = (DemuxSession)
                await new DemuxSessionFactory().OpenAsync(MediaSource.FromFile(TestEnvironment.GetCorpusFile(clip)!));
            var decoder = VideoDecoder.Open(
                demux.FormatContextPtr,
                demux.MediaInfo.VideoStreams[0].StreamIndex,
                new HardwareDecodeOptions { Mode = HardwareDecodeMode.Required, PreferredBackends = [backend] },
                fixture.Capabilities,
                loggerFactory: null
            );
            decoder.YieldHardwareFrames = true;
            return new Video(demux, decoder);
        }

        /// <summary>The next frame, which the caller owns.</summary>
        public async Task<GpuVideoFrame> NextAsync()
        {
            Assert.True(await _frames.MoveNextAsync());
            return Assert.IsType<GpuVideoFrame>(_frames.Current);
        }

        public async ValueTask DisposeAsync()
        {
            // Read to the end, so that the feeding ends too.
            while (await _frames.MoveNextAsync())
                _frames.Current.Dispose();
            await _feeding;
            await _frames.DisposeAsync();
            await _decoder.DisposeAsync();
            await _demux.DisposeAsync();
        }

        private async Task FeedAsync()
        {
            await Task.Yield();
            var stream = _demux.MediaInfo.VideoStreams[0].StreamIndex;
            nint read = FFAvCodec.av_packet_alloc();
            try
            {
                while (FFAvFormat.av_read_frame(_demux.FormatContextPtr, read) >= 0)
                {
                    if (new AvPacketAccessor(read).StreamIndex == stream)
                    {
                        nint clone = FFAvCodec.av_packet_alloc();
                        FFAvCodec.av_packet_ref(clone, read);
                        await _decoder.SendPacketAsync(clone);
                    }

                    FFAvCodec.av_packet_unref(read);
                }
            }
            finally
            {
                FFAvCodec.av_packet_free(ref read);
            }

            _decoder.CompletePacketQueue();
        }
    }
}

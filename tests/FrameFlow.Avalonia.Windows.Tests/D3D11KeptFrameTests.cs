using FrameFlow.Avalonia.Windows.Core;
using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Inference.D3D12.Tests;
using FrameFlow.Media;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Avalonia.Windows.Tests;

/// <summary>
/// The D3D11 converter takes a frame that a paused player kept (#56) as it takes the decoded one: the same
/// converter, on the same device, gives the same picture.
/// </summary>
[Collection(FrameCopyCountsCollection.Name)]
public sealed class D3D11KeptFrameTests
{
    private const string EightBit = "test-video-h264-yuv420p.mp4";
    private const string TenBit = "test-video-vp9-yuv420p10.webm";

    [RequiresHardwareDecodeFact(HardwareDecodeBackendKind.D3D11Va, EightBit)]
    public Task AnEightBitCopy_IsShownAsTheDecodedFrameIs() => ACopy_IsShownAsTheDecodedFrameIs(EightBit);

    [RequiresHardwareDecodeFact(HardwareDecodeBackendKind.D3D11Va, TenBit)]
    public Task ATenBitCopy_IsShownAsTheDecodedFrameIs() => ACopy_IsShownAsTheDecodedFrameIs(TenBit);

    private static async Task ACopy_IsShownAsTheDecodedFrameIs(string clip)
    {
        var frames = await Decode.FramesAsync(clip, HardwareDecodeBackendKind.D3D11Va, yieldHardware: true, count: 1);
        using var decoded = Assert.IsType<GpuVideoFrame>(Assert.Single(frames));
        var copies = new D3D11FrameCopies(NullLogger.Instance);
        using var copy = copies.Copy(decoded)!;
        // As a step to it hands it on.
        using var kept = copy.OnTimeline(TimelineId.Next());

        Assert.True(decoded.TryGetD3D11Texture(out var texture, out var slice, out var device));
        Assert.True(kept.TryGetD3D11Texture(out var keptTexture, out var keptSlice, out var keptDevice));
        Assert.Equal(device, keptDevice);
        using var converter = new D3D11Nv12SharedConverter(
            texture, decoded.Width, decoded.Height, PresenterOutput.Shader(decoded.Width, decoded.Height), NullLogger.Instance);
        using var compositor = new D3D11CompositorSide(texture);

        Assert.True(converter.ConvertInto(0, texture, slice));
        Assert.True(converter.ConvertInto(1, keptTexture, keptSlice));

        var shown = compositor.Read(converter.GetSharedHandle(0), decoded.Width, decoded.Height);
        Assert.Contains(shown, static b => b is not (0 or 255));
        Assert.Equal(shown, compositor.Read(converter.GetSharedHandle(1), kept.Width, kept.Height));
        copies.Release();
    }
}

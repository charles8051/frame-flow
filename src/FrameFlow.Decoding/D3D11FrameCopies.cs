// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.CompilerServices;
using FFmpeg.AutoGen.Abstractions;
using FrameFlow.Decoding.Core;
using FrameFlow.Media;
using FrameFlow.Media.Core;
using FrameFlow.Media.Diagnostics;
using FrameFlow.Native.Interop;
using Microsoft.Extensions.Logging;

namespace FrameFlow.Decoding;

/// <summary>
/// Copies a decoder's GPU frames into surfaces of its own, so that a frame can be kept while the decoder has
/// its surface back.
/// </summary>
internal interface IGpuFrameCopies
{
    /// <summary>
    /// Whether the device that holds the copies has been lost, which it stays. False while there are none.
    /// </summary>
    bool DeviceLost { get; }

    /// <summary>Whether <see cref="Copy"/> has a way to copy <paramref name="frame"/>.</summary>
    bool Takes(GpuVideoFrame frame);

    /// <summary>
    /// A copy of <paramref name="frame"/> on its device, which the caller owns, or null when it could not be
    /// made. The frame stays the caller's, and may be released at once.
    /// </summary>
    GpuVideoFrame? Copy(GpuVideoFrame frame);

    /// <summary>
    /// Lets go of the surfaces that no copy uses. Those in use follow as their copies are released, and the next
    /// <see cref="Copy"/> starts anew.
    /// </summary>
    void Release();
}

/// <summary>
/// <see cref="IGpuFrameCopies"/> for D3D11VA frames. The surfaces come from an FFmpeg pool on the decode device,
/// which hands one out again only once its last holder has let go.
/// </summary>
/// <remarks>
/// <para>
/// A copy is one <c>CopySubresourceRegion</c> on the device's own context, which orders it after the decode of the
/// surface and before any later one into it. The surface is cut to the frame's size, since a decoder pads its own.
/// </para>
/// <para>Not thread-safe: the caller has one call at a time under way.</para>
/// </remarks>
// [[frame-cache-adr/D4]]
internal sealed unsafe partial class D3D11FrameCopies(ILogger logger) : IGpuFrameCopies
{
    // The vtable slot of ID3D11DeviceContext::CopySubresourceRegion: IUnknown's three methods, ID3D11DeviceChild's
    // four, then 39 from VSSetConstantBuffers to RSSetScissorRects.
    private const int CopySubresourceRegionSlot = 46;

    private const uint BindShaderResource = 0x8;

    private BufferRefHandle? _pool;
    private (nint Device, int SoftwareFormat, int Width, int Height) _poolKey;

    /// <inheritdoc/>
    public bool DeviceLost =>
        _pool is { } pool
        && DeviceLoss.IsDeviceLostCode(
            DeviceRemovedReason.Query((nint)FramesOf(pool)->device_ref, HardwareDecodeBackendKind.D3D11Va)
        );

    /// <inheritdoc/>
    public bool Takes(GpuVideoFrame frame) =>
        frame.Backend == HardwareDecodeBackendKind.D3D11Va
        && frame.NativeAvFrame is var native and not 0
        && GpuFrameFormat.From(new AvFrameAccessor(native).GetHwFramesSoftwareFormat()) is not null;

    /// <inheritdoc/>
    public GpuVideoFrame? Copy(GpuVideoFrame frame)
    {
        nint copy = nint.Zero;
        try
        {
            EnsurePool(frame);

            copy = FFAvUtil.av_frame_alloc();
            if (copy == nint.Zero)
                throw new InvalidOperationException("av_frame_alloc returned null.");
            Check(FFAvUtil.av_hwframe_get_buffer(_pool!.DangerousGetHandle(), copy, 0), "av_hwframe_get_buffer");
            // Before the size, which it does not carry. The colour tags are what a presenter and a readback use.
            Check(FFAvUtil.av_frame_copy_props(copy, frame.NativeAvFrame), "av_frame_copy_props");
            ref AVFrame target = ref Unsafe.AsRef<AVFrame>((void*)copy);
            target.width = frame.Width;
            target.height = frame.Height;

            CopySurface(frame.NativeAvFrame, copy);
            FrameCopyMetrics.Record(FrameCopySite.PausedFrameCopy);

            var kept = GpuVideoFrame.CopyOf(frame, copy);
            copy = nint.Zero;
            return kept;
        }
        catch (InvalidOperationException ex)
        {
            LogCopyFailed(logger, ex, frame.Format, frame.Width, frame.Height);
            return null;
        }
        finally
        {
            if (copy != nint.Zero)
                FFAvUtil.av_frame_free(ref copy);
        }
    }

    /// <inheritdoc/>
    public void Release()
    {
        // A frame holds a reference of its own to the pool it came from.
        _pool?.Dispose();
        _pool = null;
    }

    /// <summary>A pool on the frame's device, of its format and its size rounded up to even, as 4:2:0 needs.</summary>
    private void EnsurePool(GpuVideoFrame frame)
    {
        var source = ((AVFrame*)frame.NativeAvFrame)->hw_frames_ctx;
        var sourceFrames = (AVHWFramesContext*)source->data;
        var key = (
            (nint)sourceFrames->device_ctx,
            (int)sourceFrames->sw_format,
            (frame.Width + 1) & ~1,
            (frame.Height + 1) & ~1
        );
        if (_pool is not null && key == _poolKey)
            return;

        nint pool = FFAvUtil.av_hwframe_ctx_alloc((nint)sourceFrames->device_ref);
        if (pool == nint.Zero)
            throw new InvalidOperationException("av_hwframe_ctx_alloc returned null.");

        var handle = new BufferRefHandle(pool);
        try
        {
            var context = FramesOf(handle);
            context->format = sourceFrames->format;
            context->sw_format = sourceFrames->sw_format;
            (_, _, context->width, context->height) = key;
            // No surface up front, and a texture for each: the pool makes one when every one it has is held.
            context->initial_pool_size = 0;
            ((AVD3D11VAFramesContext*)context->hwctx)->BindFlags = BindShaderResource;
            Check(FFAvUtil.av_hwframe_ctx_init(pool), "av_hwframe_ctx_init");
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        Release();
        _pool = handle;
        _poolKey = key;
    }

    private void CopySurface(nint source, nint target)
    {
        var from = new AvFrameAccessor(source);
        var to = new AvFrameAccessor(target);
        var device = (AVD3D11VADeviceContext*)FramesOf(_pool!)->device_ctx->hwctx;
        nint context = (nint)device->device_context;
        var copy = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, Box*, void>)
            (*(nint**)context)[CopySubresourceRegionSlot];
        var region = new Box(0, 0, 0, (uint)_poolKey.Width, (uint)_poolKey.Height, 1);

        // FFmpeg's lock on the context, which its own calls to it take.
        var enter = (delegate* unmanaged[Cdecl]<void*, void>)device->@lock.Pointer;
        var leave = (delegate* unmanaged[Cdecl]<void*, void>)device->unlock.Pointer;
        enter(device->lock_ctx);
        try
        {
            copy(
                context,
                (nint)to.GetDataPointer(0), (uint)(nint)to.GetDataPointer(1), 0, 0, 0,
                (nint)from.GetDataPointer(0), (uint)(nint)from.GetDataPointer(1), &region
            );
        }
        finally
        {
            leave(device->lock_ctx);
        }
    }

    private static AVHWFramesContext* FramesOf(BufferRefHandle pool) =>
        (AVHWFramesContext*)((AVBufferRef*)pool.DangerousGetHandle())->data;

    private static void Check(int result, string call)
    {
        if (result < 0)
            throw new InvalidOperationException($"{call} failed with code {result}.");
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Could not copy a {Format} frame of {Width}x{Height} on the GPU to keep it. The next steps decode again."
    )]
    private static partial void LogCopyFailed(ILogger logger, Exception exception, PixelFormat format, int width, int height);

    /// <summary><c>D3D11_BOX</c>.</summary>
    private readonly record struct Box(uint Left, uint Top, uint Front, uint Right, uint Bottom, uint Back);
}

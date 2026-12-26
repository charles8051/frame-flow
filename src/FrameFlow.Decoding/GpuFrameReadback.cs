// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding.Core;
using FrameFlow.Decoding.Internal;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Media.Core;
using FrameFlow.Media.Diagnostics;
using FrameFlow.Native.Interop;
using System.Runtime.CompilerServices;
using FFmpeg.AutoGen.Abstractions;

namespace FrameFlow.Decoding;

/// <summary>
/// Shared helper for converting a hardware-resident <c>AVFrame*</c> to
/// a packed CPU-side <see cref="CpuVideoFrame"/> in
/// <see cref="PixelFormat.Bgra32"/>. Used by
/// <see cref="GpuVideoFrame.ReadbackToCpuBgra32"/>, which
/// <c>FrameFlow.Video</c>'s <c>VideoOperators.ToCpu(id)</c> node calls
/// once per hardware frame.
/// </summary>
internal static unsafe class GpuFrameReadback
{
    /// <summary>
    /// Copies timing, aspect, range, and matrix fields from <paramref name="sourceHwFrame"/> to
    /// <paramref name="destinationCpuFrame"/>, since <c>av_hwframe_transfer_data</c> propagates none.
    /// </summary>
    internal static void CopyTransferMetadata(nint sourceHwFrame, nint destinationCpuFrame)
    {
        ref AVFrame src = ref Unsafe.AsRef<AVFrame>((void*)sourceHwFrame);
        ref AVFrame dst = ref Unsafe.AsRef<AVFrame>((void*)destinationCpuFrame);
        dst.pts = src.pts;
        dst.best_effort_timestamp = src.best_effort_timestamp;
        dst.time_base = src.time_base;
        dst.duration = src.duration;
        dst.sample_aspect_ratio = src.sample_aspect_ratio;
        dst.color_range = src.color_range;
        dst.colorspace = src.colorspace;
    }

    /// <summary>
    /// Reads back a hardware-resident <c>AVFrame</c> to a managed
    /// <see cref="CpuVideoFrame"/> in tightly-packed
    /// <see cref="PixelFormat.Bgra32"/>. <c>av_hwframe_transfer_data</c>
    /// reads it back to an intermediate CPU <c>AVFrame</c>, in NV12 or
    /// P010, and <see cref="BgraConversion"/> converts that to Bgra32 the
    /// way the software decoder converts the same stream (#792).
    /// </summary>
    internal static CpuVideoFrame ReadbackToBgra32(
        nint sourceAvFrame,
        int width,
        int height,
        TimeSpan pts,
        TimeSpan duration,
        YcbcrMatrix matrix,
        SampleAspectRatio sampleAspectRatio = default,
        VideoRotation rotation = VideoRotation.None,
        TimelineId timeline = default,
        HardwareDecodeBackendKind? backend = null
    )
    {
        // Allocate the intermediate CPU AVFrame for av_hwframe_transfer_data
        // output. Format = AV_PIX_FMT_NONE asks the transfer function to pick
        // an appropriate CPU format (typically NV12).
        nint cpuPtr = FFAvUtil.av_frame_alloc();
        if (cpuPtr == nint.Zero)
            throw new InvalidOperationException("av_frame_alloc returned null.");

        using var cpuHandle = new FrameHandle(cpuPtr);

        int transferRc = FFAvUtil.av_hwframe_transfer_data(cpuPtr, sourceAvFrame, 0);
        if (transferRc < 0)
        {
            if (backend is { } b)
            {
                int reason = DeviceRemovedReason.QueryForFrame(sourceAvFrame, b);
                if (DeviceLostException.IsDeviceLostCode(reason))
                {
                    throw new DeviceLostException(
                        $"Hardware device ({b}) was lost during frame readback (0x{reason:X8}).",
                        reason
                    );
                }
            }

            throw new InvalidOperationException(
                $"av_hwframe_transfer_data failed with code {transferRc}."
            );
        }

        CopyTransferMetadata(sourceAvFrame, cpuPtr);
        FrameCopyMetrics.Record(FrameCopySite.ReadbackDownload);

        // Convert as the software decoder converts the same stream (#792): NV12 chroma is split
        // into the planes it would have produced, the range and matrix match the source frame.
        var input = BgraConversionInput.For(
            new AvFrameAccessor(cpuPtr).Format,
            new AvFrameAccessor(cpuPtr).ColorRange,
            matrix
        );

        nint swsCtx = BgraConversion.CreateContext(width, height, input);
        if (swsCtx == nint.Zero)
        {
            throw new InvalidOperationException(
                $"sws_getContext returned null for {width}x{height} {input} to Bgra32."
            );
        }

        try
        {
            // A failed scale throws out of the fill, and the factory returns the storage.
            return CpuVideoFrame.Create(
                PixelFormat.Bgra32,
                width,
                height,
                pts,
                duration,
                timeline,
                (SwsCtx: swsCtx, Input: input, Source: cpuPtr),
                static (planes, s) => ScaleInto(planes, s.SwsCtx, s.Input, s.Source),
                pool: ExactBucketArrayPool<byte>.SharedMedia,
                sampleAspectRatio: sampleAspectRatio,
                rotation: rotation
            );
        }
        finally
        {
            FFSwScale.sws_freeContext(swsCtx);
        }
    }

    private static void ScaleInto(CpuVideoFramePlanes planes, nint swsCtx, BgraConversionInput input, nint source)
    {
        // Through BgraConversion, as the decoder does (#724, #792).
        int rows = BgraConversion.Convert(swsCtx, input, source, planes.Y, planes.Width, planes.StrideY);

        if (rows <= 0)
        {
            throw new InvalidOperationException(
                $"sws_scale returned {rows} rows for {planes.Width}x{planes.Height} GPU readback."
            );
        }

        FrameCopyMetrics.Record(FrameCopySite.ReadbackConvert);
    }
}

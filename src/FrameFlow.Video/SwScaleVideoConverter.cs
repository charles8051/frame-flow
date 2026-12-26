// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding.Core;
using FrameFlow.Media;
using FrameFlow.Media.Core;
using FrameFlow.Media.Diagnostics;
using FrameFlow.Native.Internal;
using FrameFlow.Native.Interop;

namespace FrameFlow.Video;

/// <summary>
/// <see cref="IVideoConverter"/> backed by FFmpeg's <c>libswscale</c>
/// (ADR-0037). Lazy-initializes its <c>SwsContext</c> on the first
/// <see cref="Process"/> call, observing the source frame's
/// dimensions and pixel format; rebuilds the context if any of
/// (source dims, source format, target dims, target format) change.
/// </summary>
/// <remarks>
/// Mirrors the design of <c>FfmpegAudioResampler</c> in
/// <c>FrameFlow.Audio</c>: a stateful primitive wrapped by stateless
/// pipeline operators.
/// </remarks>
internal sealed unsafe class SwScaleVideoConverter : IVideoConverter
{
    private SwsContextHandle? _sws;
    private bool _disposed;

    // The full (src dims+format, dst dims+format) shape the live _sws context was
    // built for, or null when none is built. The reuse-vs-rebuild decision over this
    // key is the pure SwsPlan.Decide predicate (§3.3); this field is the shell-owned
    // cached state it folds against.
    private SwsConfigKey? _configKey;

    public int? TargetWidth { get; }
    public int? TargetHeight { get; }
    public PixelFormat? TargetFormat { get; }

    internal SwScaleVideoConverter(int? targetWidth, int? targetHeight, PixelFormat? targetFormat)
    {
        TargetWidth = targetWidth;
        TargetHeight = targetHeight;
        TargetFormat = targetFormat;
    }

    public CpuVideoFrame Process(IVideoFrame source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ObjectDisposedException.ThrowIf(_disposed, this);

        int srcWidth = source.Width;
        int srcHeight = source.Height;
        var srcFormat = source.Format;

        // Resolve effective target shape (null → inherit from source).
        int dstWidth = TargetWidth ?? srcWidth;
        int dstHeight = TargetHeight ?? srcHeight;
        var dstFormat = TargetFormat ?? srcFormat;

        if (!VideoConverter.IsSupportedOutputFormat(dstFormat))
        {
            throw new NotSupportedException(
                $"Output format {dstFormat} is not yet supported. The initial drop supports "
                    + "Bgra32 and Rgba32 only."
            );
        }

        var cpuData = source.ToCpu();

        // Identity fast path: avoid creating or running SwsContext when format and dimensions match,
        // while still allocating a distinct CpuVideoFrame and recording OperatorConvert (ADR-0081).
        if (srcFormat == dstFormat && srcWidth == dstWidth && srcHeight == dstHeight)
        {
            return CpuVideoFrame.Create(
                dstFormat,
                dstWidth,
                dstHeight,
                source.Pts,
                source.Duration,
                source.Timeline,
                cpuData,
                static (planes, src) => CopyPackedIdentity(planes, src),
                sampleAspectRatio: source.SampleAspectRatio,
                rotation: source.Rotation,
                colorRange: source.ColorRange,
                colorMatrix: source.ColorMatrix
            );
        }

        EnsureSwsContext(
            srcWidth, srcHeight, srcFormat, source.ColorMatrix, source.ColorRange, dstWidth, dstHeight, dstFormat);

        // The output is a single packed plane, 4 bpp for both Bgra32 and
        // Rgba32, tightly packed: the factory's layout, which avoids
        // surprises for sinks that assume tight packing. A failed scale
        // throws out of the fill, and the factory returns the storage.
        return CpuVideoFrame.Create(
            dstFormat,
            dstWidth,
            dstHeight,
            source.Pts,
            source.Duration,
            // The converted frame is the same picture, on the same timeline (ADR-0084).
            source.Timeline,
            (Sws: _sws!.DangerousGetHandle(), Source: cpuData, SrcHeight: srcHeight),
            static (planes, s) => ScaleInto(planes, s.Sws, s.Source, s.SrcHeight),
            // The same picture on another grid shows at the same shape (#542).
            sampleAspectRatio: DisplaySize.ScaledSampleAspectRatio(
                source.SampleAspectRatio, srcWidth, srcHeight, dstWidth, dstHeight),
            rotation: source.Rotation
        );
    }

    private static void CopyPackedIdentity(CpuVideoFramePlanes planes, CpuFrameData source)
    {
        var srcSpan = source.PlaneY.Span;
        var dstSpan = planes.Y;
        if (source.StrideY == planes.StrideY && srcSpan.Length >= dstSpan.Length)
        {
            srcSpan[..dstSpan.Length].CopyTo(dstSpan);
        }
        else
        {
            int rowBytes = Math.Min(source.StrideY, planes.StrideY);
            for (int row = 0; row < planes.Height; row++)
                srcSpan.Slice(row * source.StrideY, rowBytes).CopyTo(dstSpan.Slice(row * planes.StrideY, rowBytes));
        }

        FrameCopyMetrics.Record(FrameCopySite.OperatorConvert);
    }

    private static unsafe void ScaleInto(
        CpuVideoFramePlanes planes,
        nint sws,
        CpuFrameData source,
        int srcHeight
    )
    {
        // Pin the source planes. For packed input (Bgra32, Rgba32)
        // PlaneU/PlaneV are empty and we just pin PlaneY. For YUV
        // we pin all three. Pinning empty ReadOnlyMemory yields a
        // null pointer, which is what swscale expects for "unused
        // plane."
        using var pinY = source.PlaneY.Pin();
        using var pinU = source.PlaneU.Pin();
        using var pinV = source.PlaneV.Pin();

        byte** srcSlice = stackalloc byte*[4];
        srcSlice[0] = (byte*)pinY.Pointer;
        srcSlice[1] = (byte*)pinU.Pointer;
        srcSlice[2] = (byte*)pinV.Pointer;
        srcSlice[3] = null;

        int* srcStrides = stackalloc int[4];
        srcStrides[0] = source.StrideY;
        srcStrides[1] = source.StrideU;
        srcStrides[2] = source.StrideV;
        srcStrides[3] = 0;

        // Through PackedConversion, as the decoder does: at some widths swscale leaves the end
        // of a tightly packed row unwritten or writes past it (#724).
        int rowsWritten = PackedConversion.Scale(
            sws,
            srcSlice,
            srcStrides,
            srcHeight,
            planes.Y,
            planes.Width,
            planes.StrideY,
            bytesPerPixel: 4
        );

        if (rowsWritten <= 0)
        {
            throw new InvalidOperationException(
                $"sws_scale returned {rowsWritten} rows for a {source.Width}x{srcHeight} → "
                    + $"{planes.Width}x{planes.Height} conversion."
            );
        }

        FrameCopyMetrics.Record(FrameCopySite.OperatorConvert);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _sws?.Dispose();
        _sws = null;
        _configKey = null;
    }

    // -------------------------------------------------------------------------
    // SwsContext management
    // -------------------------------------------------------------------------

    private void EnsureSwsContext(
        int srcWidth,
        int srcHeight,
        PixelFormat srcFormat,
        ColorMatrix srcMatrix,
        ColorRange srcRange,
        int dstWidth,
        int dstHeight,
        PixelFormat dstFormat
    )
    {
        var requested = SwsPlan.KeyFor(
            srcWidth,
            srcHeight,
            srcFormat,
            srcMatrix,
            srcRange,
            dstWidth,
            dstHeight,
            dstFormat
        );

        // Pure decision (§3.3): a live, valid context built for the same key is reusable.
        // An invalidated handle is treated as "no context" by clearing the cached key first,
        // so the predicate sees the real situation.
        if (_sws is null || _sws.IsInvalid)
            _configKey = null;

        if (SwsPlan.Decide(_configKey, requested) == SwsPlanDecision.Reuse)
            return;

        // Rebuild: dispose the stale context, then build one for the requested shape.
        _sws?.Dispose();
        _sws = null;
        _configKey = null;

        int srcAvFormat = MapToAvPixelFormat(srcFormat);
        int dstAvFormat = MapToAvPixelFormat(dstFormat);

        nint ctx = FFSwScale.sws_getContext(
            srcWidth,
            srcHeight,
            srcAvFormat,
            dstWidth,
            dstHeight,
            dstAvFormat,
            FFSwScale.SwsBilinear,
            srcFilter: nint.Zero,
            dstFilter: nint.Zero,
            param: nint.Zero
        );

        if (ctx == nint.Zero)
        {
            throw new InvalidOperationException(
                $"sws_getContext returned null for {srcWidth}x{srcHeight} {srcFormat} → "
                    + $"{dstWidth}x{dstHeight} {dstFormat}."
            );
        }

        if (SwsPlan.IsYuvFormat(srcFormat) && (dstFormat is PixelFormat.Bgra32 or PixelFormat.Rgba32))
        {
            nint coefficients = FFSwScale.sws_getCoefficients(BgraConversionInput.SwsMatrix(requested.SrcMatrix));
            int rc = FFSwScale.sws_setColorspaceDetails(
                ctx,
                coefficients,
                ColorRanges.IsFull(requested.SrcRange) ? 1 : 0,
                FFSwScale.sws_getCoefficients(FFSwScale.SwsCsDefault),
                0,
                0,
                1 << 16,
                1 << 16
            );
            if (rc < 0)
            {
                FFSwScale.sws_freeContext(ctx);
                throw new InvalidOperationException(
                    $"sws_setColorspaceDetails failed ({rc}) for {srcWidth}x{srcHeight} {srcFormat} -> {dstFormat}."
                );
            }
        }

        _sws = new SwsContextHandle(ctx);
        _configKey = requested;
    }

    private static int MapToAvPixelFormat(PixelFormat format) =>
        format switch
        {
            PixelFormat.Bgra32 => FFSwScale.AvPixFmtBgra,
            PixelFormat.Rgba32 => FFSwScale.AvPixFmtRgba,
            PixelFormat.Yuv420P => FFSwScale.AvPixFmtYuv420P,
            PixelFormat.Nv12 => FFSwScale.AvPixFmtNv12,
            PixelFormat.Yuyv422 => FFSwScale.AvPixFmtYuyv422,
            PixelFormat.Uyvy422 => FFSwScale.AvPixFmtUyvy422,
            PixelFormat.P010 => throw new NotSupportedException(
                "PixelFormat.P010 is GPU-only and cannot be converted with SwScaleVideoConverter; read back to Bgra32 instead."
            ),
            _ => throw new ArgumentException(
                $"Pixel format {format} is not mapped to an AVPixelFormat.",
                nameof(format)
            ),
        };
}

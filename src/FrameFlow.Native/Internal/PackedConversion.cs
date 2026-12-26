// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Native.Core;
using FrameFlow.Native.Interop;

namespace FrameFlow.Native.Internal;

/// <summary>
/// Runs <c>sws_scale</c> into one packed plane of tightly packed rows, such as a
/// <see cref="PixelFormat.Bgra32"/> frame's, so that every pixel of every row is
/// written and nothing past the plane is (#724). <see cref="ConversionPitch"/> has the reason.
/// </summary>
internal static unsafe class PackedConversion
{
    /// <summary>
    /// Converts <paramref name="sourceHeight"/> source rows into <paramref name="destination"/>,
    /// whose rows are <paramref name="width"/> pixels of <paramref name="bytesPerPixel"/> bytes
    /// and <paramref name="stride"/> bytes long with no padding. Returns what <c>sws_scale</c>
    /// returned: the rows written, or a negative error.
    /// </summary>
    public static int Scale(
        nint swsContext,
        byte** sourcePlanes,
        int* sourceStrides,
        int sourceHeight,
        Span<byte> destination,
        int width,
        int stride,
        int bytesPerPixel
    )
    {
        if (width <= 0 || sourceHeight <= 0 || stride <= 0 || bytesPerPixel <= 0 || destination.IsEmpty)
            return 0;

        int minRowBytes = checked(width * bytesPerPixel);
        if (stride < minRowBytes)
            throw new ArgumentOutOfRangeException(
                nameof(stride),
                stride,
                $"Stride must be at least {minRowBytes} bytes for {width} pixels at {bytesPerPixel} Bpp."
            );

        int pitch = ConversionPitch.For(width, bytesPerPixel);
        if (pitch == stride)
            return ScaleInto(swsContext, sourcePlanes, sourceStrides, sourceHeight, destination, stride);

        int rows = destination.Length / stride;
        if (rows <= 0)
            return 0;

        int paddedBytes = checked(pitch * rows);
        byte[] padded = ExactBucketArrayPool<byte>.SharedMedia.Rent(paddedBytes);
        try
        {
            int written = ScaleInto(
                swsContext,
                sourcePlanes,
                sourceStrides,
                sourceHeight,
                padded.AsSpan(0, paddedBytes),
                pitch
            );

            int copyRows = Math.Min(written, rows);
            for (int row = 0; row < copyRows; row++)
                padded.AsSpan(row * pitch, stride).CopyTo(destination.Slice(row * stride, stride));

            return written;
        }
        finally
        {
            ExactBucketArrayPool<byte>.SharedMedia.Return(padded);
        }
    }

    private static int ScaleInto(
        nint swsContext,
        byte** sourcePlanes,
        int* sourceStrides,
        int sourceHeight,
        Span<byte> destination,
        int pitch
    )
    {
        fixed (byte* plane = destination)
        {
            // sws_scale expects 4 destination plane pointers/strides even for packed
            // single-plane output formats like BGRA. Passing 1-element arrays lets the
            // native code read past the stack buffer, which can corrupt memory and crash
            // the runtime with an ExecutionEngineException.
            byte** planes = stackalloc byte*[4];
            planes[0] = plane;
            planes[1] = null;
            planes[2] = null;
            planes[3] = null;

            int* strides = stackalloc int[4];
            strides[0] = pitch;
            strides[1] = 0;
            strides[2] = 0;
            strides[3] = 0;

            return FFSwScale.sws_scale(
                swsContext,
                sourcePlanes,
                sourceStrides,
                0,
                sourceHeight,
                planes,
                strides
            );
        }
    }
}

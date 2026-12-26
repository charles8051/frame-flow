// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.InteropServices;
using FrameFlow.Media;

namespace FrameFlow.Video.Core;

/// <summary>
/// Pure geometry validation, metadata transforms, and managed packed-32bpp pixel kernels
/// backing <see cref="VideoOperators"/> (<c>Crop</c>, <c>Rotate</c>, <c>Flip</c>, <c>Pad</c>).
/// Zero IO, zero clock, zero unsafe code, zero mutable state.
/// </summary>
internal static class VideoGeometryCore
{
    private const int BytesPerPixel32 = 4;

    /// <summary>Returns <see langword="true"/> for packed 32-bit RGB formats supported directly.</summary>
    public static bool IsSupportedPacked32(PixelFormat format) =>
        format is PixelFormat.Bgra32 or PixelFormat.Rgba32;

    /// <summary>
    /// Packs <paramref name="color"/> into a native-endian 32-bit value whose in-memory byte order
    /// matches <paramref name="format"/>.
    /// </summary>
    public static uint PackColor(FrameColor color, PixelFormat format)
    {
        Span<byte> bytes = stackalloc byte[BytesPerPixel32];
        switch (format)
        {
            case PixelFormat.Bgra32:
                bytes[0] = color.B;
                bytes[1] = color.G;
                bytes[2] = color.R;
                bytes[3] = color.A;
                break;
            case PixelFormat.Rgba32:
                bytes[0] = color.R;
                bytes[1] = color.G;
                bytes[2] = color.B;
                bytes[3] = color.A;
                break;
            default:
                throw new NotSupportedException(
                    $"Pixel format {format} is not supported by geometry operators. Insert ConvertPixelFormat(PixelFormat.Bgra32) first."
                );
        }

        return MemoryMarshal.Read<uint>(bytes);
    }

    /// <summary>Validates that a crop rectangle lies strictly within source bounds.</summary>
    public static void ValidateCrop(int srcWidth, int srcHeight, int x, int y, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (x > srcWidth - width)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                width,
                $"Crop rectangle [x={x}, width={width}] exceeds source width {srcWidth}."
            );
        }
        if (y > srcHeight - height)
        {
            throw new ArgumentOutOfRangeException(
                nameof(height),
                height,
                $"Crop rectangle [y={y}, height={height}] exceeds source height {srcHeight}."
            );
        }
    }

    /// <summary>Returns the output dimensions after rotating by <paramref name="rotation"/>.</summary>
    public static (int Width, int Height) RotateDimensions(
        int srcWidth,
        int srcHeight,
        VideoRotation rotation
    ) =>
        rotation switch
        {
            VideoRotation.None or VideoRotation.Clockwise180 => (srcWidth, srcHeight),
            VideoRotation.Clockwise90 or VideoRotation.Clockwise270 => (srcHeight, srcWidth),
            _ => throw new ArgumentOutOfRangeException(
                nameof(rotation),
                rotation,
                "Undefined VideoRotation value."
            ),
        };

    /// <summary>Returns the sample aspect ratio after rotating by <paramref name="rotation"/>.</summary>
    public static SampleAspectRatio RotateSampleAspectRatio(
        SampleAspectRatio sar,
        VideoRotation rotation
    ) =>
        sar.IsKnown && rotation is VideoRotation.Clockwise90 or VideoRotation.Clockwise270
            ? new SampleAspectRatio(sar.Denominator, sar.Numerator)
            : sar;

    /// <summary>Validates target canvas dimensions and computes source placement offsets.</summary>
    public static (int X, int Y) ComputePadOffsets(
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        int? offsetX,
        int? offsetY
    )
    {
        if (targetWidth < srcWidth)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetWidth),
                targetWidth,
                $"Pad target width ({targetWidth}) must be >= source width ({srcWidth})."
            );
        }
        if (targetHeight < srcHeight)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetHeight),
                targetHeight,
                $"Pad target height ({targetHeight}) must be >= source height ({srcHeight})."
            );
        }

        var x = offsetX ?? ((targetWidth - srcWidth) / 2);
        var y = offsetY ?? ((targetHeight - srcHeight) / 2);
        if (x < 0 || x > targetWidth - srcWidth)
        {
            throw new ArgumentOutOfRangeException(
                nameof(offsetX),
                x,
                $"Pad horizontal offset ({x}) places a {srcWidth}px frame outside {targetWidth}px target width."
            );
        }
        if (y < 0 || y > targetHeight - srcHeight)
        {
            throw new ArgumentOutOfRangeException(
                nameof(offsetY),
                y,
                $"Pad vertical offset ({y}) places a {srcHeight}px frame outside {targetHeight}px target height."
            );
        }

        return (x, y);
    }

    /// <summary>Copies a rectangular region from a packed 32bpp source buffer into a destination buffer.</summary>
    public static void CropPacked32(
        ReadOnlySpan<byte> src,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        int x,
        int y,
        int width,
        int height
    )
    {
        var rowBytes = width * BytesPerPixel32;
        var srcXOffset = x * BytesPerPixel32;
        for (var row = 0; row < height; row++)
        {
            src.Slice(((y + row) * srcStride) + srcXOffset, rowBytes)
                .CopyTo(dst.Slice(row * dstStride, rowBytes));
        }
    }

    /// <summary>Rotates a packed 32bpp frame orthogonally into <paramref name="dst"/>.</summary>
    public static void RotatePacked32(
        ReadOnlySpan<byte> src,
        int srcWidth,
        int srcHeight,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        VideoRotation rotation
    )
    {
        if (rotation == VideoRotation.None)
        {
            var rowBytes = srcWidth * BytesPerPixel32;
            for (var y = 0; y < srcHeight; y++)
                src.Slice(y * srcStride, rowBytes).CopyTo(dst.Slice(y * dstStride, rowBytes));
            return;
        }

        var dstPixels = MemoryMarshal.Cast<byte, uint>(dst);
        var srcStridePx = srcStride / BytesPerPixel32;
        var dstStridePx = dstStride / BytesPerPixel32;
        var srcPixels = MemoryMarshal.Cast<byte, uint>(src);

        switch (rotation)
        {
            case VideoRotation.Clockwise90:
                for (var y = 0; y < srcHeight; y++)
                {
                    var srcRow = srcPixels.Slice(y * srcStridePx, srcWidth);
                    var dstX = srcHeight - 1 - y;
                    for (var x = 0; x < srcWidth; x++)
                        dstPixels[(x * dstStridePx) + dstX] = srcRow[x];
                }
                break;

            case VideoRotation.Clockwise180:
                for (var y = 0; y < srcHeight; y++)
                {
                    var srcRow = srcPixels.Slice(y * srcStridePx, srcWidth);
                    var dstRow = dstPixels.Slice((srcHeight - 1 - y) * dstStridePx, srcWidth);
                    for (var x = 0; x < srcWidth; x++)
                        dstRow[srcWidth - 1 - x] = srcRow[x];
                }
                break;

            case VideoRotation.Clockwise270:
                for (var y = 0; y < srcHeight; y++)
                {
                    var srcRow = srcPixels.Slice(y * srcStridePx, srcWidth);
                    for (var x = 0; x < srcWidth; x++)
                        dstPixels[((srcWidth - 1 - x) * dstStridePx) + y] = srcRow[x];
                }
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(rotation),
                    rotation,
                    "Undefined VideoRotation value."
                );
        }
    }

    /// <summary>Mirrors a packed 32bpp frame horizontally, vertically, or both into <paramref name="dst"/>.</summary>
    public static void FlipPacked32(
        ReadOnlySpan<byte> src,
        int width,
        int height,
        int srcStride,
        Span<byte> dst,
        int dstStride,
        VideoFlip flip
    )
    {
        var flipH = (flip & VideoFlip.Horizontal) != 0;
        var flipV = (flip & VideoFlip.Vertical) != 0;

        if (!flipH)
        {
            var rowBytes = width * BytesPerPixel32;
            for (var y = 0; y < height; y++)
            {
                var dstY = flipV ? height - 1 - y : y;
                src.Slice(y * srcStride, rowBytes).CopyTo(dst.Slice(dstY * dstStride, rowBytes));
            }
            return;
        }

        var srcPixels = MemoryMarshal.Cast<byte, uint>(src);
        var dstPixels = MemoryMarshal.Cast<byte, uint>(dst);
        var srcStridePx = srcStride / BytesPerPixel32;
        var dstStridePx = dstStride / BytesPerPixel32;

        for (var y = 0; y < height; y++)
        {
            var dstY = flipV ? height - 1 - y : y;
            var srcRow = srcPixels.Slice(y * srcStridePx, width);
            var dstRow = dstPixels.Slice(dstY * dstStridePx, width);
            for (var x = 0; x < width; x++)
                dstRow[width - 1 - x] = srcRow[x];
        }
    }

    /// <summary>Fills <paramref name="dst"/> with <paramref name="packedColor"/> and blits <paramref name="src"/> at the offset.</summary>
    public static void PadPacked32(
        ReadOnlySpan<byte> src,
        int srcWidth,
        int srcHeight,
        int srcStride,
        Span<byte> dst,
        int dstWidth,
        int dstHeight,
        int dstStride,
        int offsetX,
        int offsetY,
        uint packedColor
    )
    {
        var dstPixels = MemoryMarshal.Cast<byte, uint>(dst);
        var dstStridePx = dstStride / BytesPerPixel32;
        for (var y = 0; y < dstHeight; y++)
            dstPixels.Slice(y * dstStridePx, dstWidth).Fill(packedColor);

        var rowBytes = srcWidth * BytesPerPixel32;
        var dstXOffset = offsetX * BytesPerPixel32;
        for (var y = 0; y < srcHeight; y++)
        {
            src.Slice(y * srcStride, rowBytes)
                .CopyTo(dst.Slice(((offsetY + y) * dstStride) + dstXOffset, rowBytes));
        }
    }
}

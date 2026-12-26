// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using Microsoft.Extensions.Logging;

namespace FrameFlow.Player;

/// <summary>
/// Options controlling one-shot frame and thumbnail extraction via
/// <see cref="FrameFlowPass.ExtractFrameAsync(string, TimeSpan, FrameExtractionOptions?, CancellationToken)"/>
/// and
/// <see cref="FrameFlowPass.ExtractThumbnailsAsync(string, IReadOnlyList{TimeSpan}, FrameExtractionOptions?, CancellationToken)"/>.
/// </summary>
public sealed record FrameExtractionOptions
{
    /// <summary>
    /// Optional target width in pixels. When only <see cref="Width"/> is set, height scales to
    /// preserve aspect ratio.
    /// </summary>
    public int? Width { get; init; }

    /// <summary>
    /// Optional target height in pixels. When only <see cref="Height"/> is set, width scales to
    /// preserve aspect ratio.
    /// </summary>
    public int? Height { get; init; }

    /// <summary>
    /// Optional target packed RGB format (<see cref="PixelFormat.Bgra32"/> or
    /// <see cref="PixelFormat.Rgba32"/>). <see langword="null"/> keeps the decoded CPU format.
    /// </summary>
    public PixelFormat? Format { get; init; }

    /// <summary>When <see langword="true"/>, skips non-keyframe packets for faster thumbnail scrubbing.</summary>
    public bool KeyframesOnly { get; init; }

    /// <summary>Hardware decode policy used by the underlying pass.</summary>
    public HardwareDecodeMode HardwareDecode { get; init; } = HardwareDecodeMode.Auto;

    /// <summary>Color matrix override passed to the software decoder for YUV-to-RGB conversion.</summary>
    public ColorMatrix ColorMatrix { get; init; } = ColorMatrix.Auto;

    /// <summary>Software decoder thread count (<c>0</c> = FFmpeg default).</summary>
    public int DecoderThreads { get; init; }

    /// <summary>Optional logger factory for the underlying pass.</summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Validates option values, throwing on out-of-range or unsupported settings.</summary>
    public void Validate()
    {
        if (Width is { } w && w <= 0)
            throw new ArgumentOutOfRangeException(nameof(Width), w, "Width must be positive.");
        if (Height is { } h && h <= 0)
            throw new ArgumentOutOfRangeException(nameof(Height), h, "Height must be positive.");
        if (Format is { } fmt && fmt is not (PixelFormat.Bgra32 or PixelFormat.Rgba32))
        {
            throw new NotSupportedException(
                $"Pixel format {fmt} is not supported for frame extraction. Use Bgra32, Rgba32, or null."
            );
        }
        if (!Enum.IsDefined(HardwareDecode))
            throw new ArgumentOutOfRangeException(nameof(HardwareDecode), HardwareDecode, "Undefined HardwareDecodeMode.");
        if (!Enum.IsDefined(ColorMatrix))
            throw new ArgumentOutOfRangeException(nameof(ColorMatrix), ColorMatrix, "Undefined ColorMatrix.");
        ArgumentOutOfRangeException.ThrowIfNegative(DecoderThreads);
    }
}

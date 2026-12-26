// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Video;

/// <summary>
/// An 8-bit-per-channel RGBA fill color used by <see cref="VideoOperators.Pad"/>.
/// </summary>
/// <param name="R">Red channel (0–255).</param>
/// <param name="G">Green channel (0–255).</param>
/// <param name="B">Blue channel (0–255).</param>
/// <param name="A">Alpha channel (0–255). Defaults to opaque (255).</param>
public readonly record struct FrameColor(byte R, byte G, byte B, byte A = 255)
{
    /// <summary>Opaque black (<c>RGBA(0, 0, 0, 255)</c>).</summary>
    public static FrameColor Black => new(0, 0, 0, 255);

    /// <summary>Fully transparent black (<c>RGBA(0, 0, 0, 0)</c>).</summary>
    public static FrameColor Transparent => new(0, 0, 0, 0);
}

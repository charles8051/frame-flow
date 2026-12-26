// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Media;

/// <summary>
/// The sample range a YUV video frame carries (#388).
/// </summary>
/// <remarks>
/// RGB formats always cover the full sample range and ignore this property. YUV converters and
/// presenters treat <see cref="Unspecified"/> as <see cref="Limited"/>, matching FFmpeg and DXGI
/// defaults for video streams that omit a range tag.
/// </remarks>
public enum ColorRange
{
    /// <summary>No range was signalled. YUV consumers treat this as <see cref="Limited"/>.</summary>
    Unspecified = 0,

    /// <summary>
    /// Studio (MPEG/TV) range: luma 16 to 235 and chroma 16 to 240 in 8-bit terms, scaled with
    /// bit depth (64 to 940 and 64 to 960 at 10 bits).
    /// </summary>
    Limited = 1,

    /// <summary>
    /// Full (PC/JPEG) range: every code the bit depth holds (0 to 255 at 8 bits, 0 to 1023 at
    /// 10 bits).
    /// </summary>
    Full = 2,
}

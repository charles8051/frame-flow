// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Video;

/// <summary>
/// Mirroring axes applied by <see cref="VideoOperators.Flip"/>.
/// </summary>
[Flags]
public enum VideoFlip
{
    /// <summary>No mirroring (copies the frame).</summary>
    None = 0,

    /// <summary>Mirrors pixels left-to-right.</summary>
    Horizontal = 1,

    /// <summary>Mirrors pixels top-to-bottom.</summary>
    Vertical = 2,

    /// <summary>Mirrors both axes (equivalent to a 180-degree rotation).</summary>
    Both = Horizontal | Vertical,
}

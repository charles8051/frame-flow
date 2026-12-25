// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Playback.Diagnostics;

/// <summary>
/// The decoded frames the current playlist item keeps while it is paused, and how the steps that looked for
/// their frame there went. The counts start again with each item that is loaded.
/// </summary>
public sealed record PausedFrameCacheSnapshot
{
    /// <summary>How many frames are kept.</summary>
    public int Frames { get; init; }

    /// <summary>The pixel data of those frames, in bytes.</summary>
    public long Bytes { get; init; }

    /// <summary>The time from the oldest frame kept to the newest.</summary>
    public TimeSpan Covered { get; init; }

    /// <summary>
    /// The steps answered from the frames kept, including those that found there is no frame to step to.
    /// </summary>
    public long Hits { get; init; }

    /// <summary>The steps that decoded while frames were kept. A larger limit can turn these into hits.</summary>
    public long MissesInWindow { get; init; }

    /// <summary>The steps that decoded with no frames kept, as the first step after a pause does.</summary>
    public long MissesWithoutWindow { get; init; }

    /// <summary>No frames, and nothing counted.</summary>
    public static PausedFrameCacheSnapshot Empty { get; } = new();
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

namespace FrameFlow.Playback;

/// <summary>How a request to show a frame ended.</summary>
public enum FrameLandingOutcome
{
    /// <summary>The frame was handed to the video sink. It may not be on the screen yet.</summary>
    Shown,

    /// <summary>
    /// There is no frame to show: the item has no moving video, no video sink takes it, or a seek
    /// that plays on went past the last frame. The seek itself was carried out.
    /// </summary>
    NoFrame,

    /// <summary>
    /// A newer command took its place, or the player was disposed. A seek may have been carried out
    /// before that or not.
    /// </summary>
    Superseded,

    /// <summary>A step only: the frame before it has not landed. Nothing was done.</summary>
    Busy,
}

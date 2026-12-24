// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

namespace FrameFlow.Playback;

/// <summary>Which way a step moves a paused player.</summary>
internal enum StepDirection
{
    /// <summary>To the first frame with a later time than the one shown.</summary>
    Forward,

    /// <summary>To the last frame with an earlier time than the one shown.</summary>
    Backward,
}

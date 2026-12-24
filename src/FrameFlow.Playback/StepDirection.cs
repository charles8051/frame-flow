// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Playback;

/// <summary>Which way a step moves a paused player.</summary>
public enum StepDirection
{
    /// <summary>To the first frame with a later time than the one shown.</summary>
    Forward,

    /// <summary>To the last frame with an earlier time than the one shown.</summary>
    Backward,
}

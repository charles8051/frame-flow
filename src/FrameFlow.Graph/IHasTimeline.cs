// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Graph;

/// <summary>
/// A graph item that belongs to a playback timeline (ADR-0084): frames, audio buffers,
/// captions, and derived items. Defaults to <see cref="TimelineId.None"/> so existing
/// implementations keep compiling and report none unless they store one (#818).
/// </summary>
public interface IHasTimeline
{
    /// <summary>
    /// The timeline this item belongs to, or <see cref="TimelineId.None"/> when unknown.
    /// </summary>
    TimelineId Timeline => TimelineId.None;
}

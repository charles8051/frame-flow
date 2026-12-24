// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Graph;

namespace FrameFlow.Playback;

/// <summary>What became of a request to show a frame.</summary>
/// <param name="Outcome">Whether a frame was shown, and why not when none was.</param>
/// <param name="PresentationTime">
/// The frame's presentation time when <paramref name="Outcome"/> is
/// <see cref="FrameLandingOutcome.Shown"/>, and zero otherwise.
/// </param>
/// <param name="Timeline">
/// The timeline the frame carries when <paramref name="Outcome"/> is
/// <see cref="FrameLandingOutcome.Shown"/>, and <see cref="TimelineId.None"/> otherwise. A sink that
/// needs to know when the frame was on screen matches it with <paramref name="PresentationTime"/>.
/// </param>
public readonly record struct FrameLanding(
    FrameLandingOutcome Outcome,
    TimeSpan PresentationTime,
    TimelineId Timeline
);

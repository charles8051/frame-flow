// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Media.Core;

namespace FrameFlow.Playback.Core;

/// <summary>What a caller that waits for a frame is told of its landing.</summary>
// [[frame-step-adr/D6]]
internal static class FrameLandingResult
{
    public static Result<FrameLanding> Superseded { get; } = Of(FrameLandingOutcome.Superseded);

    public static Result<FrameLanding> From(StillFrameLanding landing, TimelineId timeline) =>
        landing.Kind switch
        {
            StillFrameLandingKind.Shown => Result<FrameLanding>.Ok(
                new FrameLanding(FrameLandingOutcome.Shown, landing.Time, timeline)
            ),
            StillFrameLandingKind.None => Of(FrameLandingOutcome.NoFrame),
            StillFrameLandingKind.Superseded => Superseded,
            _ => Result<FrameLanding>.Fail(ErrorOf(landing.Error)),
        };

    private static Result<FrameLanding> Of(FrameLandingOutcome outcome) =>
        Result<FrameLanding>.Ok(new FrameLanding(outcome, TimeSpan.Zero, TimelineId.None));

    // A sink's failure carries what the sink threw, as the error raised for that same failure does.
    private static PlaybackError ErrorOf(Exception? error) =>
        error is null
            ? new PlaybackError(ErrorCategory.InvalidOperation, "The seek was refused, so its frame was not shown.")
            : new PlaybackError(
                MediaErrorClassification.Categorize(error, ErrorCategory.System),
                error.Message,
                error is SinkFailedException { InnerException: { } thrown } ? thrown : error
            );
}

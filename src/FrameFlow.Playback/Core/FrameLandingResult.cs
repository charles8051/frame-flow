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
            StillFrameLandingKind.None => NoFrame,
            StillFrameLandingKind.Superseded => Superseded,
            StillFrameLandingKind.Busy => Of(FrameLandingOutcome.Busy),
            StillFrameLandingKind.Refused => Refused(landing.Refusal),
            _ => Result<FrameLanding>.Fail(ErrorOf(landing.Error)),
        };

    /// <summary>For a step that cannot be done, which so changed nothing.</summary>
    // [[frame-step-adr/D9]]
    public static Result<FrameLanding> Refused(ItemRefusal refusal) =>
        Result<FrameLanding>.Fail(
            refusal == ItemRefusal.CannotSeek
                ? new PlaybackError(ErrorCategory.Source, "The source cannot be sought, so it cannot be stepped.")
                : new PlaybackError(
                    ErrorCategory.InvalidOperation,
                    "Only a paused item with moving video, and a sink to show it, can be stepped."
                )
        );

    public static Result<FrameLanding> NoFrame { get; } = Of(FrameLandingOutcome.NoFrame);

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

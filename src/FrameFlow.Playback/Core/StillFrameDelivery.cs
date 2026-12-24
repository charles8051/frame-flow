// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

namespace FrameFlow.Playback.Core;

/// <summary>One request to a pacer in a still run to present one frame.</summary>
/// <param name="Number">The number the core issued with it. The answer carries it back.</param>
/// <param name="After">
/// For a forward step, the time of the frame shown, which the frame has to be later than. Null for
/// the first frame of a run.
/// </param>
internal readonly record struct StillFrameRequest(long Number, TimeSpan? After);

/// <summary>What a pacer in a still run does next.</summary>
internal enum StillFrameDeliveryAction
{
    /// <summary>Nothing until the request, the ring, the present in flight or the input changes.</summary>
    Wait,

    /// <summary>Present the first frame left in the ring, as the answer to the request.</summary>
    Present,

    /// <summary>Answer the request that there is no frame.</summary>
    None,
}

/// <summary>The decision on one look at the ring.</summary>
/// <param name="Action">What to do.</param>
/// <param name="Release">
/// How many frames to take off the front of the ring and dispose first. After a
/// <see cref="StillFrameDeliveryAction.Wait"/> too: frames the request passes over would otherwise
/// fill the ring and keep out the one it waits for.
/// </param>
/// <param name="Answers">The number of the request this answers, or null when it answers none.</param>
internal readonly record struct StillFrameDeliveryDecision(
    StillFrameDeliveryAction Action,
    int Release,
    long? Answers
);

/// <summary>
/// Which frame a pacer in a still run presents, and when it answers that there is none. Pure: the
/// request and the ring in, a decision out. The clock is not an input.
/// </summary>
internal static class StillFrameDelivery
{
    /// <param name="request">The request not yet answered, or null when there is none.</param>
    /// <param name="ring">The times of the frames in the ring, in order. Null for one that has none.</param>
    /// <param name="presentInFlight">Whether a call to the sink has not returned.</param>
    /// <param name="inputComplete">Whether no more frames will reach the ring.</param>
    public static StillFrameDeliveryDecision Decide(
        StillFrameRequest? request,
        ReadOnlySpan<TimeSpan?> ring,
        bool presentInFlight,
        bool inputComplete)
    {
        // A still run presents nothing unasked, and one frame at a time. [[frame-step-adr/D4]]
        if (request is not { } asked || presentInFlight)
            return new(StillFrameDeliveryAction.Wait, Release: 0, Answers: null);

        for (var i = 0; i < ring.Length; i++)
        {
            // A frame with no time cannot be reported, nor told to be later than the one shown.
            if (ring[i] is { } at && (asked.After is not { } shown || at > shown))
                return new(StillFrameDeliveryAction.Present, Release: i, Answers: asked.Number);
        }

        return inputComplete
            ? new(StillFrameDeliveryAction.None, ring.Length, asked.Number)
            : new(StillFrameDeliveryAction.Wait, ring.Length, Answers: null);
    }
}

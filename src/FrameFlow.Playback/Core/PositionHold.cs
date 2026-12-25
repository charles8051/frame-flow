// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Playback.Core;

/// <summary>What shows that an item is playing: how far its sound and its picture have got.</summary>
/// <param name="Sound">The reading of the audio clock that masters the item.</param>
/// <param name="ShownFrame">The time of the last frame shown, or null when the run has shown none.</param>
internal readonly record struct PlayedSoFar(TimeSpan Sound, TimeSpan? ShownFrame);

/// <summary>
/// Where the position of an audio-mastered item stands from the moment it is set playing until something
/// of it has been heard or seen. The decoder may walk from a keyframe to reach the first of it, and the
/// position does not run through that walk.
/// </summary>
/// <param name="At">The position the item was set playing from.</param>
/// <param name="Before">What had been played when it was set playing.</param>
// [[position-waits-for-the-audio-clock/D1]]
internal readonly record struct PositionHold(TimeSpan At, PlayedSoFar Before)
{
    /// <summary>
    /// The position the item has reached if it has begun to play, or null while the position still stands
    /// at <see cref="At"/>.
    /// </summary>
    /// <remarks>
    /// The sound decides once it moves. The frame at <see cref="At"/> is shown before the sound moves, so
    /// it says nothing. A later frame does: it is shown while the audio clock is still only where the
    /// sound has ended or never comes, and there the picture is all that plays.
    /// </remarks>
    public TimeSpan? Reached(PlayedSoFar now)
    {
        if (now.Sound > Before.Sound)
            return now.Sound;
        return now.ShownFrame is { } frame && frame != Before.ShownFrame && frame > At ? frame : null;
    }
}

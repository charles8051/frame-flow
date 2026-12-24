// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

namespace FrameFlow.Media;

/// <summary>
/// A video sink that is told whether the player's position clock runs, so it can tell a wait the
/// user asked for from one the player owes (#680).
/// </summary>
/// <remarks>
/// <para>
/// <b>Who tells it.</b> The item runtime that is attached to the player, each time it starts,
/// pauses, resumes, seats or stops the position clock. A runtime prepared ahead does not touch that
/// clock, and says nothing. A pass, a camera and a graph built by hand have no such clock and say
/// nothing either, so a sink takes the clock to be running until it is told otherwise.
/// </para>
/// <para>
/// <b>Why the clock.</b> It stops when the user pauses and stays stopped however frames are
/// delivered meanwhile. The gates do not say as much: a paused item prepared ahead shuts its own
/// over a sink another item is playing to. And a player that has run out of frames does not stop
/// it, so a real stall still counts as one.
/// </para>
/// <para>
/// Internal, like <see cref="IClaimForwardingSink"/>: a sink that wraps another without being one
/// of the library's does not pass this on, and the sink beneath it judges every wait as if the
/// clock ran.
/// </para>
/// </remarks>
internal interface IPlaybackClockObserver
{
    /// <summary>
    /// The position clock was changed, and now runs or does not. Told again when nothing changed.
    /// </summary>
    /// <remarks>
    /// Called on the player's own thread, possibly while a frame is being presented. It returns
    /// without waiting for a present, and does not throw.
    /// </remarks>
    /// <param name="running">Whether the clock runs: started, and neither paused nor stopped.</param>
    void OnPlaybackClock(bool running);
}

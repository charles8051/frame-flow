// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Playback.Core;

/// <summary>
/// Pure state for handing a video pacer's master clock from an audio sink's sample clock to a
/// monotonic wallclock once the audio stream has ended and drained (#671).
/// </summary>
/// <remarks>
/// <para>
/// When a file's audio track ends before its video track, the audio sink's sample clock stops at
/// the last played sample. Without a hand-off, every remaining video frame waits out the pacer's
/// safety wait cap before presenting. Once the audio branch completes and
/// <see cref="FrameFlow.Media.IAudioSink.DrainAsync"/> finishes, this state anchors a monotonic
/// wallclock continuation at the drained audio position and tracks pause/resume over the tail.
/// </para>
/// <para>
/// <see cref="Paused"/> is tracked even before <see cref="HandedOff"/> becomes <see langword="true"/>,
/// so a pause that arrives while the audio sink is draining enters the handed-off phase paused at
/// the drained position rather than advancing while paused.
/// </para>
/// </remarks>
internal readonly record struct AudioEndClockState(
    bool HandedOff,
    TimeSpan AnchorPosition,
    long AnchorTicks,
    bool Paused,
    TimeSpan PausedAt
)
{
    /// <summary>Follows the audio clock, unpaused.</summary>
    public static AudioEndClockState Initial => default;

    /// <summary>Returns to following the audio clock for a new run, preserving pause state.</summary>
    public AudioEndClockState ResetForRun(bool paused) =>
        new(HandedOff: false, AnchorPosition: TimeSpan.Zero, AnchorTicks: 0, Paused: paused, PausedAt: TimeSpan.Zero);

    /// <summary>
    /// Hands the master clock over to monotonic time anchored at <paramref name="drainedPosition"/>.
    /// Idempotent: if already handed off, returns this state unchanged.
    /// </summary>
    public AudioEndClockState OnAudioDrained(TimeSpan drainedPosition, long nowTicks) =>
        HandedOff
            ? this
            : new AudioEndClockState(
                HandedOff: true,
                AnchorPosition: drainedPosition,
                AnchorTicks: nowTicks,
                Paused: Paused,
                PausedAt: drainedPosition
            );

    /// <summary>Pauses the clock, freezing the continuation at the current position if handed off.</summary>
    public AudioEndClockState OnPause(TimeSpan audioLatest, long nowTicks, long ticksPerSecond)
    {
        if (Paused)
            return this;
        if (!HandedOff)
            return this with { Paused = true };

        var current = Read(audioLatest, nowTicks, ticksPerSecond);
        return this with { Paused = true, PausedAt = current };
    }

    /// <summary>Resumes the clock, re-anchoring the continuation at <see cref="PausedAt"/> if handed off.</summary>
    public AudioEndClockState OnResume(long nowTicks)
    {
        if (!Paused)
            return this;
        if (!HandedOff)
            return this with { Paused = false };

        return this with
        {
            Paused = false,
            AnchorPosition = PausedAt,
            AnchorTicks = nowTicks,
        };
    }

    /// <summary>
    /// Computes the clock position to publish. Before hand-off, returns <paramref name="audioLatest"/>.
    /// After hand-off, returns <see cref="PausedAt"/> when paused or
    /// <see cref="AnchorPosition"/> plus monotonic elapsed time (clamped non-negative).
    /// </summary>
    public TimeSpan Read(TimeSpan audioLatest, long nowTicks, long ticksPerSecond)
    {
        if (!HandedOff)
            return audioLatest;
        if (Paused)
            return PausedAt;
        return AnchorPosition + Elapsed(AnchorTicks, nowTicks, ticksPerSecond);
    }

    /// <summary>
    /// Returns how long to wait until <paramref name="target"/> is reached:
    /// <see cref="TimeSpan.Zero"/> if already due, a positive duration when handed off and running,
    /// or <see langword="null"/> when the caller should wait on the inner audio clock (not handed off)
    /// or wait for resume/recheck (handed off and paused).
    /// </summary>
    public TimeSpan? TimeUntil(TimeSpan target, TimeSpan audioLatest, long nowTicks, long ticksPerSecond)
    {
        var current = Read(audioLatest, nowTicks, ticksPerSecond);
        if (current >= target)
            return TimeSpan.Zero;
        if (!HandedOff || Paused)
            return null;
        return target - current;
    }

    private static TimeSpan Elapsed(long startTicks, long nowTicks, long ticksPerSecond)
    {
        if (ticksPerSecond <= 0 || nowTicks <= startTicks)
            return TimeSpan.Zero;
        var delta = (Int128)(nowTicks - startTicks) * TimeSpan.TicksPerSecond / ticksPerSecond;
        if (delta <= 0)
            return TimeSpan.Zero;
        return delta > long.MaxValue ? TimeSpan.MaxValue : TimeSpan.FromTicks((long)delta);
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Playback.Core;

namespace FrameFlow.Playback;

/// <summary>
/// The position clock, over the player's own or the one its caller gave, that can hold its position while
/// it runs. An item that the audio masters is set playing before its first sound is decoded, and the
/// position stands until that sound is heard (#903).
/// </summary>
/// <remarks>
/// The hold ends inside a read of <see cref="Position"/>, which asks how far the item has played. Nothing
/// watches the sound in between, and the reading is the one at that moment however late it comes.
/// </remarks>
// [[position-waits-for-the-audio-clock/D2]]
internal sealed class HoldingPlaybackClock(IPlaybackClock inner) : IPlaybackClock
{
    private readonly Lock _gate = new();
    private Held? _held;

    public TimeSpan Position
    {
        get
        {
            Held? held;
            lock (_gate)
                held = _held;
            if (held is null)
                return inner.Position;

            // Asked outside the lock: it takes the sink's own, under which a sink may call its owner.
            var reached = held.Hold.Reached(held.Played());
            lock (_gate)
            {
                if (ReferenceEquals(_held, held))
                {
                    if (reached is not { } position)
                        return held.Hold.At;
                    // Seated under the lock: a start, a seek or a stop lets the hold go first, so it waits
                    // here and moves the clock after this, never before.
                    _held = null;
                    inner.Seek(position);
                    return position;
                }
                if (_held is { } newer)
                    return newer.Hold.At;
            }
            return inner.Position;
        }
    }

    public bool IsRunning => inner.IsRunning;

    public bool IsPaused => inner.IsPaused;

    /// <summary>
    /// Holds the position at <paramref name="at"/> until <paramref name="played"/> shows that the item has
    /// begun to play, or the clock is next moved. Called with the clock running.
    /// </summary>
    /// <param name="at">The position to hold.</param>
    /// <param name="before">What had been played before the item was set playing.</param>
    /// <param name="played">Reads what has been played.</param>
    public void HoldAt(TimeSpan at, PlayedSoFar before, Func<PlayedSoFar> played)
    {
        var held = new Held(new PositionHold(at, before), played);
        lock (_gate)
            _held = held;
    }

    public void Start(TimeSpan startPosition)
    {
        LetGo();
        inner.Start(startPosition);
    }

    public void Pause()
    {
        // Read first, so a hold that is over ends at what was played and one that is not leaves the clock
        // where it stood.
        var position = Position;
        inner.Pause();
        lock (_gate)
        {
            if (_held is null)
                return;
            _held = null;
            inner.Seek(position);
        }
    }

    public void Resume()
    {
        LetGo();
        inner.Resume();
    }

    public void Seek(TimeSpan position)
    {
        LetGo();
        inner.Seek(position);
    }

    public void Stop()
    {
        LetGo();
        inner.Stop();
    }

    private void LetGo()
    {
        lock (_gate)
            _held = null;
    }

    private sealed record Held(PositionHold Hold, Func<PlayedSoFar> Played);
}

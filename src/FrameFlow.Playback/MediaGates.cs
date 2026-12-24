// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Media;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback;

/// <summary>
/// The pause gates of an item's graph, with the two timers that have to follow them: the pacer's
/// wait cap and the decode pool's watchdog. The core chooses an <see cref="ItemGates"/>, and
/// <see cref="Set"/> applies all of it.
/// </summary>
/// <remarks>
/// <para>
/// The gates and the pacer's cap are one decision, so they move together here. The pacer knows only
/// the clock, and a clock that is stopped because the item is paused looks exactly like a stalled
/// one, which is how a pause came to force-present the ring a frame at a time (#127).
/// </para>
/// <para>
/// Holders stop releasing while the item is paused, so a decoder parked at its pool budget is
/// waiting on purpose, and its watchdog is suspended for as long (ADR-0081, decision 5).
/// </para>
/// </remarks>
/// <param name="suspendPoolWatchdog">Suspends the video decoder's pool watchdog, or arms it.</param>
internal sealed class MediaGates(Action<bool> suspendPoolWatchdog)
{
    // Shut from construction, so frames don't drain before the first play opens them.
    private ItemGates _current = ItemGates.Closed;

    /// <summary>The gate between the video source and the pacer.</summary>
    public PausableGate<IVideoFrame> Video { get; } = new(initiallyOpen: false);

    /// <summary>The gate between the audio source and the audio sink.</summary>
    public PausableGate<PcmAudioBuffer> Audio { get; } = new(initiallyOpen: false);

    /// <summary>
    /// Seats a new pacer's cap on the gates it is born into: a runtime prepared while paused (a
    /// playlist advance in the middle of a pause) must not arm the cap against a stopped clock.
    /// </summary>
    public void Seat(ClockSelectVideoSink pacer)
    {
        // Not the video gate, which a still run opens over a stopped clock.
        if (_current != ItemGates.Open)
            pacer.Pause();
    }

    /// <summary>Applies <paramref name="gates"/>, over <paramref name="pacer"/> if the item has one.</summary>
    public void Set(ItemGates gates, ClockSelectVideoSink? pacer)
    {
        switch (gates)
        {
            case ItemGates.Closed:
                Video.Close();
                Audio.Close();
                pacer?.Pause();
                suspendPoolWatchdog(true);
                break;
            case ItemGates.Open:
                suspendPoolWatchdog(false);
                pacer?.Resume();
                Video.Open();
                Audio.Open();
                break;
            case ItemGates.Still:
                // The video gate last, so no frame reaches a pacer whose cap is still armed.
                // [[frame-step-adr/D1]]
                Audio.Close();
                pacer?.Pause();
                suspendPoolWatchdog(true);
                Video.Open();
                break;
            case ItemGates.StillWithoutAudio:
                // [[frame-step-adr/D2]]
                Audio.Release();
                pacer?.Pause();
                suspendPoolWatchdog(true);
                Video.Open();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(gates), gates, "Not a state of the gates.");
        }
        _current = gates;
    }
}

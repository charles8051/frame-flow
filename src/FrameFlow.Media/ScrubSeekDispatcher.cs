// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Media.Core;

namespace FrameFlow.Media;

/// <summary>
/// Coalescing, single-in-flight dispatcher for scrub seeks. Keeps at most one
/// seek outstanding: rapid calls during a drag overwrite one pending slot, so
/// only the latest target is issued when the current seek finishes. The target
/// a scrub ends on is always sent, and always last (commit-on-release).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> A slider drag raises value changes dozens of times
/// per second. Firing a seek on each one floods the playback engine: every
/// request triggers a full demux-seek + decoder-flush + decode-forward cycle,
/// which is what makes scrubbing stutter. Coalescing collapses the burst to a
/// rate the engine can actually sustain while still honouring the user's final
/// drop position.
/// </para>
/// <para>
/// <b>Two kinds of seek.</b> The targets of a drag (<see cref="Drag"/>) go to a
/// seek that ends when its frame has been shown, so each one sent shows its
/// picture before the next is sent. A final target (<see cref="Request"/>, or the last of
/// a drag at <see cref="EndDrag"/>) goes to a seek that ends once it is accepted. It
/// does not wait for a drag's frame, which may never come: the wait is cancelled and the
/// final target sent at once.
/// </para>
/// <para>
/// <b>State / IO / timing split.</b> Which seek is sent next is a pure step
/// (<c>ScrubSeekState</c>), and the seek IO is injected as async delegates. There is no
/// timer and no clock: the cadence is whatever the caller's value changes and
/// the engine's seek latency produce. That keeps it deterministically testable
/// with a fake seek delegate whose completion the test drives.
/// </para>
/// <para>
/// <b>Threading.</b> Not thread-safe: every member must be touched from a
/// single context (for a UI seek bar, the UI thread). The seek delegates are
/// awaited without <c>ConfigureAwait(false)</c>, so their continuations resume on
/// the caller's synchronization context and the dispatcher's state never leaves
/// that thread. A fault from one seek is swallowed so later targets are still sent:
/// fatal seek failures surface through the player's own state machine, not here.
/// </para>
/// </remarks>
public sealed class ScrubSeekDispatcher
{
    private readonly Func<TimeSpan, Task> _seek;
    private readonly Func<TimeSpan, CancellationToken, Task> _seekToFrame;
    private ScrubSeekState _state;
    private CancellationTokenSource? _wait;

    /// <summary>A dispatcher whose drag sends its targets as any other target is sent.</summary>
    /// <param name="seek">
    /// Performs the actual seek to the given target. Awaited one at a time;
    /// its continuation must resume on the caller's context (do not apply
    /// <c>ConfigureAwait(false)</c> inside it if the caller relies on
    /// single-threaded access, as the seek bar does).
    /// </param>
    public ScrubSeekDispatcher(Func<TimeSpan, Task> seek)
    {
        ArgumentNullException.ThrowIfNull(seek);
        _seek = seek;
        _seekToFrame = (target, _) => seek(target);
    }

    /// <summary>A dispatcher whose drag waits for the frame of each target it sends.</summary>
    /// <param name="seek">
    /// Performs the seek to a final target, and completes once it is accepted. Its continuation
    /// must resume on the caller's context.
    /// </param>
    /// <param name="seekToFrame">
    /// Performs the seek to a target of a drag, and completes once its frame has been shown, or it
    /// is known that none will be. Its token is cancelled when a final target takes its place.
    /// </param>
    public ScrubSeekDispatcher(Func<TimeSpan, Task> seek, Func<TimeSpan, CancellationToken, Task> seekToFrame)
    {
        ArgumentNullException.ThrowIfNull(seek);
        ArgumentNullException.ThrowIfNull(seekToFrame);
        _seek = seek;
        _seekToFrame = seekToFrame;
    }

    /// <summary>
    /// The most recently requested target. While <see cref="IsSeeking"/> is
    /// true this is where the thumb should be pinned — the engine has not
    /// necessarily reached it yet, so reading the live position instead would
    /// snap the thumb backwards and then forwards.
    /// </summary>
    public TimeSpan LastRequested => _state.LastRequested;

    /// <summary>True while a seek is outstanding (including a queued follow-up).</summary>
    public bool IsSeeking => _state.InFlight is not null;

    /// <summary>
    /// Seeks to a final target, such as a click's or a key's. If such a seek is
    /// already running the target is stashed and supersedes any earlier un-issued
    /// target; otherwise it is sent immediately, in place of a drag's seek if one
    /// is running.
    /// </summary>
    public void Request(TimeSpan target) => Take(_state.Commit(target));

    /// <summary>
    /// Seeks to a target a drag passes over, once the seek before it has ended.
    /// Follow the last one with <see cref="EndDrag"/>.
    /// </summary>
    public void Drag(TimeSpan target) => Take(_state.Drag(target));

    /// <summary>
    /// Ends the drag: its last target is final, and is sent without waiting for a frame.
    /// Does nothing when no <see cref="Drag"/> came since the last final target.
    /// </summary>
    public void EndDrag() => Take(_state.EndDrag());

    private void Take(ScrubStep step)
    {
        // Before the cancellation, which may run the abandoned seek's end in here.
        _state = step.State;
        if (step.AbandonsWait)
            _wait?.Cancel();
        if (step.Send is { } seek)
            _ = SendAsync(seek);
    }

    /// <summary>Sends one seek, and the next when it has ended. Never faults.</summary>
    private async Task SendAsync(ScrubSeek seek)
    {
        try
        {
            if (seek.AwaitsFrame)
            {
                _wait = new CancellationTokenSource();
                await _seekToFrame(seek.Target, _wait.Token);
            }
            else
            {
                await _seek(seek.Target);
            }
        }
        catch
        {
            // Swallow so a single failed seek doesn't abandon the
            // targets queued behind it. Fatal failures route the
            // player to its Error state independently of this.
        }
        Take(_state.Ended(seek.Number));
    }
}

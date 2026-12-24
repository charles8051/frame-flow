// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Graph;
using FrameFlow.Graph.Core;
using FrameFlow.Media;

namespace FrameFlow.Avalonia.Core;

/// <summary>
/// The wait before a frame reached the sink, set against how long the frame before it was meant
/// to show (#576). Pure.
/// </summary>
/// <param name="Interval">How long after the previous frame this one arrived.</param>
/// <param name="Held">
/// The previous frame's <see cref="IVideoFrame.Duration"/>: one frame interval for video, the whole
/// dwell for a still. Zero when the frame did not say.
/// </param>
/// <param name="NewTimeline">
/// Whether this frame is the first of a timeline other than the previous frame's (ADR-0084). The
/// wait before it is then the player moving on, such as sitting at Ended until it is given the next
/// item, and is never a stall (#624).
/// </param>
/// <param name="Paused">
/// How much of <paramref name="Interval"/> the player's position clock stood still for. The user
/// asked for that part of the wait, so it is not judged (#680).
/// </param>
internal readonly record struct PresentGap(
    TimeSpan Interval,
    TimeSpan Held,
    bool NewTimeline = false,
    TimeSpan Paused = default
)
{
    /// <summary>
    /// How late a frame may arrive, past the end of the previous frame's display, before the wait
    /// counts as a stall.
    /// </summary>
    public static readonly TimeSpan StallThreshold = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The part of <see cref="Interval"/> in which a frame could have been due: all of it but
    /// <see cref="Paused"/>.
    /// </summary>
    public TimeSpan Waited => Interval > Paused ? Interval - Paused : TimeSpan.Zero;

    /// <summary>
    /// How much longer than the previous frame's display <see cref="Waited"/> was. Zero when this
    /// frame arrived in time. A negative <see cref="Held"/> counts as zero.
    /// </summary>
    public TimeSpan Overrun
    {
        get
        {
            var held = Held > TimeSpan.Zero ? Held : TimeSpan.Zero;
            return Waited > held ? Waited - held : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// <see langword="true"/> when upstream stopped delivering: the frame arrived more than
    /// <see cref="StallThreshold"/> after the previous frame finished showing, on the same
    /// timeline.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A still held through <see cref="MediaSource.FromStill"/> is one frame whose duration is the
    /// dwell, and the next item's first frame follows it a dwell later by design. Measured from the
    /// still's arrival that is a gap of seconds; measured from the end of its display it is the
    /// transition, which is what a stall is judged on.
    /// </para>
    /// <para>
    /// A <see cref="NewTimeline"/> wait is not judged at all: it is how long the player took to move
    /// on, which can be any length.
    /// </para>
    /// <para>
    /// A pause is taken out of the wait rather than excusing it. What came before the pause and what
    /// comes after the resume are waits while playing, and together they are how late the frame is on
    /// the player's own clock.
    /// </para>
    /// </remarks>
    public bool IsStall => !NewTimeline && Overrun > StallThreshold;
}

/// <summary>
/// Remembers when the last frame arrived and how long it is meant to show, so the wait before the
/// next frame can be judged against it (#576). Pure: the caller supplies each arrival, and the next
/// state is returned rather than stored.
/// </summary>
/// <remarks>
/// <para>
/// <b>A new timeline starts it over (ADR-0084, #624).</b> The tracker follows the timeline of the
/// frames it is given with a <see cref="TimelineFollower"/>, because a sink receives them in the
/// player's order. The first frame of a new timeline (the next item, a seek, a loop) is not judged
/// on the wait before it: that wait is the player moving to another timeline, such as sitting at
/// the end of one item until it is given the next, and not upstream stopping partway through a
/// timeline. Its <see cref="PresentGap"/> says so with <see cref="PresentGap.NewTimeline"/>, so the
/// caller can still record the wait. Frames after it are judged from it. Were frames of two
/// timelines ever to interleave, each change would only start the tracker over: a wait could go
/// unjudged, but none would be reported as a stall.
/// </para>
/// <para>
/// A frame on <see cref="TimelineId.None"/> belongs to the timeline being followed, and the first
/// id the tracker sees is adopted without starting over, so frames from a source that carries no
/// timeline are judged as they were before timelines.
/// </para>
/// <para>
/// <b>Time only passes while the player's clock runs (#680).</b> A pause keeps the timeline, so the
/// frame after it cannot be told from a late one by its id. <see cref="FollowClock"/> says when the
/// clock stops and runs again, and the time between is taken out of the wait. So:
/// </para>
/// <list type="bullet">
/// <item><description>A pause then Play is not a stall, however long the pause and however many
/// there were.</description></item>
/// <item><description>A stall that began before the pause still is one, once what was waited on
/// either side of the pause passes the threshold. The pause did not cause it.</description></item>
/// <item><description>A resume whose first frame is slow to come is a stall when it comes later than
/// the threshold after the clock runs again. The player is playing, and owes a frame.</description></item>
/// <item><description>A gap that began just before the pause counts only for what came before it,
/// and a frame partway through its display when paused still has the rest of it to
/// show.</description></item>
/// <item><description>Frames that arrive while the clock is stopped, such as those of a paused seek
/// or step, are never stalls, whatever the time between them. The next wait starts from the last
/// of them.</description></item>
/// </list>
/// <para>
/// A tracker nothing tells about a clock takes it to be running, which is what a source without a
/// player needs.
/// </para>
/// </remarks>
internal readonly struct PresentGapTracker
{
    // Null until the first frame: there is no gap before it.
    private readonly TimeSpan? _lastArrival;
    private readonly TimeSpan _lastDuration;
    private readonly TimelineFollower _timeline;

    // When the clock stopped, or null while it runs, which is also what the default value says.
    private readonly TimeSpan? _stoppedAt;

    // How long the clock stood still since the last frame, in the stops that have ended.
    private readonly TimeSpan _paused;

    private PresentGapTracker(
        TimeSpan? lastArrival,
        TimeSpan lastDuration,
        TimelineFollower timeline,
        TimeSpan? stoppedAt,
        TimeSpan paused
    )
    {
        _lastArrival = lastArrival;
        _lastDuration = lastDuration;
        _timeline = timeline;
        _stoppedAt = stoppedAt;
        _paused = paused;
    }

    /// <summary>
    /// The timeline the last frame was judged on: the last id a frame named, which a frame on
    /// <see cref="TimelineId.None"/> belongs to as well, or <see cref="TimelineId.None"/> before any
    /// frame named one.
    /// </summary>
    public TimelineId Timeline => _timeline.Current;

    /// <summary>
    /// Folds in whether the player's position clock runs, as of <paramref name="at"/>. Being told
    /// what it already knows changes nothing.
    /// </summary>
    /// <param name="running">Whether the clock runs.</param>
    /// <param name="at">When, on the clock <see cref="Observe"/> is given arrivals on.</param>
    /// <returns>The next state.</returns>
    public PresentGapTracker FollowClock(bool running, TimeSpan at) =>
        (running, _stoppedAt) switch
        {
            (false, null) => new(_lastArrival, _lastDuration, _timeline, at, _paused),
            (true, { } stopped) => new(_lastArrival, _lastDuration, _timeline, null, _paused + (at - stopped)),
            _ => this,
        };

    /// <summary>
    /// Folds in a frame that arrived at <paramref name="arrival"/>, is meant to show for
    /// <paramref name="duration"/> and belongs to <paramref name="timeline"/>.
    /// </summary>
    /// <param name="arrival">When the frame arrived, on any clock that only moves forward.</param>
    /// <param name="duration">The frame's <see cref="IVideoFrame.Duration"/>.</param>
    /// <param name="timeline">The frame's <see cref="IFrame.Timeline"/>.</param>
    /// <returns>
    /// The next state, and the gap before this frame, judged on the previous frame's duration.
    /// <see langword="null"/> for the first frame. For the first frame of a new timeline, a gap
    /// marked <see cref="PresentGap.NewTimeline"/>, which is never a stall.
    /// </returns>
    public (PresentGapTracker Next, PresentGap? Gap) Observe(
        TimeSpan arrival,
        TimeSpan duration,
        TimelineId timeline
    ) =>
        (
            // A clock still stopped is stopped from here on, as far as the next frame's wait goes.
            new PresentGapTracker(
                arrival,
                duration,
                _timeline.Follow(timeline),
                stoppedAt: _stoppedAt is null ? null : arrival,
                paused: TimeSpan.Zero
            ),
            _lastArrival is { } last
                ? new PresentGap(
                    arrival - last,
                    _lastDuration,
                    _timeline.StartsNewTimeline(timeline),
                    // A pause is left out of the wait (ADR-0084, decision 5 as amended for #680).
                    _paused + (_stoppedAt is { } stopped ? arrival - stopped : TimeSpan.Zero)
                )
                : null
        );
}

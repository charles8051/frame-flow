// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Media.Core;
using FrameFlow.Media.Diagnostics;
using FrameFlow.Playback.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Playback;

/// <summary>
/// The <b>imperative shell</b> of presenter-side select-by-clock pacing
/// (ADR-0057 Stage 2). Decorates the real video <see cref="IVideoSink"/>: it
/// accepts decoded frames into a small PTS-ordered ring
/// (<see cref="ClockSelectBuffer"/>, the pure core) and delivers exactly the
/// frame that is due "now" on the master <see cref="IClockSource"/> to the inner
/// sink, dropping any late frames.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this replaces <see cref="PaceUntil"/> on the single-sink video
/// path.</b> The old pacing operator awaited the clock <i>while holding the
/// frame inside the graph operator</i>, and the graph edges were capacity-1: on
/// the zero-copy path that pinned a D3D11VA decode-texture slice across the wait
/// with <b>no slack</b>, so a single long wait drained the FFmpeg-default
/// hwframe pool and stalled the decoder (the confirmed choppiness +
/// lockstep-drop coupling, perf survey §A1/§A4). Here the clock wait happens in
/// this shell, not in the graph operator: the graph's 1→1 sink-pump hands each
/// frame to <see cref="PresentAsync"/> and is released the moment it returns, so
/// no decode lease is ever held <i>inside the graph</i> across a clock wait.
/// </para>
/// <para>
/// <b>Backpressure, not free-running.</b> The decoder still runs at ~real-time:
/// <see cref="PresentAsync"/> blocks (async) when the ring is full, which
/// backpressures the graph sink-pump → the capacity-1 edges → the decoder, so it
/// stays only a few frames (the ring depth) ahead of the clock. The improvement
/// over PaceUntil is the <b>depth of that slack</b> (a few frames vs. one held
/// frame) and that <b>late frames are dropped</b> (their lease returns at once)
/// instead of one frame being pinned for the entire wait. A misaligned/stalled
/// clock therefore degrades to choppy-but-alive (cap → present + drop) rather
/// than a frozen pool.
/// </para>
/// <para>
/// <b>Pacing stays sink-agnostic.</b> Because the decorator wraps whatever
/// <see cref="IVideoSink"/> the consumer supplied (Avalonia zero-copy,
/// <c>WriteableBitmap</c>, SDL, headless/test), every single-sink path stays
/// correctly paced — a clip no longer "plays" in &lt;100&#160;ms on a fast host.
/// The downstream presenter keeps its own latest-wins render tick; it now only
/// ever receives clock-selected frames, so latest-wins there is harmless.
/// </para>
/// <para>
/// <b>End-of-stream is real-time-gated.</b> Because frames arrive at decode rate,
/// graph completion does not mean the clip finished playing. The session marks
/// input complete (<see cref="SignalInputComplete"/>) and awaits
/// <see cref="WaitForDrainAsync"/> — which fires only once the last buffered
/// frame has been delivered at clock cadence — before raising Ended. This keeps
/// a no-audio <c>RepeatMode.One</c> loop ticking once per clip-duration rather
/// than at decode speed. <see cref="BeginRun"/> resets that state per run.
/// </para>
/// <para>
/// <b>A still run is not paced.</b> In one, the clock is stopped and the pacer presents only what
/// <see cref="RequestStillFrame"/> asks for, one frame for each request
/// (<see cref="StillFrameDelivery"/>). The ring fills behind it and holds the decoder there.
/// </para>
/// <para>
/// <b>A sink that throws (#703).</b> A call to the inner sink's
/// <c>OnFormatChangedAsync</c> or <c>PresentAsync</c> that throws costs the frame it was for, and
/// delivery goes on with the next one. Failures are reported through the session's
/// recoverable-error path, at most one in each <see cref="SinkFailureRun.ReportInterval"/>. The
/// run of failures belongs to the sink and goes on across the pacers over it
/// (<see cref="VideoSinkFailures"/>). A failure that makes more than
/// <see cref="SinkFailureRun.MaxConsecutiveFailures"/> in a row is reported as a fault, and
/// delivery stops until the session disposes the pacer; so does anything else that would end the
/// delivery loop. A frame whose format the sink refused never reaches its <c>PresentAsync</c>: the
/// next frame announces the format again first (<see cref="VideoFormatAnnouncer"/>).
/// </para>
/// <para>
/// <b>Lifecycle / ownership.</b> Constructed and owned by
/// <see cref="SubstrateSession"/> around the consumer's sink. The decorator does
/// <b>not</b> own the inner sink (ADR-0044: sessions are users, not owners, of
/// sinks) — <see cref="DisposeAsync"/> tears down the delivery loop and disposes
/// only buffered frames, never the inner sink. The session calls
/// <see cref="Flush"/> at a seek/loop discontinuity so pre-seek frames never
/// present against the post-seek timeline.
/// </para>
/// <para>
/// <b>Threading.</b> <see cref="PresentAsync"/> may be called from any graph
/// pump thread; the delivery loop runs on its own task. A single lock guards the
/// ring. The inner sink's <c>PresentAsync</c> is invoked only from the delivery
/// loop (one frame at a time, in order), matching the single-writer expectation
/// every <see cref="IVideoSink"/> already has from the graph.
/// </para>
/// </remarks>
internal sealed partial class ClockSelectVideoSink : IVideoSink
{
    /// <summary>
    /// Default ring depth. Small so that at most ~this many GPU decode-texture
    /// slices are pinned at once (the FFmpeg-default D3D11VA pool is modest),
    /// while still giving the decoder enough read-ahead that a single late wakeup
    /// (Windows ~15&#160;ms timer granularity) doesn't instantly starve the pool —
    /// a couple of frames of slack turn "every late wakeup drops a frame" into
    /// "only sustained lateness drops" (perf survey §A4).
    /// </summary>
    public const int DefaultCapacity = 3;

    private readonly IVideoSink _inner;
    private readonly IClockSource _clock;
    private readonly ILogger _logger;
    private readonly int _capacity;
    private readonly TimeSpan _maxWait;

    // Supplies the three real-time timers in this type: the settle backstop and the two
    // maxWait caps. Injectable because those are the production timers the tests race —
    // #78 is a 120 ms Task.Delay in a test losing to the 250 ms backstop below on a loaded
    // macOS runner, with only 130 ms between them and no upper bound on the sleep. Driving
    // them from a fake provider is what lets a test say "the backstop has not fired" as a
    // fact rather than as a bet. Defaults to TimeProvider.System, so production is unchanged.
    private readonly TimeProvider _timeProvider;

    // ── Park seam (test observability) ──────────────────────────────────
    //
    // The delivery loop is a background task. A test that advances the clock and then
    // asserts has to bridge the gap between "Advance returned" and "the loop reacted",
    // and before this seam existed the only way to bridge it was to guess a duration:
    // ten assertions in ClockSelectVideoSinkTests slept and then asserted something had
    // NOT happened, which is a bet on scheduler latency rather than a fact (#152).
    //
    // "Parked" is the condition all of them were reaching for: the loop has consumed
    // everything available to it and is blocked on one of its four waits. It is edge
    // triggered rather than level triggered, because a test asserting after an Advance
    // needs the NEXT park, not the one the loop was already sitting in when it called.
    // Hence the generation counter: capture it while parked, act, then wait for a park
    // with a higher generation. The loop must have woken, done its work and parked again
    // before that completes.
    //
    // Production cost is one lock acquisition per blocking wait, on a path that is about
    // to block anyway.
    private readonly object _parkGate = new();
    private long _parkGeneration;
    private bool _isParked;
    private readonly List<(long AfterGeneration, TaskCompletionSource Signal)> _parkWaiters = [];

    /// <summary>
    /// How long the delivery loop's wait on an empty ring may last before it is an underrun, or
    /// <see langword="null"/> when that wait is not timed (#547). Set before the wait parks, so a
    /// test that has seen the park reads the decision for it.
    /// </summary>
    internal TimeSpan? StarvationWait
    {
        get
        {
            lock (_gate)
                return _starvationWait;
        }
    }

    /// <summary>
    /// The park generation, which increments each time the <b>delivery loop</b> suspends on one
    /// of its blocking waits. Capture before acting, then pass to
    /// <see cref="WaitForParkAfterAsync"/>.
    ///
    /// <para>
    /// Producer-side backpressure — a <see cref="PresentAsync"/> blocked on a full ring — is
    /// deliberately not part of this. It belongs to whichever thread is presenting rather than
    /// to the loop, so counting it here would let a blocked producer satisfy a waiter that is
    /// asking about delivery, and its unblocking would clear a park the loop was still in.
    /// </para>
    /// </summary>
    internal long ParkGeneration
    {
        get
        {
            lock (_parkGate)
                return _parkGeneration;
        }
    }

    /// <summary>
    /// Completes once the delivery loop has parked with a generation greater than
    /// <paramref name="generation"/> — that is, once it has woken, processed whatever the
    /// caller did, and gone back to waiting.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Only for actions that wake the loop.</b> Presenting a frame, advancing the clock,
    /// flushing, signalling input complete, and releasing a settle on the <i>current</i> run
    /// all do, and so do <see cref="Pause"/> and <see cref="Resume"/>, since the arrival wait is
    /// linked to the recheck token (#547). A <see cref="ReleaseSeekSettle"/> scoped to a
    /// superseded run does not. Awaiting this after one never returns, because the generation
    /// never moves.
    /// </para>
    /// <para>
    /// For that, park the loop first with a waking action, then act, then assert
    /// synchronously: a loop that is already parked cannot present anything until something
    /// wakes it, so there is nothing to wait for.
    /// </para>
    /// </remarks>
    internal Task WaitForParkAfterAsync(long generation)
    {
        TaskCompletionSource signal;
        lock (_parkGate)
        {
            if (_isParked && _parkGeneration > generation)
                return Task.CompletedTask;
            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _parkWaiters.Add((generation, signal));
        }
        return signal.Task;
    }

    // A callback that throws must not end the delivery loop: it would stop the video.
    private void Raise(Action? callback, string what)
    {
        if (callback is null)
            return;
        try
        {
            callback();
        }
        catch (Exception ex)
        {
            LogCallbackFailed(_logger, what, ex);
        }
    }

    private void Raise<T>(Action<T>? callback, T argument, string what)
    {
        if (callback is null)
            return;
        try
        {
            callback(argument);
        }
        catch (Exception ex)
        {
            LogCallbackFailed(_logger, what, ex);
        }
    }

    // Reports that delivery has stopped. The session's callback only posts the fault, so it does
    // not throw; if one does, the fault may not have reached anyone, and that is logged as the
    // error it is rather than as a callback the loop carried on from.
    private void RaiseFault(Exception fault)
    {
        if (_onFaulted is null)
            return;
        try
        {
            _onFaulted(fault);
        }
        catch (Exception ex)
        {
            LogFaultNotReported(_logger, fault.Message, ex);
        }
    }

    // Awaits one of the delivery loop's waits, counting it as a park only if the wait is still
    // pending when the park is published. A wait that completes synchronously — a target
    // already due, an arrival already signalled — is the loop carrying straight on rather than
    // going idle, and publishing a park for it would release a waiter mid-iteration.
    //
    // The re-check happens inside _parkGate, so the completion test and the publish are one
    // critical section rather than a snapshot taken before it. It is not atomic with respect to
    // the wait itself and cannot be: any check is followed by an instruction during which the
    // wait may complete. What remains is a wait that was pending when the park went out and
    // completed immediately after — a real park followed by a real wake. The loop did reach a
    // point where it had nothing left to do, which is what the waiter was told.
    private async ValueTask ParkedAwaitAsync(ValueTask wait)
    {
        if (wait.IsCompleted)
        {
            await wait.ConfigureAwait(false);
            return;
        }

        List<TaskCompletionSource>? ready;
        bool parked;
        lock (_parkGate)
        {
            parked = !wait.IsCompleted;
            ready = parked ? PublishPark() : null;
        }
        if (!parked)
        {
            await wait.ConfigureAwait(false);
            return;
        }
        ReleaseParkWaiters(ready);

        try
        {
            await wait.ConfigureAwait(false);
        }
        finally
        {
            ExitPark();
        }
    }

    private async ValueTask ParkedAwaitAsync(Task wait)
    {
        if (wait.IsCompleted)
        {
            await wait.ConfigureAwait(false);
            return;
        }

        List<TaskCompletionSource>? ready;
        bool parked;
        lock (_parkGate)
        {
            parked = !wait.IsCompleted;
            ready = parked ? PublishPark() : null;
        }
        if (!parked)
        {
            await wait.ConfigureAwait(false);
            return;
        }
        ReleaseParkWaiters(ready);

        try
        {
            await wait.ConfigureAwait(false);
        }
        finally
        {
            ExitPark();
        }
    }

    // Caller holds _parkGate. Returns the waiters this park satisfies, to complete outside it.
    private List<TaskCompletionSource>? PublishPark()
    {
        List<TaskCompletionSource>? ready = null;
        _parkGeneration++;
        _isParked = true;
        for (int i = _parkWaiters.Count - 1; i >= 0; i--)
        {
            if (_parkGeneration > _parkWaiters[i].AfterGeneration)
            {
                (ready ??= []).Add(_parkWaiters[i].Signal);
                _parkWaiters.RemoveAt(i);
            }
        }
        return ready;
    }

    private static void ReleaseParkWaiters(List<TaskCompletionSource>? ready)
    {
        if (ready is null)
            return;
        foreach (var signal in ready)
            signal.TrySetResult();
    }

    private void ExitPark()
    {
        lock (_parkGate)
            _isParked = false;
    }

    // Teardown with waiters still registered means a test awaited a park that this loop was
    // never going to reach. Faulting them turns that into a named failure instead of a hang.
    private void FailPendingParkWaiters()
    {
        List<TaskCompletionSource> pending;
        lock (_parkGate)
        {
            if (_parkWaiters.Count == 0)
                return;
            pending = [.. _parkWaiters.Select(w => w.Signal)];
            _parkWaiters.Clear();
        }
        foreach (var signal in pending)
            signal.TrySetException(
                new InvalidOperationException(
                    "ClockSelectVideoSink was disposed while a caller awaited WaitForParkAfterAsync. "
                        + "The action before the wait did not wake the delivery loop; see the remarks "
                        + "on WaitForParkAfterAsync."
                )
            );
    }

    // Cap source for a pacing wait, armed through _timeProvider because CancelAfter on a
    // linked source always uses the platform timer queue regardless of the provider.
    //
    // A paused run gets an unarmed source rather than no source (#127): the clock is stopped
    // because the user stopped it, so the frame waits for the resume. An unarmed source never
    // cancels, which lets the caller link it unconditionally and keeps one shape instead of two.
    private CancellationTokenSource CreateCapSource(bool paused) =>
        paused ? new CancellationTokenSource() : new CancellationTokenSource(_maxWait, _timeProvider);

    // Cap source for the end-of-content hold, which is a wait of a KNOWN length: the last
    // frame's remaining display interval. _maxWait alone is the wrong bound for it. It is a
    // stall guard sized for one frame at video cadence, and a frame whose interval is longer
    // than it — a still paced by the image demuxer, a sparse slideshow stream — would be cut
    // off mid-display and Ended early, which is the same defect the hold exists to fix. So the
    // content's own remaining interval sets the wait and _maxWait stays on as the slack over
    // it. A stopped master still caps out, just _maxWait after the frame was due to end rather
    // than _maxWait after the hold began.
    private CancellationTokenSource CreateHoldCapSource(bool paused, TimeSpan remaining)
    {
        var cap = HoldCapFor(remaining, _maxWait);
        Volatile.Write(ref _lastHoldCapTicks, cap.Ticks);
        return paused ? new CancellationTokenSource() : new CancellationTokenSource(cap, _timeProvider);
    }

    /// <summary>
    /// How long one end-of-content probe slice waits before the master's liveness is
    /// observed. It sets the resolution of the check, not the verdict:
    /// <see cref="MasterClockStall"/> needs
    /// <see cref="MasterClockStall.DefaultStallsBeforeStopped"/> consecutive non-advancing
    /// slices, so the window that decides is the product of the two, and the hold's own cap
    /// still backstops the whole thing. Sampling finely and requiring many misses tolerates a
    /// clock that publishes irregularly better than sampling coarsely would: a single advance
    /// anywhere in the window resets the count.
    /// </summary>
    internal static readonly TimeSpan HoldProbeSlice = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The per-slice deadline for the end-of-content probe. Uncancelled while paused, so a
    /// paused hold parks on the clock exactly as it did before (#127).
    /// </summary>
    private CancellationTokenSource CreateHoldProbeSource(bool paused) =>
        paused
            ? new CancellationTokenSource()
            : new CancellationTokenSource(HoldProbeSlice, _timeProvider);

    /// <summary>
    /// The end-of-content hold's cap: the last frame's remaining display interval plus
    /// <c>maxWait</c> as slack. A remaining interval at or below zero means the frame is
    /// already due to end, which leaves the bare slack and the pre-existing behaviour.
    /// </summary>
    internal static TimeSpan HoldCapFor(TimeSpan remaining, TimeSpan maxWait) =>
        (remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero) + maxWait;

    private long _lastHoldCapTicks;

    /// <summary>
    /// The cap most recently armed for an end-of-content hold. Sibling of
    /// <see cref="ParkGeneration"/>: read it after the hold's park and the value is the one
    /// the loop actually armed, rather than a guess at what it should have armed.
    /// </summary>
    internal TimeSpan LastHoldCap => TimeSpan.FromTicks(Volatile.Read(ref _lastHoldCapTicks));

    private readonly object _gate = new();
    private readonly ClockSelectBuffer _buffer;

    // Async backpressure: one permit per free ring slot. PresentAsync acquires a
    // permit before adding; the delivery loop releases one per frame it removes
    // (presented, dropped-late, flushed, or drained on teardown). Bounds the ring
    // to _capacity and holds the decoder to ~real-time.
    private readonly SemaphoreSlim _space;

    // Wakes the delivery loop when a frame arrives into a previously-empty ring,
    // or when input is signalled complete, so it re-evaluates promptly.
    private readonly AsyncManualResetEvent _arrival = new(initiallySet: false);

    // Interrupts the loop's in-flight clock wait so it re-picks "earliest" when
    // the buffer changes out from under a wait — specifically a Flush that drains
    // the very frame the loop is currently waiting on. Cancel-and-replaced under
    // _gate; the loop links it into WaitUntilAsync and treats its cancellation as
    // "re-evaluate", not an error.
    private CancellationTokenSource _recheck = new();

    // Cancelled first thing in the dispose: it wakes a producer waiting for room in the ring, and
    // is the token the delivery loop was started with, so the loop's cancellation is as prompt.
    private readonly CancellationTokenSource _shutdownCts = new();

    // Holds the delivery loop until it ends (ADR-0086, decision 1). The dispose stops it and waits
    // for it before it frees what the loop uses.
    private readonly WorkScope _delivery = new();

    // Runs the teardown once and has every other dispose wait for it (ADR-0086, decision 3). Its
    // HasBegun is the pacer's disposed flag, set before the teardown runs.
    private readonly DisposeOnce _dispose = new();

    private int _presented;
    private int _droppedLate;
    private int _droppedBeforeTarget;

    // Pre-target frames discarded since the floor was set, so the count can be logged once
    // when the floor is spent rather than once per frame. Guarded by _gate.
    private int _droppedThisSeek;

    // Completes with the PTS of the first frame admitted at or past this run's seek floor,
    // or with null when the run ends without one arriving. Replaced per run by BeginRun,
    // and already completed for a run that has no floor, so a caller can await it
    // unconditionally. Guarded by _gate.
    private TaskCompletionSource<TimeSpan?> _seekTargetReached = Completed();

    // Closed between the destination frame being admitted and the session reseating the
    // clocks onto it, so no frame is delivered against the clock the seek is about to
    // correct. Open at every other moment.
    private readonly AsyncManualResetEvent _settled = new(initiallySet: true);

    // Whether this run's caller will reseat, and so whether its destination frame should
    // close the gate at all. Guarded by _gate.
    private bool _holdForSettle;

    // The authoritative "delivery is held" flag, guarded by _gate and read in the same
    // critical section that selects a frame. _settled is only how a waiter is woken: an
    // event read outside the lock cannot order against an admission inside it, which is the
    // race a check on the event alone leaves open.
    private bool _settleHeld;

    // Identifies the run that armed the hold, so a settle that finishes late — after its
    // cap, or after a scheduler delay — cannot open the gate a newer run has since closed.
    // Guarded by _gate.
    private long _runId;

    // Whether delivery is stopped on purpose — the session's pause gate is closed. The wait
    // cap is a backstop for a misaligned or stalled master clock, and a clock held still by a
    // pause is neither. Arming it against one walked the ring out a frame at a time and logged
    // a warning every maxWait for a non-fault (#127). Guarded by _gate.
    private bool _paused;

    // Whether an empty ring has been reported as an underrun (#547), and the display interval
    // of the last frame presented, which sets how long an empty ring waits before it is.
    // Guarded by _gate.
    private PacerStarvation _starvation;
    private TimeSpan _lastPresentedDuration;
    private TimeSpan? _starvationWait;

    // Report an underrun and its end to the session. Raised on the delivery loop, outside _gate.
    private readonly Action? _onStarved;
    private readonly Action? _onFed;

    // Report a call to the sink that threw, and the end of delivery: a sink that keeps throwing,
    // or anything else that ends the loop (#703). Raised on the delivery loop, outside _gate. The
    // run of failures they decide on is the sink's, shared with every other pacer over it.
    private readonly Action<PlaybackError>? _onSinkFailed;
    private readonly Action<Exception>? _onFaulted;
    private readonly VideoSinkFailures _sinkFailures;

    /// <summary>
    /// How long delivery may stay held waiting for a reseat that never comes. A backstop:
    /// every path that arms the hold has a matching release, and the reseat itself runs in
    /// microseconds once the frame lands. It exists so that a path added later without a
    /// release costs a hiccup rather than a frozen picture.
    /// </summary>
    private static readonly TimeSpan SettleHoldBackstop = TimeSpan.FromMilliseconds(250);

    private static TaskCompletionSource<TimeSpan?> Completed()
    {
        var tcs = new TaskCompletionSource<TimeSpan?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        tcs.TrySetResult(null);
        return tcs;
    }

    // ── End-of-stream drain coordination (per graph run). ──
    // The graph forwards all decoded frames to PresentAsync at DECODE rate, then
    // completes. But the clip has only finished PLAYING once this pacer has
    // delivered the last buffered frame at clock cadence. So the session gates
    // its OnEndOfStream on WaitForDrainAsync: the graph task marks input complete
    // (SignalInputComplete) and waits for the buffer to empty before firing EOS.
    // Without this, a video-only clip (no audio pump to gate the graph) would
    // signal Ended at decode speed and a RepeatMode.One loop would fire every
    // few ms instead of every clip-duration. State is reset per run by BeginRun.
    private bool _inputComplete;
    private TaskCompletionSource _drained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // End instant (Pts + Duration) of the latest frame handed to the inner sink,
    // i.e. when the final presented frame FINISHES its on-screen display. The
    // drain (→ EOS → Ended) is gated on the clock reaching this, not on the last
    // frame merely being SELECTED (Pts ≤ now): selecting it only begins its
    // display. Draining at selection time cut the final frame's display short and
    // fired Ended ~one frame-duration early, and on a video-only
    // wall-clock master that early/again-racy EOS is what left a single-item loop
    // wedged with no terminal Ended. Guarded by _gate; reset per
    // run by BeginRun.
    private TimeSpan _lastFrameEndPts;

    // Same instant as _lastFrameEndPts, but null until a frame has actually been
    // presented in THIS run. PresentationLag needs that distinction and the drain
    // gate does not: the gate resets to Zero so a fresh run drains immediately,
    // whereas a lag measured against Zero would read as the whole seek target
    // until the first frame of the new run landed.
    private TimeSpan? _presentedEndPts;

    // Whether the current run is a still one, and the request it has not answered. Guarded by _gate.
    private bool _still;
    private (StillFrameRequest Request, Action<StillFrameLanding> Answer)? _stillRequest;

    // Who is told of the first frame of a run that plays, until it is, and whether that run is known to
    // bring no frame. Guarded by _gate. [[frame-step-adr/D6]]
    private Action<StillFrameLanding>? _firstFrame;
    private bool _noFrames;

    // The time of the frame _presentedEndPts is the end of. Guarded by _gate.
    private TimeSpan? _presentedPts;

    // The last frame a still run handed over: its time, and how long its display lasts. Kept apart
    // from _presentedEndPts until the run plays, because the clock of a still run stands wherever the
    // seek left it, which says nothing about how late the pacer is.
    private (TimeSpan Pts, TimeSpan Duration)? _stillShown;

    // Shared with every other pacer over the same sink, so an unchanged format is announced
    // once for the queue rather than once per item (#287).
    private readonly VideoFormatAnnouncer _formatAnnouncer;

    /// <summary>
    /// Wraps <paramref name="inner"/> with select-by-clock delivery against
    /// <paramref name="clock"/>.
    /// </summary>
    /// <param name="inner">The real video sink to deliver selected frames to. Not owned.</param>
    /// <param name="clock">The master pacing clock (audio sink or wallclock).</param>
    /// <param name="logger">Optional logger; per-selection diagnostics surface at Debug/Warning.</param>
    /// <param name="capacity">Ring depth (defaults to <see cref="DefaultCapacity"/>).</param>
    /// <param name="maxWait">
    /// Upper bound on how long a buffered frame waits for the clock to reach its
    /// PTS before it is presented anyway (defense-in-depth, mirrors the old
    /// PaceUntil cap). A misaligned/stalled master clock degrades to
    /// choppy-but-alive instead of buffering forever. Defaults to 5&#160;s.
    /// Suspended between <see cref="Pause"/> and <see cref="Resume"/>.
    /// </param>
    /// <param name="timeProvider">
    /// Supplies the settle backstop and the <paramref name="maxWait"/> caps. Null uses
    /// <see cref="TimeProvider.System"/>, which is the production path. Inject a fake to
    /// drive those timers deterministically instead of waiting for them.
    /// </param>
    /// <param name="formatAnnouncer">Shared across the pacers over one sink, so an unchanged format is announced once.</param>
    /// <param name="sinkFailures">
    /// Shared across the pacers over one sink, so a run of failed calls to it goes on from one
    /// item to the next (#703). Null gives this pacer a run of its own.
    /// </param>
    /// <param name="onStarved">
    /// Raised when the ring has stayed empty past <see cref="PacerStarvation.Threshold"/> while
    /// playing, with more input to come (#547). Once per underrun.
    /// </param>
    /// <param name="onFed">Raised when a frame arrives, or the input completes, after <paramref name="onStarved"/>.</param>
    /// <param name="onSinkFailed">
    /// Raised for a call to <paramref name="inner"/> that threw while the pacer was not stopping,
    /// with the frame it was for dropped and delivery going on (#703). At most once in each
    /// <see cref="SinkFailureRun.ReportInterval"/>, counting the failures since the last time.
    /// </param>
    /// <param name="onFaulted">
    /// Raised once, when delivery stops before the pacer is disposed: a failure made more than
    /// <see cref="SinkFailureRun.MaxConsecutiveFailures"/> calls to <paramref name="inner"/> fail in
    /// a row, or something else threw on the delivery loop. The pacer then waits to be disposed.
    /// </param>
    public ClockSelectVideoSink(
        IVideoSink inner,
        IClockSource clock,
        ILogger? logger = null,
        int capacity = DefaultCapacity,
        TimeSpan? maxWait = null,
        TimeProvider? timeProvider = null,
        VideoFormatAnnouncer? formatAnnouncer = null,
        VideoSinkFailures? sinkFailures = null,
        Action? onStarved = null,
        Action? onFed = null,
        Action<PlaybackError>? onSinkFailed = null,
        Action<Exception>? onFaulted = null
    )
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        // Null means nobody shared one, which is every caller that plays a single item and
        // every test that does not care. A private one still announces the format correctly;
        // what it cannot do is stay quiet about an unchanged format across a queue, because
        // it does not outlive the item.
        _formatAnnouncer = formatAnnouncer ?? new VideoFormatAnnouncer();
        _sinkFailures = sinkFailures ?? new VideoSinkFailures();
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? NullLogger.Instance;
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "capacity must be >= 1.");
        if (maxWait is { } mw && mw <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxWait), mw, "maxWait must be positive when supplied.");
        _capacity = capacity;
        _maxWait = maxWait ?? TimeSpan.FromSeconds(5);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _buffer = new ClockSelectBuffer(capacity);
        _space = new SemaphoreSlim(capacity, capacity);
        _onStarved = onStarved;
        _onFed = onFed;
        _onSinkFailed = onSinkFailed;
        _onFaulted = onFaulted;

        _delivery.TryStart("delivery loop", RunDeliveryLoopAsync, _shutdownCts.Token);
    }

    /// <inheritdoc/>
    public ValueTask OnFormatChangedAsync(VideoFormatInfo format, CancellationToken ct) =>
        _inner.OnFormatChangedAsync(format, ct);

    /// <inheritdoc/>
    public VideoSinkDiagnosticsSnapshot GetDiagnostics() => _inner.GetDiagnostics();

    /// <inheritdoc/>
    /// <remarks>
    /// The ring, the frame the delivery loop has taken out of it for the inner sink, and what
    /// the inner sink keeps. Paused, the ring stays full for as long as the pause lasts, which a
    /// count does not mind.
    /// </remarks>
    public int? MaxHeldFrames => MaxHeldFramesOver(_inner, _capacity);

    /// <inheritdoc />
    /// <remarks>What the sink it paces takes: it presents each frame there unchanged.</remarks>
    public FrameMemoryDomains AcceptedDomains => _inner.AcceptedDomains;

    /// <inheritdoc />
    public IReadOnlyList<HardwareDecodeBackendKind> PreferredBackends => _inner.PreferredBackends;

    /// <summary>
    /// What a pacer of <paramref name="capacity"/> over <paramref name="inner"/> declares, for a
    /// caller that needs the count before the pacer exists.
    /// </summary>
    internal static int? MaxHeldFramesOver(IVideoSink inner, int capacity = DefaultCapacity) =>
        inner.MaxHeldFrames is { } kept ? capacity + 1 + kept : null;

    /// <summary>Total frames delivered to the inner sink (selected as due) that it took without throwing.</summary>
    public int Presented => Volatile.Read(ref _presented);

    /// <summary>Total frames dropped because a fresher due frame superseded them.</summary>
    public int DroppedLate => Volatile.Read(ref _droppedLate);

    /// <summary>
    /// How far the master clock has run past the end of the frame most recently
    /// presented, or <see langword="null"/> before this run has presented one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Zero while healthy, and that is exact rather than approximate: the frame on
    /// screen occupies <c>[Pts, Pts + Duration)</c>, so a clock inside that window
    /// has not run past anything. Measuring from the window's end rather than its
    /// start is what makes a keeping-up pipeline read 0 instead of jittering across
    /// a frame duration.
    /// </para>
    /// <para>
    /// It climbs when the pipeline cannot deliver at the rate the clock advances and
    /// nothing drops to compensate. Frames dropped as late (<see cref="DroppedLate"/>)
    /// and packets shed at the decoder both hold it near zero by discarding the
    /// backlog; the configuration with neither is the one where it grows without
    /// bound (#82).
    /// </para>
    /// <para>
    /// The clock is read outside the lock, so the run is re-checked after it. Holding
    /// <c>_gate</c> across a clock read would put a diagnostics caller in the delivery
    /// loop's way, but letting the read straddle a <see cref="BeginRun"/> is not the
    /// same harmless imprecision: a seek reseats the clock by an arbitrary amount, so
    /// pairing the old run's frame with the new run's clock reports a drift the size of
    /// the seek. Ordinary jitter inside one run is left alone — a read that straddles a
    /// frame is off by that frame's duration, which does not change what the number is
    /// for.
    /// </para>
    /// </remarks>
    public TimeSpan? PresentationLag
    {
        get
        {
            TimeSpan? end;
            long runId;
            lock (_gate)
            {
                end = _presentedEndPts;
                runId = _runId;
            }

            if (end is not { } presentedEnd)
                return null;

            var now = _clock.Latest;

            lock (_gate)
            {
                // A run change between the two reads means this clock belongs to a
                // different timeline than that frame. The new run has presented
                // nothing yet, and null is what that is.
                if (runId != _runId)
                    return null;
            }

            var lag = now - presentedEnd;
            return lag > TimeSpan.Zero ? lag : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// The time of the last frame this run has handed the inner sink, or is handing it, or null when there
    /// is none. It is set before the call to the sink, so whoever sees the frame there reads its time.
    /// </summary>
    /// <remarks>
    /// A still run's frame counts from <see cref="PlayStillRun"/> on. Until then its request's answer says
    /// whether the sink took it.
    /// </remarks>
    // [[frame-step-adr/D7]] [[frame-step-adr/D9]]
    internal TimeSpan? LastShownFrame
    {
        get
        {
            lock (_gate)
                return _presentedPts;
        }
    }

    /// <summary>
    /// Frames discarded for carrying a PTS below a seek target — the reference frames
    /// between the keyframe the demuxer landed on and the position actually seeked to.
    /// Expected to be non-zero after any seek into a GOP; it is the count that would
    /// otherwise have fast-forwarded (#157).
    /// </summary>
    public int DroppedBeforeTarget => Volatile.Read(ref _droppedBeforeTarget);

    /// <inheritdoc/>
    /// <remarks>
    /// Enqueue into the ring, blocking (async) only while the ring is full so the
    /// decoder is held to ~real-time. No clock wait happens here, so the graph's
    /// sink pump releases its reference to the frame as soon as this returns —
    /// no decode lease is held inside the graph across a clock wait.
    /// </remarks>
    public async ValueTask PresentAsync(IVideoFrame frame, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (_dispose.HasBegun)
        {
            frame.Dispose();
            return;
        }

        // Acquire a ring slot (backpressure). Linked to shutdown so a blocked
        // enqueue releases promptly on teardown.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        try
        {
            await _space.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            frame.Dispose();
            throw new OperationCanceledException(ct.IsCancellationRequested ? ct : linked.Token);
        }

        // Re-check disposal now the permit is held. The check before the wait is not
        // enough: DisposeAsync marks the dispose begun, cancels, and lets the delivery loop
        // drain the buffer under _gate, so a caller that acquired its permit before all that
        // and reaches the lock afterwards would hand a frame to a buffer nothing will drain
        // again — and then release a permit into an already-disposed semaphore. The dispose
        // is marked begun before the loop's teardown runs, so reading it under _gate here
        // orders this against that drain either way round.
        bool admitted;
        bool floorSpent;
        bool disposed;
        int droppedThisSeek;
        TaskCompletionSource<TimeSpan?>? reachedAt = null;
        lock (_gate)
        {
            disposed = _dispose.HasBegun;
            reachedAt = _seekTargetReached;
            var hadFloor = !disposed && _buffer.HasFloor;
            admitted = !disposed && _buffer.Admit(frame);
            floorSpent = hadFloor && admitted;
            // Closed here, under the same lock that made the frame visible to delivery.
            // Doing it after the lock leaves a window in which the loop can take _gate,
            // find the destination frame and select it against the clock the reseat is
            // about to correct.
            if (floorSpent && _holdForSettle)
            {
                _settleHeld = true;
                _settled.Reset();
            }
            if (!disposed && !admitted)
                _droppedThisSeek++;
            droppedThisSeek = _droppedThisSeek;
            if (floorSpent)
                _droppedThisSeek = 0;
        }

        if (disposed)
        {
            // Deliberately no _space.Release(): DisposeAsync disposes the semaphore once
            // the loop has stopped, and releasing into it throws. Permits do not matter to
            // an object being torn down; the frame does.
            frame.Dispose();
            return;
        }

        if (!admitted)
        {
            // A pre-target reference frame: decoded because the frames after it need it,
            // never displayed because the clock is already past it. Releasing the slot here
            // is what keeps the decoder moving on toward the target — the fast-forward was
            // these frames being shown, not these frames existing.
            frame.Dispose();
            _space.Release();
            Interlocked.Increment(ref _droppedBeforeTarget);
            return;
        }

        if (floorSpent)
        {
            if (droppedThisSeek > 0)
                LogDroppedBeforeTarget(_logger, droppedThisSeek, frame.Pts.TotalSeconds);

            // The destination frame exists. Hold delivery before publishing it: the session
            // reseats the clocks onto this frame, and until it has, the delivery loop would
            // be selecting against the very clock the reseat exists to correct — it would
            // present this frame and the ones behind it at decode rate, which is the run-up
            // being removed (#161). The gate was closed under the lock above, before the
            // frame became visible; this only publishes.
            reachedAt?.TrySetResult(frame.Pts);
        }

        // Wake the delivery loop: a frame is available (the ring may have been empty).
        _arrival.Set();
    }

    /// <summary>
    /// Drops every buffered frame (disposing it) and releases its ring slot. Call
    /// at a seek/loop discontinuity so frames decoded against the pre-seek
    /// timeline never present after the clock rebases. Safe to call concurrently
    /// with the delivery loop and <see cref="PresentAsync"/>.
    /// </summary>
    /// <remarks>
    /// Drains only. The post-seek floor is armed by <see cref="BeginRun"/>, because this
    /// runs at the start of the discontinuity recipe, before the reposition that can still
    /// fail — a floor set here would outlive an abandoned seek.
    /// </remarks>
    public void Flush()
    {
        List<IVideoFrame> toDispose = new();
        lock (_gate)
        {
            _buffer.DrainInto(toDispose);
            // After a flush there is nothing pending; the loop should park until
            // the next post-seek frame arrives.
            _arrival.Reset();
            // Break any in-flight clock wait — the loop may be waiting on a frame
            // we just drained; force it to re-pick "earliest" (now empty).
            TriggerRecheckLocked();
        }

        foreach (var f in toDispose)
            f.Dispose();
        if (toDispose.Count > 0)
            _space.Release(toDispose.Count);
    }

    // Cancel-and-replace the recheck CTS so a loop blocked in WaitUntilAsync wakes
    // and re-evaluates. Must hold _gate.
    //
    // The old one is not disposed. The loop takes the token under _gate and links to it after, so it can be
    // registering on it here. A registration that finds its source not cancelled, and then disposed, is dropped
    // without its callback, and the loop would sleep through this. With no timer and no wait handle, there is
    // nothing in the source to release.
    private void TriggerRecheckLocked()
    {
        var old = _recheck;
        _recheck = new CancellationTokenSource();
        old.Cancel();
    }

    /// <summary>
    /// Suspends the wait cap: a buffered frame waits for the resume rather than being
    /// force-presented while the master clock is deliberately stopped. Idempotent.
    /// </summary>
    /// <remarks>
    /// Call wherever the session closes its video gate — the two are one decision. The gate
    /// knows a pause from a stall and the cap did not, so a pause force-presented the whole
    /// ring, one frame every maxWait, and logged each as a suspected stalled master (#127).
    /// The recheck is what stops a cap already counting down from firing partway into the
    /// pause; the loop re-enters and re-arms itself uncapped.
    /// </remarks>
    public void Pause()
    {
        lock (_gate)
        {
            if (_paused)
                return;
            _paused = true;
            _starvation = _starvation.Forgotten();
            TriggerRecheckLocked();
        }
    }

    /// <summary>
    /// Re-arms the wait cap after <see cref="Pause"/>. The budget starts again here, so a
    /// master that is genuinely stalled after a resume still degrades to choppy-but-alive
    /// within one maxWait rather than inheriting a spent budget. Idempotent.
    /// </summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (!_paused)
                return;
            _paused = false;
            TriggerRecheckLocked();
        }
    }

    /// <summary>
    /// Resets per-run end-of-stream drain state at the start of a graph run.
    /// Call before (re)starting the graph that feeds this pacer (initial play, or
    /// a seek/loop resume) so a prior run's "drained" signal can't satisfy the
    /// new run's <see cref="WaitForDrainAsync"/>.
    /// </summary>
    /// <param name="seekFloor">
    /// The position a preceding seek committed to, or <see cref="TimeSpan.Zero"/> for an
    /// ordinary launch. Frames below it are refused until one reaches it: the demuxer
    /// restarts at the keyframe before the target while the clock is seated on the target
    /// exactly, so without this the whole GOP arrives already due and presents at decode
    /// rate (#157).
    /// </param>
    /// <param name="holdForSettle">
    /// When <see langword="true"/>, the run starts with a hold armed: the
    /// destination frame is withheld until the clock has been reseated onto
    /// the seek target, so a scrub does not flash a frame paced against the
    /// pre-seek clock.
    /// </param>
    /// <param name="still">
    /// When <see langword="true"/>, the run is a still one: the clock presents nothing, and
    /// <see cref="RequestStillFrame"/> does. A request of the run before is retired either way.
    /// </param>
    /// <remarks>
    /// The floor is armed here rather than at the flush because this is the point the
    /// discontinuity is committed — a run is about to start producing frames against the
    /// rebased clock. Arming at the flush would leave it set on a seek that was cancelled
    /// or failed between the two, where no run at that target ever begins.
    /// </remarks>
    public void BeginRun(TimeSpan seekFloor = default, bool holdForSettle = false, bool still = false)
    {
        lock (_gate)
        {
            _runId++;
            _still = still;
            _stillRequest = null;
            _stillShown = null;
            _firstFrame = null;
            _noFrames = false;
            _settleHeld = false;
            _settled.Set();
            _buffer.SetFloor(seekFloor);
            _droppedThisSeek = 0;
            // Only a run whose caller is going to reseat the clocks may hold delivery for
            // it. A run that arms a floor without settling — first play after a seek, the
            // resume after a paused seek — would otherwise close the gate when its
            // destination frame lands, long after the caller has moved on, and be recovered
            // only by the backstop.
            _holdForSettle = holdForSettle && _buffer.HasFloor;
            // Armed only when there is a floor to reach. A run with no floor leaves this
            // already completed so a caller can await it without knowing which it is.
            _seekTargetReached = _buffer.HasFloor
                ? new TaskCompletionSource<TimeSpan?>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                )
                : Completed();
            _inputComplete = false;
            _lastFrameEndPts = TimeSpan.Zero;
            _presentedEndPts = null;
            _presentedPts = null;
            if (_drained.Task.IsCompleted)
                _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>
    /// Asks a still run for one frame. <paramref name="answer"/> is called once, on the delivery
    /// loop: with the frame's time when the sink has taken it, with what the sink threw, or with
    /// none when the input is complete and no frame meets the request. It is not called for a
    /// request that is retired, or replaced by another, before the pacer has acted on it.
    /// </summary>
    // [[frame-step-adr/D4]]
    public void RequestStillFrame(StillFrameRequest request, Action<StillFrameLanding> answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        lock (_gate)
        {
            if (!_still)
                return;
            _stillRequest = (request, answer);
            TriggerRecheckLocked();
        }
    }

    /// <summary>
    /// Has a run that plays report its first frame. <paramref name="answer"/> is called once: with the
    /// frame's time when the sink has taken it, with what the sink threw, or with none when the run ends
    /// with no frame presented. The clock chooses the frame and its moment as it always does. It is not
    /// called for a request that is retired before the frame is on its way.
    /// </summary>
    /// <remarks>Call it before a frame of the run can reach the pacer: the next one presented answers.</remarks>
    // [[frame-step-adr/D6]]
    public void RequestFirstFrame(Action<StillFrameLanding> answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        lock (_gate)
        {
            if (_still)
                return;
            _firstFrame = answer;
        }
        AnswerIfNoFrameComes();
    }

    /// <summary>
    /// The video of the current run has ended and none of it was delivered, though the run may go on for
    /// its audio. In a still run it says nothing: that run's source has said how its walk ended.
    /// </summary>
    public void SignalNoFrames()
    {
        lock (_gate)
            _noFrames = true;
        AnswerIfNoFrameComes();
    }

    // Answers the request for the first frame of a run that plays once none can come: whichever of the
    // request and the end of the input is the later.
    private void AnswerIfNoFrameComes()
    {
        Action<StillFrameLanding>? answer;
        lock (_gate)
        {
            if (_presentedEndPts is not null || !(_noFrames || (_inputComplete && _buffer.IsEmpty)))
                return;
            answer = _firstFrame;
            _firstFrame = null;
        }
        Raise(answer, StillFrameLanding.None, "first frame");
    }

    /// <summary>
    /// Retires the request not yet acted on, of either kind. A frame already on its way to the sink is
    /// not recalled.
    /// </summary>
    public void RetireStillFrame()
    {
        lock (_gate)
        {
            _stillRequest = null;
            _firstFrame = null;
        }
    }

    /// <summary>
    /// Has a still run play on: from here the clock presents what comes after the last frame that was
    /// asked for, which counts as this run's latest presented frame. Does nothing in a run that plays.
    /// </summary>
    /// <remarks>
    /// Call it while paused. The clock then has to run before anything more is presented.
    /// </remarks>
    // [[frame-step-adr/D8]]
    public void PlayStillRun()
    {
        lock (_gate)
        {
            if (!_still)
                return;
            _still = false;
            _stillRequest = null;
            if (_stillShown is var (pts, duration))
            {
                _presentedPts = pts;
                _presentedEndPts = pts + duration;
                _lastPresentedDuration = duration;
            }
            TriggerRecheckLocked();
        }
    }

    /// <summary>
    /// Marks the current run's input as complete: the graph has forwarded every
    /// decoded frame. The pacer keeps delivering buffered frames at clock
    /// cadence; once the buffer empties, <see cref="WaitForDrainAsync"/>
    /// completes. If the buffer is already empty, it completes immediately.
    /// </summary>
    public void SignalInputComplete()
    {
        TaskCompletionSource<TimeSpan?> reachedAt;
        lock (_gate)
        {
            reachedAt = _seekTargetReached;
            _inputComplete = true;
            // Drain only once the last presented frame has FINISHED displaying
            // (clock ≥ Pts+Duration), not the instant it was selected. If the
            // clock hasn't reached that yet, the delivery loop holds until it does.
            if (_buffer.IsEmpty && _clock.Latest >= _lastFrameEndPts)
                _drained.TrySetResult();
        }
        // No more frames are coming, so a target not reached by now never will be. Releases
        // a session waiting on it rather than leaving it to time out (#161).
        reachedAt.TrySetResult(null);
        AnswerIfNoFrameComes();

        // Wake the loop so it re-evaluates the drained condition promptly.
        _arrival.Set();
    }

    /// <summary>
    /// Completes when every frame buffered at <see cref="SignalInputComplete"/>
    /// has been delivered to the inner sink at clock cadence (i.e. the clip has
    /// finished playing), or when <paramref name="ct"/> cancels. The session
    /// awaits this before firing its end-of-stream callback so Ended is
    /// real-time-accurate rather than decode-speed.
    /// </summary>
    public Task WaitForDrainAsync(CancellationToken ct) => _drained.Task.WaitAsync(ct);

    /// <summary>
    /// Lets delivery resume after a post-seek reseat. Idempotent, and safe to call on a run
    /// that never held.
    /// </summary>
    /// <remarks>
    /// Scoped to the run that armed it. A settle can finish late — after its cap, or after
    /// a scheduler delay — by which time a newer run may have armed a hold of its own, and
    /// an unscoped release would open that one's gate and deliver its destination frame
    /// against the clock its own settle is still about to correct.
    /// </remarks>
    public void ReleaseSeekSettle(long runId)
    {
        lock (_gate)
        {
            if (runId != _runId)
                return;
            _settleHeld = false;
            _settled.Set();
        }
    }

    /// <summary>
    /// Whether delivery is currently held pending a post-seek reseat. Synchronous state, so a
    /// test can assert a release did or did not take effect without waiting to see whether a
    /// frame comes out.
    /// </summary>
    internal bool IsSettleHeld
    {
        get
        {
            lock (_gate)
                return _settleHeld;
        }
    }

    /// <summary>Identifies the current run, for pairing a settle with the hold it releases.</summary>
    public long CurrentRunId
    {
        get
        {
            lock (_gate)
                return _runId;
        }
    }

    /// <summary>
    /// Completes with the PTS of the first frame this run admitted at or past its seek
    /// floor, or <see langword="null"/> when the run has no floor, ends without reaching
    /// one, or <paramref name="cap"/> elapses first.
    /// </summary>
    /// <remarks>
    /// The session awaits this after a seek so it can reseat the clocks onto the frame that
    /// actually arrived. Between the reposition and that frame the decoder is walking from
    /// the keyframe to the target, during which nothing can be displayed — time spent there
    /// is not playback time, and letting the clocks count it leaves the destination frame
    /// already late (#161).
    ///
    /// Returning null rather than throwing on the cap is deliberate: every reason this does
    /// not complete — a target past the end of the stream, a stalled decoder — is a reason
    /// to carry on with the clocks as they are, which is the behaviour that shipped.
    /// </remarks>
    public async Task<TimeSpan?> WaitForSeekTargetAsync(
        long runId,
        TimeSpan cap,
        CancellationToken ct
    )
    {
        Task<TimeSpan?> reached;
        lock (_gate)
        {
            if (runId != _runId)
                return null;
            reached = _seekTargetReached.Task;
        }

        if (reached.IsCompleted)
            return await reached.ConfigureAwait(false);

        try
        {
            return await reached.WaitAsync(cap, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Parks until the post-seek reseat has happened, or until the backstop gives up on it.
    /// </summary>
    /// <param name="runId">
    /// The run whose hold this waiter observed. The backstop is scoped to it for the same
    /// reason the explicit release is: a wait entered under one run can expire after a
    /// newer one has armed a hold of its own, and clearing that one would deliver its
    /// destination frame before its reseat.
    /// </param>
    /// <param name="ct">Cancels the wait when the run is torn down.</param>
    private async Task WaitForSettleAsync(long runId, CancellationToken ct)
    {
        try
        {
            await ParkedAwaitAsync(
                    _settled.WaitAsync(ct).WaitAsync(SettleHoldBackstop, _timeProvider, ct)
                )
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            lock (_gate)
            {
                if (runId != _runId)
                    return;
                _settleHeld = false;
                _settled.Set();
            }
        }
    }

    private async Task RunDeliveryLoopAsync(CancellationToken ct)
    {
        var dropped = new List<IVideoFrame>(_capacity);
        var times = new List<TimeSpan?>(_capacity);
        var waitSw = new Stopwatch();
        Exception? teardownFailure;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Park until at least one frame is buffered.
                TimeSpan? earliest;
                bool inputComplete;
                TimeSpan lastFrameEnd;
                bool held;
                long heldRun;
                bool still;
                bool fed = false;
                lock (_gate)
                {
                    still = _still;
                    // Read here rather than before the lock. Admission closes the gate
                    // inside this same critical section, so checking it out here is what
                    // makes "the frame is visible" and "delivery is held" one observation
                    // instead of two.
                    held = _settleHeld;
                    heldRun = _runId;
                    earliest = _buffer.EarliestPts;
                    inputComplete = _inputComplete;
                    lastFrameEnd = _lastFrameEndPts;
                    // Buffer empty + input complete ⇒ this run is delivered once the
                    // LAST frame has finished displaying (clock ≥ Pts+Duration), not
                    // the instant it was selected. Gating here makes Ended fire at
                    // true end-of-content rather than ~one frame early.
                    if (earliest is null && inputComplete && _clock.Latest >= lastFrameEnd)
                        _drained.TrySetResult();
                    if (_starvation.Starved && (earliest is not null || inputComplete))
                        (_starvation, fed) = _starvation.Resolved();
                }
                if (fed)
                {
                    LogFed(_logger);
                    Raise(_onFed, "fed");
                }
                if (held)
                {
                    // Held only across a post-seek reseat, and bounded so a missed release
                    // cannot freeze the picture.
                    await WaitForSettleAsync(heldRun, ct).ConfigureAwait(false);
                    continue;
                }

                if (still)
                {
                    if (!await DeliverStillAsync(times, dropped, ct).ConfigureAwait(false))
                        break;
                    continue;
                }

                if (earliest is null)
                {
                    // Decide under the lock whether the end-of-content hold is needed:
                    // input complete, not already drained, last frame still mid-display.
                    bool holdForFrameEnd;
                    TimeSpan holdTarget;
                    TimeSpan holdRemaining = TimeSpan.Zero;
                    lock (_gate)
                    {
                        // The clock is read only once the first two are true, as it was before
                        // the remaining interval was needed here. _gate is held across this
                        // call, and an IClockSource is free to do what it likes inside Latest —
                        // a seek reseating the run is the case the tests model — so reading it
                        // on every idle turn of the loop rather than on the turns that end a
                        // run is a re-entrancy the short-circuit was avoiding.
                        holdForFrameEnd = _inputComplete && !_drained.Task.IsCompleted;
                        holdTarget = _lastFrameEndPts;
                        if (holdForFrameEnd)
                        {
                            var latest = _clock.Latest;
                            holdForFrameEnd = latest < _lastFrameEndPts;
                            holdRemaining = _lastFrameEndPts - latest;
                        }
                    }
                    if (holdForFrameEnd)
                    {
                        // The clip is decoded out but the final frame is still within its
                        // display interval. Hold until the clock reaches its end, then
                        // drain — no more frames arrive this run, so parking on _arrival
                        // would wedge EOS forever (the single-item-loop freeze). Bounded by _maxWait
                        // and linked to the recheck token exactly like the normal wait
                        // below, so a stalled/stopped master (e.g. audio EOS before the
                        // video tail) caps out instead of hanging, and a concurrent
                        // Flush/seek breaks the hold rather than stranding the next frame.
                        // Uncapped while paused: pausing over the last frame's display must
                        // not end the clip (#127). While running, the cap is the frame's own
                        // remaining interval plus _maxWait, so a long display interval is
                        // waited out rather than truncated (#249).
                        CancellationToken holdRecheckToken;
                        bool holdPaused;
                        lock (_gate)
                        {
                            holdRecheckToken = _recheck.Token;
                            holdPaused = _paused;
                        }
                        bool holdRechecked = false;
                        // The cap is its own source so it can be armed through _timeProvider;
                        // CancelAfter on a linked source always uses the platform timer queue.
                        using var holdCap = CreateHoldCapSource(holdPaused, holdRemaining);

                        // The hold is waited in probe slices rather than in one call, so a
                        // master that STOPS short of the target ends the run when it stops
                        // instead of when the cap expires (#359). The cap has to stay generous
                        // — a slow master must not be cut off mid-display (#249) — and a
                        // liveness probe separates the two cases without trading one for the
                        // other: a slow clock still advances, a stopped one does not. The cap
                        // below is unchanged and still bounds the hold if the probe never
                        // trips.
                        var probe = MasterClockProbe.From(_clock.Latest);
                        // Wall time in the hold, so the probe's verdict cannot end the run
                        // before the last frame has had its display interval. Through
                        // _timeProvider, like every other timer here, so a test drives it.
                        long holdStarted = _timeProvider.GetTimestamp();
                        while (true)
                        {
                            using var holdSlice = CreateHoldProbeSource(holdPaused);
                            using (
                                var holdCts = LinkedCancellation.Create(
                                    ct,
                                    holdRecheckToken,
                                    holdCap.Token,
                                    holdSlice.Token
                                )
                            )
                            {
                                try
                                {
                                    await ParkedAwaitAsync(
                                            _clock.WaitUntilAsync(holdTarget, holdCts.Token)
                                        )
                                        .ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                    when (!ct.IsCancellationRequested)
                                {
                                    // Flush/seek (recheck) ⇒ re-evaluate; never EOS on a
                                    // discontinuity. Cap fired (master not advancing) ⇒ end
                                    // the run anyway via the drain below.
                                    holdRechecked = holdRecheckToken.IsCancellationRequested;
                                }
                            }

                            if (ct.IsCancellationRequested || holdRechecked)
                                break;
                            // The backstop fired, or the clock arrived: either way the hold is
                            // over and the drain below decides the run, exactly as before.
                            if (holdCap.IsCancellationRequested || _clock.Latest >= holdTarget)
                                break;
                            // Only the probe slice expired. While paused the clock is stopped
                            // because the user stopped it, so no verdict is drawn (#127) and
                            // the hold waits for the resume as it always did.
                            if (holdPaused)
                                continue;

                            bool stopped;
                            (probe, stopped) = MasterClockStall.Observe(
                                probe,
                                _clock.Latest,
                                _timeProvider.GetElapsedTime(holdStarted),
                                holdRemaining
                            );
                            if (stopped)
                                break;
                        }
                        if (holdRechecked)
                            continue;
                        lock (_gate)
                        {
                            // Genuine end-of-run: buffer empty + input complete, reached
                            // either by the clock hitting frame-end or by the cap (a
                            // master that stopped short). A recheck never reaches here.
                            if (_buffer.IsEmpty && _inputComplete)
                                _drained.TrySetResult();
                        }
                        continue;
                    }
                    // Nothing buffered and more to come. The wait is timed while it can be an
                    // underrun, so a source that stops delivering is reported rather than
                    // playing on in silence (#547). It is linked to the recheck token so a
                    // pause, resume or flush re-evaluates whether it is timed.
                    TimeSpan? starveAfter;
                    CancellationToken arrivalRecheck;
                    lock (_gate)
                    {
                        arrivalRecheck = _recheck.Token;
                        starveAfter = _starvation.Times(_paused, _inputComplete, _presentedEndPts is not null)
                            ? PacerStarvation.Threshold(_lastPresentedDuration)
                            : null;
                        _starvationWait = starveAfter;
                    }
                    bool timedOut = false;
                    using (var starveTimer = starveAfter is { } after
                        ? new CancellationTokenSource(after, _timeProvider)
                        : null)
                    using (var arrivalCts = LinkedCancellation.Create(
                        ct,
                        arrivalRecheck,
                        starveTimer?.Token ?? CancellationToken.None))
                    {
                        try
                        {
                            await ParkedAwaitAsync(_arrival.WaitAsync(arrivalCts.Token)).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            timedOut = starveTimer is { IsCancellationRequested: true }
                                && !arrivalRecheck.IsCancellationRequested;
                        }
                    }
                    bool starved = false;
                    lock (_gate)
                    {
                        // Re-checked under the lock: a frame, a pause or the end of input can
                        // land as the timer fires.
                        if (timedOut
                            && _buffer.IsEmpty
                            && _starvation.Times(_paused, _inputComplete, _presentedEndPts is not null))
                            (_starvation, starved) = _starvation.TimedOut();
                        // Reset only if still empty — a frame may have landed
                        // between Set and here; we want the next iteration to see
                        // it, not to re-park.
                        if (_buffer.IsEmpty)
                            _arrival.Reset();
                    }
                    if (starved)
                    {
                        LogStarved(_logger, starveAfter!.Value.TotalMilliseconds);
                        Raise(_onStarved, "starved");
                    }
                    continue;
                }

                // Wait until the earliest buffered frame is due on the master
                // clock, bounded by the cap. WaitUntilAsync is the same
                // starvation-immune pull PaceUntil used (ADR-0057 Stage 1). The
                // wait is linked to a "recheck" token so a concurrent Flush (which
                // may drain the very frame being waited on) breaks it and forces a
                // fresh "earliest" pick.
                bool capFired = false;
                bool rechecked = false;
                CancellationToken recheckToken;
                bool paused;
                lock (_gate)
                {
                    recheckToken = _recheck.Token;
                    paused = _paused;
                }
                waitSw.Restart();
                // No cap while paused (#127): the clock is stopped because the user stopped
                // it, so the frame waits for the resume. Pause and Resume each fire a
                // recheck, so a wait armed on the other side of either transition is
                // re-entered here and re-armed against the current state.
                //
                // Its own source rather than CancelAfter on the linked one, so the cap is
                // armed through _timeProvider; CancelAfter always uses the platform queue.
                //
                // The loop's waits link their tokens through LinkedCancellation rather than a
                // linked source, so leaving a cancelled wait never waits for the thread that
                // cancelled it to finish its callbacks (#785).
                using (var cap = CreateCapSource(paused))
                using (
                    var capCts = LinkedCancellation.Create(
                        ct,
                        recheckToken,
                        cap.Token
                    )
                )
                {
                    try
                    {
                        await ParkedAwaitAsync(
                                _clock.WaitUntilAsync(earliest.Value, capCts.Token)
                            )
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        if (recheckToken.IsCancellationRequested)
                            // Flush (or other buffer change) fired — re-evaluate
                            // from the top; do NOT treat this as a cap/force-present.
                            rechecked = true;
                        else
                            // The cap fired: the clock did not reach this frame's
                            // PTS within the bound (misaligned/stalled master).
                            // Present it anyway rather than buffer forever.
                            capFired = true;
                    }
                }
                waitSw.Stop();

                if (ct.IsCancellationRequested)
                    break;
                if (rechecked)
                    continue;

                // Select-by-clock under the lock (pure core). On a cap fire,
                // advance "now" to the earliest PTS so it (the freshest due at
                // that instant) is presented and anything older is dropped.
                IVideoFrame? present;
                Action<StillFrameLanding>? firstFrame = null;
                dropped.Clear();
                lock (_gate)
                {
                    // A still run can begin after the wait was set up for a frame that a flush has
                    // drained since. The clock then stands on its target, and would present its
                    // frame unasked.
                    var now = capFired ? Max(_clock.Latest, earliest.Value) : _clock.Latest;
                    present = _still ? null : _buffer.Select(now, dropped);
                    // Track when the frame we're about to present finishes its
                    // on-screen display (Pts + Duration). The drain gate above waits
                    // for the clock to reach this for the LAST frame, so Ended fires
                    // at true end-of-content (the final frame gets its full display).
                    if (present is not null)
                    {
                        var end = present.Pts + present.Duration;
                        if (end > _lastFrameEndPts)
                            _lastFrameEndPts = end;
                        _presentedEndPts = end;
                        _presentedPts = present.Pts;
                        _lastPresentedDuration = present.Duration;
                        firstFrame = _firstFrame;
                        _firstFrame = null;
                    }
                }

                // Release a ring slot for every frame we removed (late drops +
                // the presented one), and dispose the drops.
                int removed = dropped.Count + (present is not null ? 1 : 0);
                foreach (var late in dropped)
                {
                    late.Dispose();
                    Interlocked.Increment(ref _droppedLate);
                }
                if (dropped.Count > 0)
                    LogDroppedLate(_logger, dropped.Count);
                if (removed > 0)
                    _space.Release(removed);

                if (present is null)
                    continue; // nothing due (e.g. flush raced the wait) — re-evaluate.

                if (capFired)
                {
                    LogPaceCapExceeded(
                        _logger,
                        waitSw.Elapsed.TotalMilliseconds,
                        present.Pts.TotalSeconds,
                        _clock.Latest.TotalSeconds
                    );
                }

                var handedOver = firstFrame is null
                    ? HandOverAsync(present, ct)
                    : HandOverAsAnswerAsync(present, firstFrame, ct);
                if (await handedOver.ConfigureAwait(false) == HandOver.Stopped)
                    break;
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Normal shutdown, or whatever a wait or the clock threw as the pacer stopped.
        }
        catch (Exception ex)
        {
            // Something other than a call to the sink threw: the clock, one of the loop's own
            // waits, the logger. The loop cannot go on, and ending it here would stop the video
            // with nothing said, so it reports a fault, which the session logs and treats like a
            // fault in any of its workers, and waits for its teardown as after an escalation.
            RaiseFault(ex);
            await HaltAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            teardownFailure = DrainRing();
        }

        // What disposing the frames left in the ring threw is the loop's end, which the pacer's
        // dispose throws (ADR-0086, decision 3).
        if (teardownFailure is not null)
            ExceptionDispatchInfo.Throw(teardownFailure);
    }

    /// <summary>What became of one frame's call to the inner sink.</summary>
    private enum HandOver
    {
        /// <summary>The sink took it.</summary>
        Taken,

        /// <summary>The sink threw, and delivery goes on.</summary>
        Failed,

        /// <summary>The pacer is stopping, or has stopped delivering for good.</summary>
        Stopped,
    }

    /// <summary>
    /// One turn of the loop in a still run: does what <see cref="StillFrameDelivery"/> decides, or
    /// parks until the request, the ring or the input changes. Returns false when the loop is over.
    /// </summary>
    /// <remarks>
    /// The loop awaits each call to the sink before it comes back here, so none is in flight when it
    /// decides, and a frame of an earlier run that the sink still has is waited for.
    /// </remarks>
    private async ValueTask<bool> DeliverStillAsync(List<TimeSpan?> times, List<IVideoFrame> taken, CancellationToken ct)
    {
        StillFrameDeliveryDecision decision;
        Action<StillFrameLanding>? answer;
        CancellationToken recheck;
        taken.Clear();
        lock (_gate)
        {
            // A run that plays has begun since the loop looked.
            if (!_still)
                return true;

            _buffer.TimesInto(times);
            decision = StillFrameDelivery.Decide(
                _stillRequest?.Request,
                CollectionsMarshal.AsSpan(times),
                presentInFlight: false,
                _inputComplete
            );
            var presents = decision.Action == StillFrameDeliveryAction.Present;
            _buffer.TakeInto(decision.Release + (presents ? 1 : 0), taken);
            // The frame counts for the end of the run as one the clock selected does: if it is the
            // last, the run ends once the clock has passed it, which it does only after a play.
            // [[frame-step-adr/D8]]
            if (presents)
            {
                var frame = taken[^1];
                var end = frame.Pts + frame.Duration;
                if (end > _lastFrameEndPts)
                    _lastFrameEndPts = end;
                _stillShown = (frame.Pts, frame.Duration);
            }
            answer = _stillRequest?.Answer;
            if (decision.Answers is not null)
                _stillRequest = null;

            // Everything in the ring has been looked at. The next frame, the end of the input or a
            // request wakes the wait below.
            _arrival.Reset();
            recheck = _recheck.Token;
        }

        for (int i = 0; i < decision.Release; i++)
            taken[i].Dispose();
        if (taken.Count > 0)
            _space.Release(taken.Count);

        switch (decision.Action)
        {
            case StillFrameDeliveryAction.Present:
                return await HandOverAsAnswerAsync(taken[^1], answer, ct).ConfigureAwait(false) != HandOver.Stopped;

            case StillFrameDeliveryAction.None:
                Raise(answer, StillFrameLanding.None, "still frame");
                return true;

            default:
                using (var wake = LinkedCancellation.Create(ct, recheck))
                {
                    try
                    {
                        await ParkedAwaitAsync(_arrival.WaitAsync(wake.Token)).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }
                return true;
        }
    }

    /// <summary>
    /// Hands <paramref name="present"/> to the inner sink, and tells <paramref name="answer"/> how that
    /// went, unless the pacer was stopped meanwhile.
    /// </summary>
    private async ValueTask<HandOver> HandOverAsAnswerAsync(
        IVideoFrame present,
        Action<StillFrameLanding>? answer,
        CancellationToken ct
    )
    {
        // Read now: the sink owns the frame once it has it.
        var time = present.Pts;
        var handedOver = await HandOverAsync(present, ct, Failed).ConfigureAwait(false);
        if (handedOver == HandOver.Taken)
            Raise(answer, StillFrameLanding.Shown(time), "frame's answer");
        return handedOver;

        // Named as the sink's, or the caller could not tell it from a fault in the decoding.
        void Failed(Exception ex) =>
            Raise(
                answer,
                StillFrameLanding.Failed(new SinkFailedException($"The video sink threw on the frame: {ex.Message}", ex)),
                "frame's answer"
            );
    }

    /// <summary>
    /// Hands <paramref name="present"/> to the inner sink, which owns it from here, and reports a
    /// call that threw. <paramref name="onFailed"/> hears of the failure first.
    /// </summary>
    private async ValueTask<HandOver> HandOverAsync(
        IVideoFrame present,
        CancellationToken ct,
        Action<Exception>? onFailed = null
    )
    {
        // The announcement goes with the frame rather than being a separate call
        // here: it has to precede the frame it describes, and it has to not be
        // overtaken by another pacer's frame over the same sink. Nothing announced
        // the format at all until #287 — the contract on
        // IVideoSink.OnFormatChangedAsync was documented and uncalled, so an item
        // of a different size from the one before it left the sink drawing at the
        // previous item's geometry.
        //
        // The announcer owns the frame from this call, whatever it throws (#701). It
        // disposes the frame itself when it fails before the hand-off, a cancelled
        // wait for the sink or a throwing OnFormatChangedAsync, and the sink owns it
        // from IVideoSink.PresentAsync on, even when that throws. Disposing it here as
        // well would release a reference the sink has already given back, or still
        // holds.
        try
        {
            await _formatAnnouncer.PresentAsync(_inner, present, ct).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Stopping. Whatever the sink threw on the way out is not a failure to report.
            return HandOver.Stopped;
        }
        catch (Exception ex)
        {
            // A sink that throws costs this frame and is reported, and delivery goes on:
            // ending the loop here stopped the video for the rest of the item, with
            // nothing said (#703). An OperationCanceledException the sink raised while the
            // pacer is not stopping is a failure like any other.
            //
            // The frame is not disposed here, on either kind of failure. One that came
            // before the hand-off, a throwing OnFormatChangedAsync, was disposed by the
            // announcer before it rethrew, and one from IVideoSink.PresentAsync left the
            // frame with the sink (#701). A dispose here would release it a second time.
            onFailed?.Invoke(ex);
            if (!ReportSinkFailure(_sinkFailures.Failed(Now()), ex))
                return HandOver.Failed;

            // The sink has failed too many calls in a row, and the session tears this
            // item down as it does for any worker that faults. Delivery stops until then.
            // Carrying on would hand more frames to a sink that has failed on every one,
            // and could let the run drain to an end of stream after its fault.
            await HaltAsync(ct).ConfigureAwait(false);
            return HandOver.Stopped;
        }

        _sinkFailures.Presented();
        Interlocked.Increment(ref _presented);
        return HandOver.Taken;
    }

    // Disposes anything left buffered on teardown and releases its slots so a blocked PresentAsync
    // (if any) unblocks. A frame whose dispose throws does not keep the rest from being disposed;
    // what they threw is returned, one exception or an AggregateException of several.
    private Exception? DrainRing()
    {
        List<IVideoFrame> remaining = new();
        lock (_gate)
        {
            _buffer.DrainInto(remaining);
        }
        List<Exception>? failures = null;
        foreach (var f in remaining)
        {
            try
            {
                f.Dispose();
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }
        if (remaining.Count > 0)
            _space.Release(remaining.Count);
        return failures switch
        {
            null => null,
            [var one] => one,
            _ => new AggregateException(failures),
        };
    }

    // Elapsed time on the provider's own timestamp scale, which every pacer over one sink shares,
    // so the sink's report interval does not start again with each item.
    private TimeSpan Now() => _timeProvider.GetElapsedTime(0, _timeProvider.GetTimestamp());

    // Parks the loop until the pacer is disposed, once delivery has stopped for good. The frames
    // in the ring stay there, and the teardown in the loop's finally releases them; a producer
    // blocked on a full ring is released by the run's cancellation or by that teardown.
    private async Task HaltAsync(CancellationToken ct)
    {
        try
        {
            await ParkedAwaitAsync(Task.Delay(Timeout.InfiniteTimeSpan, ct)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>
    /// Logs a call to the sink that threw and reports it as <paramref name="verdict"/> says.
    /// Returns <see langword="true"/> when it escalated, and delivery has to stop.
    /// </summary>
    private bool ReportSinkFailure(SinkFailureVerdict verdict, Exception ex)
    {
        var sinkType = _inner.GetType().Name;
        if (verdict.Action == SinkFailureAction.Escalate)
        {
            // The exception goes with the fault, which the session logs as the item's.
            LogSinkFaulted(_logger, sinkType, verdict.InARow);
            RaiseFault(
                new SinkFailedException(
                    $"The video sink {sinkType} threw on {verdict.InARow} calls in a row.",
                    ex
                )
            );
            return true;
        }

        if (!verdict.Report)
        {
            LogSinkFailedQuietly(_logger, sinkType, verdict.InARow, ex);
            return false;
        }

        LogSinkFailed(_logger, sinkType, verdict.InARow, verdict.Unreported, ex);
        var more = verdict.Unreported > 0
            ? $", and on {verdict.Unreported} more since the last report"
            : "";
        Raise(
            _onSinkFailed,
            new PlaybackError(
                ErrorCategory.Sink,
                $"The video sink {sinkType} threw on a frame, which was dropped{more}: {ex.Message}",
                ex
            ),
            "sink failed"
        );
        return false;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// Stops the delivery loop, waits for it, and disposes buffered frames; the inner sink is
    /// <b>not</b> disposed — the session/consumer owns its lifecycle. The first call tears down;
    /// a call made while it runs, or after, waits for it (ADR-0086, decision 3).
    /// </para>
    /// <para>
    /// The wait lasts as long as the loop's call into the inner sink or the clock does. One that
    /// ignores its token holds the dispose, and after <see cref="DisposeWarningInterval"/> the
    /// pacer logs once, at Warning, that it is still waiting and on which sink.
    /// </para>
    /// <para>
    /// A fault in the loop's delivery was reported through <c>onFaulted</c> when it happened, and
    /// is not thrown here. What the loop's teardown throws, a buffered frame whose dispose throws,
    /// is thrown once the pacer has freed what it holds (ADR-0086, decisions 3 and 5).
    /// </para>
    /// </remarks>
    public ValueTask DisposeAsync() =>
        _dispose.TryBegin() ? _dispose.EndAsync(TearDownAsync()) : _dispose.WaitAsync();

    /// <summary>The teardown the first <see cref="DisposeAsync"/> runs.</summary>
    private async ValueTask TearDownAsync()
    {
        _shutdownCts.Cancel();
        FailPendingParkWaiters();
        lock (_gate)
        {
            _settleHeld = false;
            _settled.Set();
        }
        lock (_gate)
            _seekTargetReached.TrySetResult(null);
        // Wake a parked loop so it observes cancellation and runs its finally.
        _arrival.Set();

        // The loop reports a fault in its delivery through onFaulted and ends without one, and a
        // cancellation the stop asked for is not one, so what the stop returns is what its
        // teardown threw. The stop's own wait never throws.
        var stopping = _delivery.StopAsync(CancellationToken.None);
        await SlowWorkWarning
            .AwaitAsync(
                stopping,
                DisposeWarningInterval,
                _timeProvider,
                () => LogDisposeWaiting(_logger, DisposeWarningInterval.TotalSeconds, _inner.GetType().Name)
            )
            .ConfigureAwait(false);
        var faults = await stopping.ConfigureAwait(false);

        _shutdownCts.Dispose();
        _space.Dispose();
        lock (_gate)
            _recheck.Dispose();

        switch (faults)
        {
            case []:
                break;
            case [var one]:
                ExceptionDispatchInfo.Throw(one.Error);
                break;
            default:
                throw new AggregateException(faults.Select(f => f.Error));
        }
    }

    /// <summary>How long a dispose waits for the delivery loop before it says what it waits for.</summary>
    internal static TimeSpan DisposeWarningInterval => SlowWorkWarning.DefaultInterval;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a >= b ? a : b;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ClockSelect's dispose has waited {Seconds:F0}s for its delivery loop, which is still in a call to the video sink {SinkType} or to the clock. One of them is not observing cancellation; the dispose waits for it."
    )]
    private static partial void LogDisposeWaiting(ILogger logger, double seconds, string sinkType);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "ClockSelect starved: no frame for {WaitMs:F0}ms with more input to come; reporting an underrun."
    )]
    private static partial void LogStarved(ILogger logger, double waitMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "ClockSelect fed again after an underrun.")]
    private static partial void LogFed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ClockSelect's {What} callback threw; delivery continues.")]
    private static partial void LogCallbackFailed(ILogger logger, string what, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "ClockSelect's fault callback threw, so its fault may not have been reported: {Fault}. Delivery has stopped until the pacer is disposed."
    )]
    private static partial void LogFaultNotReported(ILogger logger, string fault, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ClockSelect's video sink {SinkType} threw ({InARow} in a row, {Unreported} more since the last report); the frame is dropped and delivery continues."
    )]
    private static partial void LogSinkFailed(ILogger logger, string sinkType, int inARow, int unreported, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "ClockSelect's video sink {SinkType} threw ({InARow} in a row); the frame is dropped and delivery continues."
    )]
    private static partial void LogSinkFailedQuietly(ILogger logger, string sinkType, int inARow, Exception ex);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ClockSelect's video sink {SinkType} threw on {InARow} calls in a row; delivery stops and the sink is reported as faulted."
    )]
    private static partial void LogSinkFaulted(ILogger logger, string sinkType, int inARow);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "ClockSelect dropped {Count} late frame(s) superseded by a fresher due frame."
    )]
    private static partial void LogDroppedLate(ILogger logger, int count);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "ClockSelect discarded {Count} pre-target frame(s) after a seek; first frame presented at {PtsSec:F3}s."
    )]
    private static partial void LogDroppedBeforeTarget(ILogger logger, int count, double ptsSec);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "ClockSelect WAIT CAP exceeded after {WaitMs:F1}ms (pts={PtsSec:F3}s, clock={ClockSec:F3}s) — clock not advancing to PTS; presenting frame to avoid a freeze. Suspect a misaligned/stalled master clock."
    )]
    private static partial void LogPaceCapExceeded(
        ILogger logger,
        double waitMs,
        double ptsSec,
        double clockSec
    );
}

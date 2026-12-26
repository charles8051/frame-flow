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
    private ClockSelectParkState _park = ClockSelectParkState.Initial;
    private Func<bool>? _parkWaitCompleted;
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
                return _state.StarvationWait;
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
                return _park.Generation;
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
            switch (_park.EvaluateWait(generation, _parkWaitCompleted?.Invoke() ?? false))
            {
                case ClockSelectParkWaitAction.FaultDisposed:
                    return Task.FromException(DisposedParkWaitException());
                case ClockSelectParkWaitAction.CompleteImmediately:
                    return Task.CompletedTask;
                default:
                    signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _parkWaiters.Add((generation, signal));
                    break;
            }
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

        bool parked;
        lock (_parkGate)
        {
            parked = !wait.IsCompleted;
            if (parked)
                PublishPark(() => wait.IsCompleted);
        }
        if (!parked)
        {
            await wait.ConfigureAwait(false);
            return;
        }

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

        bool parked;
        lock (_parkGate)
        {
            parked = !wait.IsCompleted;
            if (parked)
                PublishPark(() => wait.IsCompleted);
        }
        if (!parked)
        {
            await wait.ConfigureAwait(false);
            return;
        }

        try
        {
            await wait.ConfigureAwait(false);
        }
        finally
        {
            ExitPark();
        }
    }

    // Caller holds _parkGate. Completes matching waiters only while the wait is still incomplete;
    // all signals use RunContinuationsAsynchronously so TrySetResult never re-enters this lock.
    private void PublishPark(Func<bool> isWaitCompleted)
    {
        (_park, var releaseBelow) = _park.EnterPark();
        if (releaseBelow is not { } generation)
            return;
        _parkWaitCompleted = isWaitCompleted;
        for (int i = _parkWaiters.Count - 1; i >= 0; i--)
        {
            if (isWaitCompleted())
                break;
            if (generation > _parkWaiters[i].AfterGeneration)
            {
                var signal = _parkWaiters[i].Signal;
                _parkWaiters.RemoveAt(i);
                signal.TrySetResult();
            }
        }
    }

    private void ExitPark()
    {
        lock (_parkGate)
        {
            _park = _park.ExitPark();
            _parkWaitCompleted = null;
        }
    }

    // Teardown with waiters still registered means a test awaited a park that this loop was
    // never going to reach. Faulting them turns that into a named failure instead of a hang.
    private void FailPendingParkWaiters()
    {
        List<TaskCompletionSource>? pending = null;
        lock (_parkGate)
        {
            (_park, _) = _park.Dispose();
            _parkWaitCompleted = null;
            if (_parkWaiters.Count > 0)
            {
                pending = [.. _parkWaiters.Select(w => w.Signal)];
                _parkWaiters.Clear();
            }
        }
        if (pending is null)
            return;
        foreach (var signal in pending)
            signal.TrySetException(DisposedParkWaitException());
    }

    private static InvalidOperationException DisposedParkWaitException() =>
        new(
            "ClockSelectVideoSink was disposed while a caller awaited WaitForParkAfterAsync. "
                + "The action before the wait did not wake the delivery loop; see the remarks "
                + "on WaitForParkAfterAsync."
        );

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
        ClockSelectProtocol.HoldCapFor(remaining, maxWait);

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
    // Intentionally not disposed during teardown so concurrent PresentAsync/Flush callers cannot
    // hit ObjectDisposedException while draining (#820).
#pragma warning disable CA2213
    private readonly SemaphoreSlim _space;
#pragma warning restore CA2213

    // Wakes the delivery loop when a frame arrives into a previously-empty ring,
    // or when input is signalled complete, so it re-evaluates promptly.
    private readonly AsyncManualResetEvent _arrival = new(initiallySet: false);

    // Interrupts the loop's in-flight clock wait so it re-picks "earliest" when
    // the buffer changes out from under a wait — specifically a Flush that drains
    // the very frame the loop is currently waiting on. Cancel-and-replaced under
    // _gate; the loop links it into WaitUntilAsync and treats its cancellation as
    // "re-evaluate", not an error.
    // Disposed by FinishLoopStop inside TearDownAsync (run once via _dispose).
#pragma warning disable CA2213
    private CancellationTokenSource _recheck = new();
#pragma warning restore CA2213
    private TaskCompletionSource? _flushesDrained;

    // Pure coordination state for flush, recheck, run boundaries, settle holds, still/first-frame
    // requests, drain, starvation, and disposal. Guarded by _gate.
    private ClockSelectState _state = ClockSelectState.Initial;

    // Cancelled first thing in the dispose: it wakes a producer waiting for room in the ring, and
    // is the token the delivery loop was started with, so the loop's cancellation is as prompt.
    // Intentionally not disposed during teardown so concurrent callers reading the token cannot
    // hit ObjectDisposedException (#820).
#pragma warning disable CA2213
    private readonly CancellationTokenSource _shutdownCts = new();
#pragma warning restore CA2213

    // Holds the delivery loop until it ends (ADR-0086, decision 1). The dispose stops it and waits
    // for it before it frees what the loop uses.
    private readonly WorkScope _delivery = new();

    // Runs the teardown once and has every other dispose wait for it (ADR-0086, decision 3). Its
    // HasBegun is the pacer's disposed flag, set before the teardown runs.
    private readonly DisposeOnce _dispose = new();

    private int _presented;
    private int _droppedLate;
    private int _droppedBeforeTarget;

    // Completes with the PTS of the first frame admitted at or past this run's seek floor,
    // or with null when the run ends without one arriving. Replaced per run by BeginRun,
    // and already completed for a run that has no floor, so a caller can await it
    // unconditionally. Guarded by _gate.
    private TaskCompletionSource<TimeSpan?> _seekTargetReached = Completed();

    // Closed between the destination frame being admitted and the session reseating the
    // clocks onto it, so no frame is delivered against the clock the seek is about to
    // correct. Open at every other moment.
    private readonly AsyncManualResetEvent _settled = new(initiallySet: true);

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
    private TaskCompletionSource _drained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Delegates for pending still-frame and first-frame requests. Presence/eligibility is tracked
    // by _state (HasStillRequest / HasFirstFrameWaiter). Guarded by _gate.
    private (StillFrameRequest Request, Action<StillFrameLanding> Answer)? _stillRequest;
    private Action<StillFrameLanding>? _firstFrame;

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
                end = _state.PresentedEndPts;
                runId = _state.RunId;
            }

            if (end is null)
                return null;

            var now = _clock.Latest;

            long currentRunId;
            lock (_gate)
                currentRunId = _state.RunId;

            return ClockSelectProtocol.ComputePresentationLag(runId, currentRunId, end, now);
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
                return _state.PresentedPts;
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

        // Fast path: grab a ring slot synchronously without allocating a linked token.
        if (!_space.Wait(0, CancellationToken.None))
        {
            using var linked = LinkedCancellation.Create(ct, _shutdownCts.Token);
            try
            {
                await _space.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                frame.Dispose();
                throw new OperationCanceledException(ct.IsCancellationRequested ? ct : linked.Token);
            }
        }

        // Read Pts before admitting transfers frame ownership to the buffer (#820).
        var pts = frame.Pts;
        FrameOfferEffect effect;
        TaskCompletionSource<TimeSpan?>? reachedAt = null;
        lock (_gate)
        {
            var disposeBegun = _dispose.HasBegun;
            reachedAt = _seekTargetReached;
            var closed = _state.Disposed || disposeBegun;
            var hadFloor = !closed && _buffer.HasFloor;
            var admitted = !closed && _buffer.Admit(frame);
            (_state, effect) = ClockSelectProtocol.OnFrameOffer(_state, disposeBegun, hadFloor, admitted);
            if (effect.ResetSettled)
                _settled.Reset();
        }

        if (effect.Kind == FrameOfferKind.DisposeOnly)
        {
            frame.Dispose();
            return;
        }

        if (effect.Kind == FrameOfferKind.DropBeforeTarget)
        {
            frame.Dispose();
            _space.Release();
            Interlocked.Increment(ref _droppedBeforeTarget);
            return;
        }

        if (effect.FloorSpent)
        {
            if (effect.DroppedToLog > 0)
                LogDroppedBeforeTarget(_logger, effect.DroppedToLog, pts.TotalSeconds);
            reachedAt?.TrySetResult(pts);
        }

        if (effect.SetArrival)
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
        List<IVideoFrame>? toDispose = null;
        lock (_gate)
        {
            (_state, var start) = ClockSelectProtocol.BeginFlush(_state, _dispose.HasBegun, _buffer.Count);
            if (!start.Accepted)
                return;
            if (start.DrainBuffer)
            {
                toDispose = new List<IVideoFrame>(_buffer.Count);
                _buffer.DrainInto(toDispose);
            }
            if (start.ResetArrival)
                _arrival.Reset();
            if (start.TriggerRecheck)
                TriggerRecheckLocked();
        }

        if (toDispose is not null)
        {
            try
            {
                foreach (var f in toDispose)
                    f.Dispose();
                if (!_dispose.HasBegun)
                    _space.Release(toDispose.Count);
            }
            finally
            {
                lock (_gate)
                {
                    (_state, var done) = ClockSelectProtocol.CompleteFlush(_state, _dispose.HasBegun);
                    if (done.SignalFlushesDrained)
                        _flushesDrained?.TrySetResult();
                }
            }
        }
    }

    // Cancel-and-replace the recheck CTS so a loop blocked in WaitUntilAsync wakes
    // and re-evaluates. Must hold _gate; caller checks protocol's TriggerRecheck flag.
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
            (_state, var recheck) = ClockSelectProtocol.Pause(_state);
            if (recheck)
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
            (_state, var recheck) = ClockSelectProtocol.Resume(_state);
            if (recheck)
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
            (_state, var effect) = ClockSelectProtocol.BeginRun(_state, seekFloor, holdForSettle, still);
            _stillRequest = null;
            _firstFrame = null;
            if (effect.SetSettled)
                _settled.Set();
            _buffer.SetFloor(seekFloor);
            _seekTargetReached = effect.ArmSeekTargetWaiter
                ? new TaskCompletionSource<TimeSpan?>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                )
                : Completed();
            if (effect.ResetDrainedSignal && _drained.Task.IsCompleted)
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
            (_state, var accepted, var recheck) = ClockSelectProtocol.RequestStillFrame(_state);
            if (!accepted)
                return;
            _stillRequest = (request, answer);
            if (recheck)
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
        Action<StillFrameLanding>? answerNone = null;
        lock (_gate)
        {
            (_state, var accepted, var noneNow) = ClockSelectProtocol.RequestFirstFrame(_state, _buffer.IsEmpty);
            if (!accepted)
                return;
            _firstFrame = answer;
            if (noneNow)
            {
                answerNone = _firstFrame;
                _firstFrame = null;
            }
        }
        Raise(answerNone, StillFrameLanding.None, "first frame");
    }

    /// <summary>
    /// The video of the current run has ended and none of it was delivered, though the run may go on for
    /// its audio. In a still run it says nothing: that run's source has said how its walk ended.
    /// </summary>
    public void SignalNoFrames()
    {
        Action<StillFrameLanding>? answerNone = null;
        lock (_gate)
        {
            (_state, var noneNow) = ClockSelectProtocol.SignalNoFrames(_state, _buffer.IsEmpty);
            if (noneNow)
            {
                answerNone = _firstFrame;
                _firstFrame = null;
            }
        }
        Raise(answerNone, StillFrameLanding.None, "first frame");
    }

    /// <summary>
    /// Retires the request not yet acted on, of either kind. A frame already on its way to the sink is
    /// not recalled.
    /// </summary>
    public void RetireStillFrame()
    {
        lock (_gate)
        {
            _state = ClockSelectProtocol.RetireStillFrame(_state);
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
            (_state, var recheck) = ClockSelectProtocol.PlayStillRun(_state);
            if (!recheck)
            {
                _stillRequest = null;
                return;
            }
            _stillRequest = null;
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
        Action<StillFrameLanding>? answerNone = null;
        InputCompleteEffect effect;
        lock (_gate)
        {
            reachedAt = _seekTargetReached;
            var empty = _buffer.IsEmpty;
            TimeSpan? now = empty ? _clock.Latest : null;
            (_state, effect) = ClockSelectProtocol.SignalInputComplete(_state, empty, now);
            if (effect.SignalDrained)
                _drained.TrySetResult();
            if (effect.AnswerFirstFrameNone)
            {
                answerNone = _firstFrame;
                _firstFrame = null;
            }
        }
        // No more frames are coming, so a target not reached by now never will be. Releases
        // a session waiting on it rather than leaving it to time out (#161).
        if (effect.CompleteSeekTargetNull)
            reachedAt.TrySetResult(null);
        Raise(answerNone, StillFrameLanding.None, "first frame");

        // Wake the loop so it re-evaluates the drained condition promptly.
        if (effect.SetArrival)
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
            (_state, var setSettled) = ClockSelectProtocol.ReleaseSeekSettle(_state, runId);
            if (setSettled)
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
                return _state.SettleHeld;
        }
    }

    /// <summary>Identifies the current run, for pairing a settle with the hold it releases.</summary>
    public long CurrentRunId
    {
        get
        {
            lock (_gate)
                return _state.RunId;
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
            if (runId != _state.RunId)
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
                (_state, var setSettled) = ClockSelectProtocol.ReleaseSeekSettle(_state, runId);
                if (setSettled)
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
                DeliveryTurnDecision turn;
                lock (_gate)
                {
                    var earliest = _buffer.EarliestPts;
                    TimeSpan? nowWhenEmptyComplete =
                        earliest is null && _state.InputComplete && !_state.Drained
                            ? _clock.Latest
                            : null;
                    (_state, turn) = ClockSelectProtocol.EvaluateDeliveryTurn(
                        _state,
                        earliest,
                        nowWhenEmptyComplete
                    );
                    if (turn.SignalDrained)
                        _drained.TrySetResult();
                }
                if (turn.RaiseFed)
                {
                    LogFed(_logger);
                    Raise(_onFed, "fed");
                }
                if (turn.Kind == DeliveryTurnKind.WaitForSettle)
                {
                    // Held only across a post-seek reseat, and bounded so a missed release
                    // cannot freeze the picture.
                    await WaitForSettleAsync(turn.HeldRunId, ct).ConfigureAwait(false);
                    continue;
                }

                if (turn.Kind == DeliveryTurnKind.DeliverStill)
                {
                    if (!await DeliverStillAsync(times, dropped, ct).ConfigureAwait(false))
                        break;
                    continue;
                }

                if (turn.Kind == DeliveryTurnKind.BufferEmpty)
                {
                    EmptyBufferWaitDecision emptyWait;
                    CancellationToken emptyRecheckToken;
                    lock (_gate)
                    {
                        emptyRecheckToken = _recheck.Token;
                        // Read the clock only when input is complete and not yet drained to avoid
                        // re-entrancy on idle turns of the loop.
                        TimeSpan? clockLatest =
                            _state.InputComplete && !_state.Drained ? _clock.Latest : null;
                        (_state, emptyWait) = ClockSelectProtocol.EvaluateEmptyBufferWait(_state, clockLatest);
                    }
                    if (emptyWait.Kind == EmptyBufferWaitKind.HoldForFrameEnd)
                    {
                        bool holdRechecked = false;
                        using var holdCap = CreateHoldCapSource(emptyWait.Paused, emptyWait.HoldRemaining);
                        var probe = MasterClockProbe.From(_clock.Latest);
                        long holdStarted = _timeProvider.GetTimestamp();
                        while (true)
                        {
                            using var holdSlice = CreateHoldProbeSource(emptyWait.Paused);
                            using (
                                var holdCts = LinkedCancellation.Create(
                                    ct,
                                    emptyRecheckToken,
                                    holdCap.Token,
                                    holdSlice.Token
                                )
                            )
                            {
                                try
                                {
                                    await ParkedAwaitAsync(
                                            _clock.WaitUntilAsync(emptyWait.HoldTarget, holdCts.Token)
                                        )
                                        .ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                    when (!ct.IsCancellationRequested)
                                {
                                    holdRechecked = emptyRecheckToken.IsCancellationRequested;
                                }
                            }

                            if (ct.IsCancellationRequested || holdRechecked)
                                break;
                            if (holdCap.IsCancellationRequested || _clock.Latest >= emptyWait.HoldTarget)
                                break;
                            if (emptyWait.Paused)
                                continue;

                            bool stopped;
                            (probe, stopped) = MasterClockStall.Observe(
                                probe,
                                _clock.Latest,
                                _timeProvider.GetElapsedTime(holdStarted),
                                emptyWait.HoldRemaining
                            );
                            if (stopped)
                                break;
                        }
                        if (holdRechecked)
                            continue;
                        lock (_gate)
                        {
                            (_state, var signalDrained) = ClockSelectProtocol.CompleteFrameEndHold(
                                _state,
                                holdRechecked,
                                _buffer.IsEmpty
                            );
                            if (signalDrained)
                                _drained.TrySetResult();
                        }
                        continue;
                    }

                    bool timedOut = false;
                    using (var starveTimer = emptyWait.StarveAfter is { } after
                        ? new CancellationTokenSource(after, _timeProvider)
                        : null)
                    using (var arrivalCts = LinkedCancellation.Create(
                        ct,
                        emptyRecheckToken,
                        starveTimer?.Token ?? CancellationToken.None))
                    {
                        try
                        {
                            await ParkedAwaitAsync(_arrival.WaitAsync(arrivalCts.Token)).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            timedOut = starveTimer is { IsCancellationRequested: true }
                                && !emptyRecheckToken.IsCancellationRequested;
                        }
                    }
                    bool starved;
                    lock (_gate)
                    {
                        (_state, starved, var resetArrival) = ClockSelectProtocol.CompleteArrivalWait(
                            _state,
                            timedOut,
                            _buffer.IsEmpty
                        );
                        if (resetArrival)
                            _arrival.Reset();
                    }
                    if (starved)
                    {
                        LogStarved(_logger, emptyWait.StarveAfter!.Value.TotalMilliseconds);
                        Raise(_onStarved, "starved");
                    }
                    continue;
                }

                // Wait until the earliest buffered frame is due on the master
                // clock, bounded by the cap. Capture paused and recheck token together
                // under _gate so a concurrent Pause/Resume cannot pair a stale pause flag
                // with an uncancelled token.
                bool capFired = false;
                bool rechecked = false;
                CancellationToken recheckToken;
                bool paused;
                lock (_gate)
                {
                    recheckToken = _recheck.Token;
                    paused = _state.Paused;
                }
                waitSw.Restart();
                if (paused || turn.EarliestPts > _clock.Latest)
                {
                    using var cap = CreateCapSource(paused);
                    using var capCts = LinkedCancellation.Create(
                        ct,
                        recheckToken,
                        cap.Token
                    );
                    try
                    {
                        await ParkedAwaitAsync(
                                _clock.WaitUntilAsync(turn.EarliestPts, capCts.Token)
                            )
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        if (recheckToken.IsCancellationRequested)
                            rechecked = true;
                        else
                            capFired = true;
                    }
                }
                waitSw.Stop();

                if (ct.IsCancellationRequested)
                    break;
                if (rechecked)
                    continue;

                IVideoFrame? present = null;
                Action<StillFrameLanding>? firstFrame = null;
                dropped.Clear();
                lock (_gate)
                {
                    var outcome = ClockSelectProtocol.EvaluateFrameWaitOutcome(
                        _state,
                        turn.EarliestPts,
                        _clock.Latest,
                        rechecked,
                        capFired
                    );
                    if (outcome.Kind == FrameWaitOutcomeKind.Select)
                    {
                        present = _buffer.Select(outcome.SelectNow, dropped);
                        if (present is not null)
                        {
                            (_state, var consumeFirstFrame) = ClockSelectProtocol.RecordFrameSelected(
                                _state,
                                present.Pts,
                                present.Duration
                            );
                            if (consumeFirstFrame)
                            {
                                firstFrame = _firstFrame;
                                _firstFrame = null;
                            }
                        }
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
            if (!_state.Still)
                return true;

            _buffer.TimesInto(times);
            decision = StillFrameDelivery.Decide(
                _stillRequest?.Request,
                CollectionsMarshal.AsSpan(times),
                presentInFlight: false,
                _state.InputComplete
            );
            var presents = decision.Action == StillFrameDeliveryAction.Present;
            _buffer.TakeInto(decision.Release + (presents ? 1 : 0), taken);
            // The frame counts for the end of the run as one the clock selected does: if it is the
            // last, the run ends once the clock has passed it, which it does only after a play.
            // [[frame-step-adr/D8]]
            if (presents)
            {
                var frame = taken[^1];
                _state = ClockSelectProtocol.RecordStillFrameSelected(
                    _state,
                    frame.Pts,
                    frame.Duration,
                    answersRequest: decision.Answers is not null
                );
            }
            else if (decision.Answers is not null)
            {
                _state = ClockSelectProtocol.RecordStillRequestAnsweredNone(_state);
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
        DisposeStartEffect disposeEffect;
        lock (_gate)
        {
            (_state, disposeEffect) = ClockSelectProtocol.BeginDispose(_state);
            if (disposeEffect.SetSettled)
                _settled.Set();
            if (disposeEffect.CompleteSeekTargetNull)
                _seekTargetReached.TrySetResult(null);
        }
        // Wake a parked loop so it observes cancellation and runs its finally.
        if (disposeEffect.SetArrival)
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

        Task? flushWait = null;
        lock (_gate)
        {
            (_state, var stopEffect) = ClockSelectProtocol.FinishLoopStop(_state);
            if (stopEffect.DisposeRecheck)
                _recheck.Dispose();
            if (stopEffect.AwaitActiveFlushes)
                flushWait = (_flushesDrained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        if (flushWait is not null)
            await flushWait.ConfigureAwait(false);

        WorkScope.ThrowIfAny(faults);
    }

    /// <summary>How long a dispose waits for the delivery loop before it says what it waits for.</summary>
    internal static TimeSpan DisposeWarningInterval => SlowWorkWarning.DefaultInterval;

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

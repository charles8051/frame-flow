// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using FrameFlow.Avalonia.Core;
using FrameFlow.Avalonia.Windows.Core;
using FrameFlow.Avalonia.Windows.Diagnostics;
using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Media.Core;
using FrameFlow.Media.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Avalonia.Windows;

/// <summary>
/// An Avalonia <see cref="Control"/> that presents hardware-decoded
/// <see cref="GpuVideoFrame"/>s without leaving the GPU: it color-converts the frame into a
/// shared keyed-mutex BGRA texture and imports that into the compositor via
/// <see cref="ICompositionGpuInterop"/> (ADR-0016 amendment). A D3D11VA frame is copied into a
/// shareable staging texture and converted on D3D11; a D3D12VA frame is converted on its decoder's
/// D3D12 device and copied across by a D3D11 device (#429). One GPU copy and no GPU→CPU readback,
/// no <c>WriteableBitmap</c>.
/// </summary>
/// <remarks>
/// <para>
/// Pairs with <see cref="CompositionInteropVideoSink"/>: the sink holds the latest incoming
/// frame and signals its arrival; this control converts it on the thread pool and hands the result
/// to the compositor on the UI thread (#781). Use
/// <see cref="EnsureSink"/> to get the <see cref="IVideoSink"/> to hand to the player.
/// </para>
/// <para>
/// Windows / D3D11 only. Latest-frame-wins, converted off the UI thread with a pixel shader
/// (ADR-0063), or through the video processor while <see cref="DriverSuperResolution"/> engages
/// (#560). NV12 and P010 frames are converted on either path (#559); HDR is not (#548).
/// Device-lost handling and ordered imported-image teardown are implemented (investigation
/// 2026-06-12).
/// </para>
/// <para>
/// <b>Lifecycle (ADR-0085).</b> The view keeps one sink for its whole life: its own, which the
/// first <see cref="EnsureSink"/> or <see cref="Initialize"/> makes, or one assigned through
/// <see cref="Sink"/>. It presents that sink while it is in the visual tree and initialized.
/// Leaving the tree stops presenting: the compositor side goes and the stall watchdog stops, and
/// the sink stays, so a player built with it keeps working. While the view does not present, before
/// its first attach as after a detach, the sink keeps only its newest frame, and only while a player
/// holds its claim (see <see cref="CompositionInteropVideoSink"/>). The view holds the frame it
/// presented last and hands it back to the sink when it stops presenting, so that frame is the
/// newest unless the player sends another. Rejoining the tree sets the surface up again, presents
/// that frame first, so a paused or ended picture is back at once, and goes on with the same sink.
/// Only <see cref="DisposeAsync"/> is final, and only it disposes the view's own sink.
/// </para>
/// <para>
/// Hiding the view with <c>IsVisible = false</c> is not leaving the tree: a hidden view stays
/// attached and goes on converting and presenting every frame. Removing it from the visual tree is
/// what stops it.
/// </para>
/// <para>
/// <b>Teardown ordering (investigation 2026-06-12).</b> The producer's shared keyed-mutex
/// ring is co-owned with the compositor, which acquires it on its render thread with an
/// effectively infinite timeout. Destroying the producer ring while the compositor still
/// holds a copy — during a display/composition transition (e.g. a remote-desktop connect)
/// where the compositor is wedged — hangs the destroying <c>Release</c> forever. So a detach
/// or <see cref="DisposeAsync"/> tears down in a strict order: stop producing, detach from the
/// compositor and dispose the imported images <i>through the compositor render thread</i>,
/// drain in-flight presents with a bounded wait, and only then dispose the producer; if the
/// drain times out (compositor wedged) the producer disposal is deferred to a background
/// reaper rather than blocking the UI thread or leaking. Each teardown takes its own
/// attachment's ring and producers on the UI thread before it waits, so a view that rejoins the
/// tree meanwhile builds new ones, and the teardown never disposes or presents those. A producer
/// the view drops while it presents, to rebuild or resize a converter, goes to the same reaper in
/// the same order, gated on the presents that used the rings it filled, and the teardown waits for
/// it within its bounded drain (ADR-0086, decision 3).
/// </para>
/// </remarks>
public sealed class CompositionInteropVideoView : Control, IVideoSurface, IInBoxVideoSurface, IAsyncDisposable
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA2213", Justification = "The caller's factory: the view logs through it and does not own it.")]
    private ILoggerFactory _loggerFactory = NullLoggerFactory.Instance;

    // Handed out rather than replaced, so Initialize can move the logging after the stall
    // watchdog, the converters and the owned sink were built with it. EnsureSink readies the
    // view without a logger when Initialize has not run (#613), and a factory that comes later
    // still reaches all of them.
    private readonly SwitchableLogger<CompositionInteropVideoView> _logger = new();
    private readonly SwitchableLogger<CompositionInteropVideoSink> _sinkLogger = new();

    // The sink the view holds: its own or a caller's, as the lifecycle's target says. UI thread only.
    private CompositionInteropVideoSink? _sink;

    private Compositor? _compositor;
    private ICompositionGpuInterop? _interop;
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceVisual? _surfaceVisual;

    // GPU zero-copy source, D3D11VA frames. StopPresenting hands it to FinishTeardownAsync, which
    // disposes it, one call deeper from DisposeAsync than the analyzer follows.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA2213", Justification = "Disposed by FinishTeardownAsync, which StopPresenting hands it to.")]
    private D3D11Nv12SharedConverter? _gpuConverter;
    // GPU zero-copy source, D3D12VA frames. Disposed the same way.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA2213", Justification = "Disposed by FinishTeardownAsync, which StopPresenting hands it to.")]
    private D3D12YuvSharedConverter? _d3d12Converter;
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA2213", Justification = "Disposed by FinishTeardownAsync, which StopPresenting hands it to.")]
    private D3D11BgraUploader? _cpuUploader; // CPU upload fallback source

    // Pure non-COM choreography state (converter backend, ring cursor/size, super-resolution
    // settle/status, ring-settle hysteresis, in-flight conversion ID, redraw coalescing,
    // frame geometry, and one-shot log latches). UI thread only.
    private CompositionInteropState _driver = CompositionInteropState.Initial(D3D11Nv12SharedConverter.BufferCount);

    private readonly ICompositionImportedGpuImage?[] _imported =
        new ICompositionImportedGpuImage?[D3D11Nv12SharedConverter.BufferCount];
    private readonly Task?[] _presentTasks = new Task?[D3D11Nv12SharedConverter.BufferCount];
    private int _superResolutionStatus; // a SuperResolutionStatus, mirrored for cross-thread reads

    // How long a new output has to be wanted, unchanged, before the converter is rebuilt for it.
    private static readonly long OutputSettleTicks = Stopwatch.Frequency / 5;

    // How long a smaller ring has to be wanted, unchanged, before the ring shrinks to it.
    private static readonly TimeSpan RingShrinkHold = TimeSpan.FromMilliseconds(500);

    // ── Two-stage present accounting (ADR-0064 §Observability) ────────────────
    // _framesPresented counts at ENQUEUE: the frame's UpdateWithKeyedMutexAsync hand-off was
    // posted to the compositor. _framesCommitted counts at COMMIT: that hand-off task actually
    // completed (the compositor acquired the shared texture, snapshotted it, and released the
    // keyed mutex back to the producer). The gap between them is the diagnostic: if enqueued
    // climbs while committed stays flat, frames are reaching the compositor's queue but the
    // compositor is not draining them — "frames not reaching the screen", a class the old
    // enqueue-only counter (and the present-stall watchdog that keyed off it) was blind to.
    private int _framesPresented;
    private int _framesCommitted;
    private int _framesDropped;

    // Last-presented PTS + wallclock, stamped on each successful compositor present (enqueue)
    // so the sink's diagnostics snapshot can report them (A/V drift). -1 = none yet.
    private long _lastPresentedPtsTicks = -1;
    private long _lastPresentedAtUtcTicks = -1;
    // Wallclock of the most recent committed present (the compositor actually drained a
    // hand-off). -1 = none yet. Pairs with _framesCommitted for the
    // ADR-0064 §Observability "output stalled" view.
    private long _lastCommittedAtUtcTicks = -1;

    // Where the view is in its life, its binding number with it; the pure core decides every
    // move (ADR-0085). Only the UI thread moves it, and only under _presentGate, so work that
    // commits on another thread compares the number it started under with this one under the same
    // gate (decision 5). The UI thread reads it without the gate.
    private SurfaceLifecycle _lifecycle = SurfaceLifecycle.AwaitingInitialize;

    // Runs the dispose's transition once and has every other dispose wait for its teardown
    // (ADR-0086, decision 3).
    private readonly DisposeOnce _dispose = new();

    /// <summary>
    /// What a reader that takes no lock sees of the view (ADR-0085, decision 5): whether it
    /// presents, its binding number and its sink. Published whole, with <see cref="Volatile"/>,
    /// after each transition's work. The stall watchdog's timer reads it.
    /// </summary>
    private sealed record Snapshot(bool Presents, long Binding, CompositionInteropVideoSink? Sink);

    private Snapshot _snapshot = new(Presents: false, Binding: 0, Sink: null);

    // Guards the binding number and the queued-present claim. Taken briefly by the producer
    // thread (to claim a post), by a present's commit (to check its binding), and by the UI
    // thread (to move the number and to release the claim); never held across a present or
    // a handler.
    private readonly object _presentGate = new();

    // True while a present is queued on the dispatcher. At most one: a frame arriving while
    // one is pending needs no second post, because the queued present takes whatever the
    // slot holds when it runs — which is the newer frame. Without this, a producer running
    // ahead of a busy UI thread queues one delegate per frame.
    private bool _presentPosted;
    private int _presentsPosted;

    // The frame the view presented last, held until the next one has been drawn into the ring, so
    // that the view can hand it back to its sink when it stops presenting and present it again when
    // it comes back: a paused, ended or single-frame item sends no other (ADR-0085, decision 2). UI
    // thread only. Released with the view's hold on the sink it came from, or when the player that
    // sent it lets go of that sink.
    private IVideoFrame? _lastPresented;

    // Counts the frames the view has taken over as presented last. A release posted when a player's
    // claim ends compares it, so it lets go only of the frame held then. Written on the UI thread,
    // read on the thread that released the claim.
    private long _presentedGeneration;

    // Completes once every D3D12 converter the view has let go of has been disposed: the ones a
    // teardown took, and the ones dropped while presenting. UI thread only. A new attachment presents
    // nothing until then (ADR-0085, decision 2): such a converter holds decoder frames for its draws
    // until it is disposed.
    private Task _d3d12Retired = Task.CompletedTask;

    // Completes once the compositor has released every ring this attachment detached while
    // presenting, on a source flip or with a producer it dropped (ADR-0064's order). A flip keeps the
    // old ring's producer, so a later drop of that producer, and the teardown's producers, wait for
    // all of them, not only the ring current then. Never faults. UI thread only.
    private Task _ringsReleased = Task.CompletedTask;

    // Completes once every producer this attachment dropped while presenting has been disposed by the
    // reaper (ADR-0086, decision 3). Never faults. UI thread only. The teardown waits for it within
    // its bounded drain, apart from its own producers: a dispose that hangs holds nothing else, and
    // the reaper names it.
    private Task _retirements = Task.CompletedTask;

    // Present cadence/cost instrumentation (#128). UI thread only — PresentPending is the
    // sole caller — so it needs no synchronization. Reports about every 2 s at 60 Hz, and is
    // reset on Initialize and when an attachment starts presenting, so a window cannot span a
    // detach.
    private readonly PresenterTickMeter _tickMeter = new(Stopwatch.Frequency);

    // The present whose conversion runs on the thread pool, from the UI thread's decisions to its
    // hand-off to the compositor (#781). At most one per view; _driver.ActiveConvertId tracks it.
    private ConvertJob? _converting;

    // How long the last conversion took, in Stopwatch ticks; -1 before the first. Read from any thread.
    private long _lastConvertTicks = -1;

    // Present-stall watchdog (investigation 2026-06-12 §9). _lastBltStartedTicks is stamped before
    // each VideoProcessorBlt, so a hung Blt leaves it stale; the watchdog samples it off the UI thread.
    private long _lastBltStartedTicks;
    private PresenterStallWatchdog? _stallWatchdog;

    /// <summary>Whether the stall watchdog is running. For tests.</summary>
    internal bool IsWatchingForStalls => _stallWatchdog is not null;

    /// <summary>How many presents the view has posted to the dispatcher. For tests.</summary>
    internal int PresentsPosted => Volatile.Read(ref _presentsPosted);

    /// <summary>The binding number the last transition published. For tests.</summary>
    internal long Binding => Volatile.Read(ref _snapshot).Binding;

    /// <summary>
    /// Runs on the UI thread as soon as a transition has moved the binding number, before the rest
    /// of its work. For tests: it stands in for a producer thread that delivers a frame at that
    /// moment.
    /// </summary>
    internal Action? TransitionPublished { get; set; }

    /// <summary>
    /// What the next attachment waits on before it presents: the disposal of every D3D12 converter
    /// the view has let go of. UI thread. A teardown and a converter dropped while presenting add to
    /// it; tests set it to stand in for one still being torn down.
    /// </summary>
    internal Task D3D12Retired
    {
        get => _d3d12Retired;
        set => _d3d12Retired = value;
    }

    /// <summary>
    /// Times how long a producer dropped while presenting waits for the compositor, for the warning
    /// a wait that goes on logs. For tests: a fake clock stands in for the machine's.
    /// </summary>
    internal TimeProvider RetirementTime { get; set; } = TimeProvider.System;

    /// <summary>
    /// The clock a smaller ring's hold is timed on (#767). For tests: a fake clock stands in for the
    /// machine's.
    /// </summary>
    internal TimeProvider RingSizeTime { get; set; } = TimeProvider.System;

    /// <summary>
    /// Runs on the stall watchdog's timer thread as it samples the view. For tests: it holds a
    /// sample in flight.
    /// </summary>
    internal Action? StallSampling { get; set; }

    // Bounded wait for in-flight presents to drain at teardown. On the happy path the
    // compositor finishes each UpdateWithKeyedMutexAsync in well under a frame, so this is
    // never approached; it only bounds the wedged-compositor case (Splashtop display
    // transition) before we defer producer disposal to the background reaper. Kept short so
    // a Dispose()/window-close returns the UI thread promptly.
    private static readonly TimeSpan PresentDrainTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>Initializes a new <see cref="CompositionInteropVideoView"/>.</summary>
    public CompositionInteropVideoView()
    {
        ClipToBounds = true;

        // Once for the view's life, not per surface: each attachment sets a surface up again.
        SizeChanged += (_, _) =>
        {
            UpdateSurfaceLayout();
            RedrawForLayout();
        };
    }

    /// <summary>
    /// The sink this view presents: its own, which <see cref="EnsureSink"/> creates and the view
    /// disposes, or one a caller assigned, which the caller owns and the view never disposes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The view keeps its sink across a detach and presents it again when it rejoins the visual
    /// tree, whoever owns it (ADR-0085, decision 2). Assigning another sink disposes the view's own
    /// or lets go of a caller's, as <see cref="DisposeAsync"/> does. After <see cref="DisposeAsync"/>
    /// this reads <see langword="null"/>. Assigning <see langword="null"/> while the view is in the tree takes
    /// its compositor side down and stops the stall watchdog, as a detach does, until a sink is
    /// assigned or made again.
    /// </para>
    /// <para>
    /// The assignment first claims the outgoing sink, as a player does, so that no player can be
    /// built against it while it is replaced, and releases the claim once it is disposed or let go.
    /// The frame the view presented from the outgoing sink is released with it. A caller's sink the
    /// view lets go of keeps a frame only for a player that holds its claim.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// A player or pass holds the outgoing sink, and would be left feeding a sink no view presents.
    /// The message names the holder, and nothing has changed. Dispose that player first.
    /// </exception>
    /// <exception cref="ObjectDisposedException">
    /// A sink is assigned after <see cref="DisposeAsync"/>: nothing would present it or end its
    /// binding.
    /// </exception>
    public CompositionInteropVideoSink? Sink
    {
        get => _sink;
        set
        {
            if (ReferenceEquals(_sink, value))
                return;

            var transition = _lifecycle.Assign(value is not null);
            ObjectDisposedException.ThrowIf(transition.Refused, this);

            // Before anything changes, and released once the outgoing sink is disposed or let go
            // (ADR-0085, decisions 2 and 7).
            using var claim = ClaimOutgoingSink();

            // End the outgoing sink's diagnostics attachment. It must not keep reading the
            // view's live counters, which go on moving for its replacement — a caller still
            // holding it would otherwise read the successor's presents and ring-full drops
            // against its own baseline. An ended attachment reports the documented unwired
            // behavior (VideoSinkDiagnosticsSnapshot.Empty): no window is the honest answer
            // for a sink this view no longer presents, rather than someone else's.
            //
            // Ending under _diagnosticsGate, which BuildSinkDiagnostics also takes, is what
            // makes this safe against a poll already in flight: a diagnostics call that read
            // the delegate before the swap either completes wholly before the end, or sees
            // Ended and returns Empty. Clearing DiagnosticsSource alone would not — the
            // delegate can already be on another thread's stack. Diagnostics polling runs off
            // the UI thread while this setter is UI-thread affine, so the two do overlap.
            // The render tick never takes this gate.
            //
            // Only on replacement. A detach or DisposeAsync leaves the attachment live, so a host
            // polling PlaybackDiagnosticsSnapshot after the view detaches still reads the
            // session's counts instead of zeros, until a successor sink is wired.
            lock (_diagnosticsGate)
            {
                if (_attachment is not null)
                    _attachment.Ended = true;
                _attachment = null;
            }

            if (_sink is not null)
                _sink.DiagnosticsSource = null;

            Complete(Apply(transition, value));
        }
    }

    // How the view's own claim names it, in the error a build gets while the view replaces its sink.
    private const string ReplacingClaimant = "a CompositionInteropVideoView replacing its sink";

    /// <summary>
    /// Claims the sink the <see cref="Sink"/> setter replaces, as a player would: while the view
    /// holds the claim no build can take the sink, and when a player already holds it, the
    /// assignment stops here. Returns the lease, or <see langword="null"/> when there is no
    /// outgoing sink or its owner has disposed it.
    /// </summary>
    private IDisposable? ClaimOutgoingSink()
    {
        if (_sink is not IClaimableSink outgoing)
            return null;

        IDisposable? lease;
        try
        {
            lease = outgoing.TryClaim(ReplacingClaimant);
        }
        catch (ObjectDisposedException)
        {
            // A caller's sink that its owner disposed while the view held it presents nothing,
            // whoever still feeds it, so there is nothing for a claim to protect.
            return null;
        }

        return lease
            ?? throw new InvalidOperationException(
                $"The video sink {nameof(CompositionInteropVideoSink)} is held by "
                    + $"{outgoing.Claimant ?? "a player or pass"}. Replacing it would leave that player "
                    + "feeding a sink no view presents: await DisposeAsync on the player or pass built "
                    + "against it before assigning Sink."
            );
    }

    /// <summary>
    /// Total frames presented to the compositor (zero-copy or upload). Diagnostic
    /// surface for hosts — e.g. a multi-pane demo showing per-pane throughput.
    /// </summary>
    public int FramesPresented => Volatile.Read(ref _framesPresented);

    /// <summary>
    /// Total frames whose compositor hand-off actually <b>committed</b> — the
    /// <c>UpdateWithKeyedMutexAsync</c> task completed, meaning the compositor acquired the
    /// shared texture and released the keyed mutex (ADR-0064 §Observability). Distinct from
    /// <see cref="FramesPresented"/>, which counts at enqueue. A persistent gap
    /// (<see cref="FramesPresented"/> climbing while this stays flat) means frames are
    /// queued to the compositor but not reaching the screen — the failure class the
    /// enqueue-only counter could not see.
    /// </summary>
    public int FramesCommitted => Volatile.Read(ref _framesCommitted);

    /// <summary>
    /// Total frames the presenter dropped: every ring buffer still had a present in flight, or,
    /// for a D3D12VA frame, both of the converter's draws were still on the GPU. Diagnostic
    /// surface; a steady climb means the compositor or the GPU can't keep up with the feed rate.
    /// </summary>
    /// <remarks>
    /// This is only the presenter's share of the loss, counted for the view's whole lifetime.
    /// Frames superseded at the sink's latest-wins intake — the newest frame replacing one
    /// the view never presented — are counted by
    /// <see cref="CompositionInteropVideoSink.FramesSuperseded"/>. The diagnostics snapshot
    /// reports the sum of the two, rebased onto the attached sink's window; see
    /// <c>BuildSinkDiagnostics</c>.
    /// </remarks>
    public int FramesDropped => Volatile.Read(ref _framesDropped);

    /// <summary>
    /// How long the view's last frame took to convert into its ring, off the UI thread: the copy out
    /// of the decoder's texture and the shader pass, or the upload of a CPU frame (#781). Null before
    /// the first. The <c>frameflow.presenter.convert_duration_ms</c> histogram records every one.
    /// </summary>
    public TimeSpan? LastConvertDuration =>
        Volatile.Read(ref _lastConvertTicks) is var ticks and >= 0 ? Stopwatch.GetElapsedTime(0, ticks) : null;

    /// <summary>
    /// Asks the GPU driver to upscale the video with its learned model, NVIDIA's RTX Video Super
    /// Resolution (#560). Off by default. While on, a D3D11VA NV12 frame shown larger than its own
    /// size is scaled through the video processor to the size it is shown at, with the driver's
    /// extension on; otherwise the view converts as it does with this off.
    /// </summary>
    /// <remarks>
    /// The upscale costs several milliseconds of GPU time a frame, more while the GPU clocks down
    /// between frames. It applies only on an NVIDIA RTX GPU, in a local session, with the driver's
    /// own super-resolution setting on. The driver upscales one video at a time across the system:
    /// a second view in this process stays on the shader path, and a view in another process that
    /// got there first leaves this one with plain scaling while it reports
    /// <see cref="SuperResolutionStatus.Requested"/>.
    /// <see cref="DriverSuperResolutionStatus"/> says whether the view asked, and if not, why.
    /// Changing it rebuilds the converter on the next frame.
    /// </remarks>
    public bool DriverSuperResolution
    {
        get => _driver.DriverSuperResolution;
        set
        {
            (_driver, var changed, var statusToWrite) =
                CompositionInteropDriver.SetDriverSuperResolution(_driver, value);
            if (changed && statusToWrite is { } status)
                Volatile.Write(ref _superResolutionStatus, (int)status);
        }
    }

    /// <summary>
    /// Whether the view asks the driver to upscale the frames it presents, and if not, the first
    /// condition that keeps it from asking. Updated on each presented frame; readable from any
    /// thread.
    /// </summary>
    public SuperResolutionStatus DriverSuperResolutionStatus =>
        (SuperResolutionStatus)Volatile.Read(ref _superResolutionStatus);

    /// <summary>Defines the <see cref="Placement"/> property.</summary>
    public static readonly StyledProperty<VideoPlacementMode> PlacementProperty =
        AvaloniaProperty.Register<CompositionInteropVideoView, VideoPlacementMode>(nameof(Placement));

    /// <summary>
    /// How the picture is placed when its shape differs from the view's (#766):
    /// <see cref="VideoPlacementMode.Fit"/>, the default, or <see cref="VideoPlacementMode.Fill"/>.
    /// </summary>
    public VideoPlacementMode Placement
    {
        get => GetValue(PlacementProperty);
        set => SetValue(PlacementProperty, value);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PlacementProperty)
        {
            UpdateSurfaceLayout();
            RedrawForLayout();
        }
    }

    /// <summary>
    /// Raised on the rising edge of a detected present stall (the UI-thread <c>VideoProcessorBlt</c>
    /// wedged in the GPU driver — investigation 2026-06-12 §9). The presenter cannot self-recover from
    /// a device-level wedge; a host (e.g. an application health monitor) subscribes to drive recovery by
    /// rebuilding the whole decode pipeline. Raised on a background timer thread, not the UI thread.
    /// </summary>
    /// <remarks>
    /// A handler still running when the view stops presenting holds the teardown:
    /// <see cref="DisposeAsync"/> completes once it has returned. A handler must not wait for that
    /// dispose; signal from it and dispose from elsewhere.
    /// </remarks>
    public event EventHandler<PresenterStallInfo>? PresenterStalled;

    /// <summary>
    /// Raised once per stall, on the sample that confirms the presenter is presenting again. The
    /// clear-path counterpart to <see cref="PresenterStalled"/>: a host that took itself out of
    /// service on the stall can come back without an operator or a process restart. Confirmation is
    /// evidence-based (sustained forward progress on the counter that froze), never a bare timer or
    /// a counter reset. Raised on the same background timer thread as <see cref="PresenterStalled"/>,
    /// not the UI thread, and held by the teardown as that one is.
    /// </summary>
    public event EventHandler<PresenterRecoveryInfo>? PresenterRecovered;

    /// <summary>
    /// Wires the logger, makes the view's own sink unless it holds one, and, once the control is
    /// attached, brings up the compositor surface + GPU interop and starts the stall watchdog. Call
    /// on the UI thread, before playback starts.
    /// </summary>
    /// <remarks>
    /// <see cref="EnsureSink"/> runs this without a logger when it has not run yet, and
    /// <see cref="IVideoSurface.AttachSink"/> runs it with the factory it is given. Calling it
    /// again moves the view's logging, and its own sink's, to the new factory. A caller who
    /// assigns <see cref="Sink"/> instead of asking for one calls this itself. The surface and
    /// the watchdog run while the view is in the visual tree: a detach stops them and a reattach
    /// starts them again.
    /// </remarks>
    /// <exception cref="ObjectDisposedException"><see cref="DisposeAsync"/> has run.</exception>
    public void Initialize(ILoggerFactory loggerFactory)
    {
        var ensure = _lifecycle.EnsureOwned();
        ObjectDisposedException.ThrowIf(ensure.Refused, this);

        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger.Use(_loggerFactory);
        _sinkLogger.Use(_loggerFactory);
        _tickMeter.Reset();

        Complete(Apply(ensure));

        // The composition surface needs the control attached: the core starts it now if we
        // already are, otherwise the attach does. (When hosted in a FrameFlowPlayerView,
        // AttachSink may run before or after we enter the tree.)
        Complete(Apply(_lifecycle.Initialize()));
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Complete(Apply(_lifecycle.Attach()));
    }

    /// <summary>
    /// Returns the sink this view presents, as the <see cref="IVideoSink"/> to hand to the player:
    /// the view's own, which the first call makes, or one assigned through <see cref="Sink"/>. It
    /// is the same sink for the view's whole life, across trips out of the visual tree, unless
    /// <see cref="Sink"/> is assigned (ADR-0085, decision 2). The view disposes its own sink in
    /// <see cref="DisposeAsync"/>, and only there.
    /// </summary>
    /// <remarks>
    /// Readies the view to present that sink's frames: if <see cref="Initialize"/> has not run,
    /// this runs it, without a logger, so call it on the UI thread. To log, pass a factory to
    /// <see cref="Initialize"/> before or after this, or hand the view to a builder with
    /// <c>FrameFlowAvaloniaBuilderExtensions.WithVideoSurface</c>.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">
    /// <see cref="DisposeAsync"/> has run: a sink made now would never be presented or disposed.
    /// </exception>
    public CompositionInteropVideoSink EnsureSink()
    {
        var ensure = _lifecycle.EnsureOwned();
        ObjectDisposedException.ThrowIf(ensure.Refused, this);
        Complete(Apply(ensure));

        // The compositor surface and the GPU interop wait for Initialize, and the presenter
        // holds every frame until they exist. A caller copying the FrameFlowVideoView pattern,
        // EnsureSink straight into WithVideoSink, never called it and got a black window with
        // nothing in the log (#613).
        if (!_lifecycle.Initialized)
            Initialize(_loggerFactory);

        return _sink!;
    }

    /// <summary>
    /// Moves the view to the state the lifecycle core chose and does the work it named, in the
    /// core's order (ADR-0085): unbind, stop presenting, dispose or let go of the sink, make or
    /// take up a sink, bind, start presenting. A sink the view stops presenting, disposes or lets
    /// go of goes off screen first, before the number moves. UI thread.
    /// </summary>
    /// <param name="transition">What the core decided.</param>
    /// <param name="assigned">The sink a caller assigned, which the borrow step takes up.</param>
    /// <returns>
    /// The teardown's remaining work, which completes once this attachment's producers are
    /// disposed or handed to the reaper, and what the other steps threw. Every step runs even when
    /// one before it threw: the core has moved on and will not ask for that work again, so a frame
    /// that fails to release must not leave the surface up, the sink undisposed or the next sink
    /// unbound.
    /// </returns>
    /// <exception cref="ObjectDisposedException">The core refused the event: the view is disposed.</exception>
    private (Task Teardown, Exception? Fault) Apply(
        SurfaceTransition transition,
        CompositionInteropVideoSink? assigned = null
    )
    {
        ObjectDisposedException.ThrowIf(transition.Refused, this);

        var work = transition.Work;
        var teardown = Task.CompletedTask;
        List<Exception>? faults = null;

        // The view stops presenting the held sink, or lets it go: the sink goes off screen first,
        // before the number moves. A frame arriving in between is then kept or discarded by the
        // sink's off-screen rule and counted as discarded off screen (ADR-0085, decision 2), and a
        // present it posts finds the view not presenting and leaves it there. After the number had
        // moved, the sink would still be on screen with nothing left to take from it, so a second
        // frame would replace the first as a drop (#700). The sink's StopPresenting below still
        // hands back the frame presented last, which a frame that arrived in between wins over.
        if ((work & (SurfaceWork.StopPresenting | SurfaceWork.DisposeTarget | SurfaceWork.ForgetTarget)) != 0)
            Run(() => _sink!.SetPresented(false), ref faults);

        // Before the rest of the work, under the gate the producer thread and a present's commit
        // compare it under: a callback raised under a binding this ends posts nothing from here on.
        lock (_presentGate)
            _lifecycle = transition.Next;

        TransitionPublished?.Invoke();

        if (work.HasFlag(SurfaceWork.Unbind))
            Run(UnbindSink, ref faults);

        if (work.HasFlag(SurfaceWork.StopPresenting))
        {
            // Before the watchdog goes: a tick already sampling reads that the view has stopped.
            Volatile.Write(ref _snapshot, new Snapshot(Presents: false, transition.Next.Binding, _sink));

            try
            {
                teardown = StopPresenting();
            }
            catch (Exception ex)
            {
                teardown = Task.FromException(ex);
            }

            // The sink is off screen already, and keeps a frame only for a player that holds its
            // claim. A sink the view keeps takes back the frame presented last, so the picture
            // comes back with the view. One the view lets go of in this same transition takes
            // nothing: that frame goes with the view's hold.
            var keepsSink = (work & (SurfaceWork.DisposeTarget | SurfaceWork.ForgetTarget)) == 0;
            Run(() => _sink!.StopPresenting(keepsSink ? TakeLastPresented() : null), ref faults);
        }

        if (work.HasFlag(SurfaceWork.DisposeTarget) || work.HasFlag(SurfaceWork.ForgetTarget))
            Run(ReleaseLastPresented, ref faults);
        if (work.HasFlag(SurfaceWork.DisposeTarget))
            Run(DisposeSink, ref faults);
        if (work.HasFlag(SurfaceWork.ForgetTarget))
            Run(ForgetSink, ref faults);
        if (work.HasFlag(SurfaceWork.Create))
            Run(() => TakeUp(new CompositionInteropVideoSink(_sinkLogger)), ref faults);
        if (work.HasFlag(SurfaceWork.Borrow))
            Run(() => TakeUp(assigned!), ref faults);
        if (work.HasFlag(SurfaceWork.Bind))
            Run(BindSink, ref faults);
        if (work.HasFlag(SurfaceWork.StartPresenting))
            Run(StartPresenting, ref faults);

        Volatile.Write(ref _snapshot, new Snapshot(transition.Next.Presents, transition.Next.Binding, _sink));

        var fault = faults switch
        {
            null => null,
            [var one] => one,
            _ => new AggregateException(faults),
        };
        return (teardown, fault);
    }

    private static void Run(Action step, ref List<Exception>? faults)
    {
        try
        {
            step();
        }
        catch (Exception ex)
        {
            (faults ??= []).Add(ex);
        }
    }

    /// <summary>
    /// Finishes a transition a caller asked for: a teardown it started runs on and is observed,
    /// and what a step threw is thrown here, once every step has run.
    /// </summary>
    private void Complete((Task Teardown, Exception? Fault) applied)
    {
        ObserveTeardown(applied.Teardown);
        if (applied.Fault is { } fault)
            ExceptionDispatchInfo.Throw(fault);
    }

    /// <summary>
    /// The teardown, faulted once it completes with what the other steps threw. A detach and
    /// <see cref="DisposeAsync"/> report every failure through it.
    /// </summary>
    private static Task Combined((Task Teardown, Exception? Fault) applied) =>
        applied.Fault is null ? applied.Teardown : FaultAfterAsync(applied.Teardown, applied.Fault);

    /// <summary>
    /// Completes once <paramref name="teardown"/> does, then faults with <paramref name="fault"/>,
    /// or with both faults when the teardown failed as well.
    /// </summary>
    private static async Task FaultAfterAsync(Task teardown, Exception fault)
    {
        try
        {
            await teardown.ConfigureAwait(false);
        }
        catch (Exception teardownFault)
        {
            throw new AggregateException(fault, teardownFault);
        }

        ExceptionDispatchInfo.Throw(fault);
    }

    /// <summary>
    /// Brings one attachment up: the sink keeps what it is given for the view again, the
    /// compositor surface and the GPU interop are set up, the stall watchdog starts, and a frame
    /// the sink kept is put up first.
    /// </summary>
    private void StartPresenting()
    {
        _tickMeter.Reset();
        _sink!.SetPresented(true);

        // Stopped by the next StopPresenting, so its timer cannot outlive the attachment and
        // keep a view out of the tree alive.
        if (_stallWatchdog is null)
        {
            _stallWatchdog = new PresenterStallWatchdog(SampleStall, _logger);
            _stallWatchdog.Stalled += OnStallDetected;
            _stallWatchdog.Recovered += OnStallRecovered;
        }

        SetupComposition();

        // A frame the sink kept while the view did not present, the one presented last or a newer
        // one, is the one meant to be on screen, and no later arrival is sure to come for it: the
        // player may be paused or ended. The interop's readiness sweeps again.
        SchedulePresentIfPending();
    }

    // ── The sink steps (ADR-0085, decision 2). UI thread, in Apply's order. ──
    // The sink the view holds is presented exactly while the view presents: StartPresenting sets
    // it, Apply takes it off screen before a transition stops presenting it, disposes it or lets it
    // go, and a sink taken up in between is set to match.

    private void TakeUp(CompositionInteropVideoSink sink)
    {
        _sink = sink;

        // The view does the presenting, so it supplies diagnostics for whichever sink it drives,
        // a caller-assigned one included.
        WireDiagnostics(sink);
        sink.SetPresented(_lifecycle.Presents);
    }

    /// <summary>
    /// Holds <paramref name="frame"/>, which the view has just presented, as the frame it presented
    /// last, and releases the one it held before (ADR-0085, decision 2). UI thread. The present calls
    /// it once the frame has been drawn into the ring; tests call it in place of a present, which the
    /// headless backend cannot make.
    /// </summary>
    /// <remarks>
    /// Each present hands the view a reference of its own, and <see cref="IVideoFrame.AddRef"/>
    /// returns the same instance, so the frame held before is released even when it is the same
    /// object: a producer that sends one frame twice has sent two references.
    /// </remarks>
    internal void KeepPresented(IVideoFrame frame)
    {
        var previous = _lastPresented;
        _lastPresented = frame;
        Volatile.Write(ref _presentedGeneration, _presentedGeneration + 1);
        previous?.Dispose();
    }

    /// <summary>
    /// The claim on the sink the view is bound to was released: the player that held it is gone,
    /// and the frame the view presented last pins one of its decoder surfaces. Releases that frame,
    /// on the UI thread; the picture stays up as the compositor's copy (ADR-0085, decision 2). Runs
    /// on the thread that released the claim, so it posts, and lets go only of the frame held now:
    /// one a new player presents in the meantime is not touched.
    /// </summary>
    private void OnClaimReleased()
    {
        var generation = Volatile.Read(ref _presentedGeneration);
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_presentedGeneration == generation)
                    ReleaseLastPresented();
            });
        }
        catch
        {
            // A dispatcher shutting down: the view's dispose releases the frame instead.
        }
    }

    private IVideoFrame? TakeLastPresented()
    {
        var frame = _lastPresented;
        _lastPresented = null;
        return frame;
    }

    private void ReleaseLastPresented() => TakeLastPresented()?.Dispose();

    private void DisposeSink()
    {
        var sink = _sink!;
        _sink = null;

        var t = sink.DisposeAsync();
        if (t.IsCompleted)
            t.GetAwaiter().GetResult();
        else
            t.AsTask().GetAwaiter().GetResult();
    }

    // The sink is already off screen (Apply), so it keeps a frame only while a claim on it stands.
    // The Sink setter releases its own claim as it returns, which lets go of the frame.
    private void ForgetSink() => _sink = null;

    // Bind the diagnostics callback to THIS sink instance rather than to the mutable _sink
    // field, so a sink the caller replaced but still holds keeps reporting its own intake
    // losses instead of its successor's (or zero, once teardown has nulled _sink).
    //
    // One sink's attachment to this view: the counter values latched when it was wired, and
    // whether the attachment has since ended. Mutated only under _diagnosticsGate.
    private sealed class SinkAttachment(int presented, int dropped, int committed, long superseded)
    {
        public readonly int Presented = presented;
        public readonly int Dropped = dropped;
        public readonly int Committed = committed;
        public readonly long Superseded = superseded;
        public bool Ended;
    }

    // Serializes ending an attachment (Sink setter) against reading one (BuildSinkDiagnostics),
    // so a diagnostics poll already in flight when a sink is replaced cannot straddle the swap.
    // Held only for a handful of counter reads; the render tick never takes it.
    private readonly object _diagnosticsGate = new();
    private SinkAttachment? _attachment;

    // The view's counters are monotonic for its whole lifetime — PresenterStallWatchdog reads
    // _framesPresented/_framesCommitted as a forward-only delta, so they must never reset. To
    // still report one coherent window per attachment, latch every counter here and subtract
    // the latch in the snapshot. The sink's own supersede count is latched too: a caller may
    // hand back a sink this view (or another) already ran, and its slot count carries over.
    // On the single-sink path (EnsureSink, every path in this repo) all four baselines are
    // zero and the arithmetic is the identity.
    private void WireDiagnostics(CompositionInteropVideoSink sink)
    {
        var attachment = new SinkAttachment(
            Volatile.Read(ref _framesPresented),
            Volatile.Read(ref _framesDropped),
            Volatile.Read(ref _framesCommitted),
            sink.FramesSuperseded
        );

        // A new sink replaces the one whose attachment is still live. The Sink setter ends that
        // attachment itself before it replaces a sink, and the view's own sink lives as long as
        // the view (ADR-0085, decision 2), so this is a guard: a sink still polled by a player
        // must not read its successor's presents as its own.
        lock (_diagnosticsGate)
        {
            if (_attachment is not null)
                _attachment.Ended = true;
            _attachment = attachment;
        }

        sink.DiagnosticsSource = () => BuildSinkDiagnostics(sink, attachment);
    }

    // The view owns the presented count and the ring-full drop count, so it supplies the
    // sink's diagnostics. Mirrors AvaloniaVideoSink.GetDiagnostics on the CPU path; without
    // it the zero-copy presenter reported all-zero video counts.
    //
    // FramesDropped is the SUM of both places a frame dies on this path:
    //   1. superseded at the sink's latest-wins slot (feed rate > render-tick rate), and
    //   2. dropped here in PresentRing because the whole ring was still in flight, or because a
    //      D3D12VA frame found both of the converter's draws still on the GPU.
    // Reporting only (2) under-reported the loss: at 1080p60 the render tick takes one frame
    // per ~16 ms tick while the decoder feeds 60/s, so nearly all of the loss is (1) and the
    // snapshot read sink-drop=0 while a third of the frames never reached the screen. That
    // false-negative sent the #125 investigation upstream. The CPU AvaloniaVideoSink already
    // reports its slot's supersede count, so before this the two presenters disagreed about
    // identical loss on the same source.
    //
    // Every count spans ONE window: this sink's attachment to this view. Rebased onto the
    // wire-time latch at the start, bounded by the Ended check at the end. The
    // last-presented/committed stamps are latest-value rather than counts, so they are
    // reported as-is.
    private VideoSinkDiagnosticsSnapshot BuildSinkDiagnostics(
        CompositionInteropVideoSink sink,
        SinkAttachment attachment
    )
    {
        lock (_diagnosticsGate)
        {
            if (attachment.Ended)
                return VideoSinkDiagnosticsSnapshot.Empty;

            var ptsTicks = Volatile.Read(ref _lastPresentedPtsTicks);
            var utcTicks = Volatile.Read(ref _lastPresentedAtUtcTicks);
            var committedTicks = Volatile.Read(ref _lastCommittedAtUtcTicks);

            var presented = Volatile.Read(ref _framesPresented) - attachment.Presented;
            var ringFull = Volatile.Read(ref _framesDropped) - attachment.Dropped;
            var committed = Volatile.Read(ref _framesCommitted) - attachment.Committed;
            var superseded = sink.FramesSuperseded - attachment.Superseded;

            return new VideoSinkDiagnosticsSnapshot(
                FramesPresented: presented,
                FramesDropped: ringFull + superseded,
                LastPresentedPresentationTime: ptsTicks >= 0 ? TimeSpan.FromTicks(ptsTicks) : null,
                LastPresentedAtUtc: utcTicks >= 0 ? new DateTime(utcTicks, DateTimeKind.Utc) : null,
                FramesCommitted: committed,
                LastCommittedAtUtc: committedTicks >= 0
                    ? new DateTime(committedTicks, DateTimeKind.Utc)
                    : null
            );
        }
    }

    // ── IVideoSurface (lets FrameFlowPlayerView host the zero-copy presenter) ──
    Control IVideoSurface.Control => this;
    IVideoSink IVideoSurface.AttachSink(ILoggerFactory loggerFactory)
    {
        Initialize(loggerFactory);
        return EnsureSink();
    }

    // FrameFlowPlayerView claims it before it swaps this view out (ADR-0085, decision 7).
    IClaimableSink? IInBoxVideoSurface.Sink => _sink;

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ObserveTeardown(Combined(Apply(_lifecycle.Detach())));
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Binds the held sink's arrival callback to this view, under the binding number the
    /// transition has just set: a callback the sink raises later carries it, and posts nothing
    /// once the number has moved (ADR-0085, decision 5).
    /// </summary>
    private void BindSink()
    {
        var sink = _sink!;
        var binding = _lifecycle.Binding;

        // A view that presents as it binds, on a reattach, presents the sink from this point: a
        // frame arriving before StartPresenting is not one to drop.
        if (_lifecycle.Presents)
            sink.SetPresented(true);

        sink.ClaimReleased = OnClaimReleased;
        sink.FrameArrived = () => OnFrameArrived(sink, binding);

        // A frame may already be waiting: fed before the sink was bound, or installed in the
        // instant before the hook went on. No later arrival is guaranteed to come and collect it:
        // on a paused or ended stream that frame is the one meant to be on screen. Sweep once now;
        // the coalescing claim makes a redundant sweep a no-op, and a view not presenting yet
        // leaves the frame in the sink.
        if (sink.HasPendingFrame)
            OnFrameArrived(sink, binding);
    }

    /// <summary>
    /// Takes the arrival callback off the held sink. A callback already running has seen, or will
    /// see, the binding number move under <see cref="_presentGate"/>, and posts nothing.
    /// </summary>
    private void UnbindSink()
    {
        _sink!.FrameArrived = null;
        _sink.ClaimReleased = null;
    }

    /// <summary>
    /// Schedules a present for a frame the sink just installed. Runs on the presenting (graph)
    /// thread, and deliberately does no rendering: the compositor work is UI-thread affine, so
    /// all this does is wake the UI thread.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This replaces a <c>DispatcherTimer</c>. Avalonia's dispatcher timer is a message-queue
    /// timer quantized to the ~15.625 ms platform tick, so a 16 ms request was delivered at
    /// ~26 ms and capped the presenter near 38 fps against a 60 fps source however cheap the
    /// present was — measured at 0.3 ms (issue #128). A post carries no such quantum: it runs
    /// when the dispatcher next drains.
    /// </para>
    /// <para>
    /// <paramref name="binding"/> is the number the callback was bound under. A callback that
    /// outlives its binding, or one raised before the view first presents, posts nothing, and the
    /// frame stays with the sink, which keeps or drops it (ADR-0085, decisions 2, 3 and 5).
    /// </para>
    /// </remarks>
    private void OnFrameArrived(CompositionInteropVideoSink sink, long binding)
    {
        if (!TryClaimPost(binding))
            return;

        if (TryPostPresent())
            return;

        // The post never landed, so nothing will release the claim and every later arrival
        // would skip posting behind it — a permanent freeze from a transient failure. Release
        // it, then try once more in case a frame is still waiting: on a paused or ended
        // stream no later arrival will come to retry for us, and that last frame is the one
        // left on screen.
        lock (_presentGate)
            _presentPosted = false;

        if (sink.HasPendingFrame && TryClaimPost(binding) && !TryPostPresent())
        {
            lock (_presentGate)
                _presentPosted = false;
        }
    }

    /// <summary>
    /// Claims the one queued present for work started under <paramref name="binding"/>: the
    /// number has not moved, the view presents, and no present is queued already.
    /// </summary>
    private bool TryClaimPost(long binding)
    {
        lock (_presentGate)
        {
            if (binding != _lifecycle.Binding || !_lifecycle.Presents || _presentPosted)
                return false;
            _presentPosted = true;
            return true;
        }
    }

    /// <summary>
    /// Posts a present if the held sink is holding a frame. UI thread. Safe to call spuriously:
    /// the coalescing claim collapses a redundant call, and a present that finds nothing simply
    /// returns.
    /// </summary>
    private void SchedulePresentIfPending()
    {
        if (_sink is { HasPendingFrame: true } sink)
            OnFrameArrived(sink, _lifecycle.Binding);
    }

    private bool TryPostPresent()
    {
        try
        {
            Dispatcher.UIThread.Post(PresentPending, DispatcherPriority.Render);
        }
        catch
        {
            return false;
        }

        Interlocked.Increment(ref _presentsPosted);
        return true;
    }

    /// <summary>
    /// Takes the latest frame and presents it. UI thread only — every compositor and D3D11
    /// call below is thread-affine.
    /// </summary>
    /// <remarks>
    /// A post presents for whichever binding is current when it runs. The transitions run on this
    /// thread too, so nothing moves between the check below and the present, and a post claimed
    /// under an earlier binding is the one a later binding's arrivals coalesced into: dropping it
    /// would leave their frame waiting for an arrival that may never come.
    /// </remarks>
    private void PresentPending()
    {
        // Released before the work, not after, so a frame arriving mid-present can claim the
        // next post and be queued behind this one rather than waiting for it to finish.
        lock (_presentGate)
            _presentPosted = false;

        // A conversion in flight presents first; its completion sweeps the sink again (#781).
        if (!CompositionInteropDriver.TryBeginPresentPending(_driver, _lifecycle.Presents, _interop is not null && _surface is not null))
            return;

        var entered = Stopwatch.GetTimestamp();
        IVideoFrame? frame = null;
        try
        {
            frame = _sink?.TakePendingFrame();
            if (frame is not null)
                Present(frame);
        }
        finally
        {
            // Cadence vs cost, for issue #128. Two Stopwatch reads and some adds per present.
            //
            // In a finally so a throwing present is still recorded. Skipping it would leave
            // the failed present's duration unmeasured, and the next gap — which runs from
            // the last recorded exit — would absorb it and report it as scheduling delay.
            // That is the render path failing slowly disguised as the exact thing this meter
            // exists to detect.
            RecordTick(entered, frame is not null);
        }
    }

    private void RecordTick(long entered, bool hadFrame)
    {
        var report = _tickMeter.Record(entered, Stopwatch.GetTimestamp(), hadFrame);
        if (report is not { } r)
            return;

        // Emitted off the UI thread entirely. An enabled sink can format, do I/O and flush
        // synchronously, and dispatcher work is non-preemptive — so running it on the UI
        // thread at any priority can still delay the next present by the flush duration,
        // once per window, in the middle of measuring how often frames are missed.
        // A thread-pool hop every ~120 presents is far cheaper than that risk.
        var logger = _logger;
        _ = Task.Run(
            () =>
                logger.LogDebug(
                    "Presenter tick: {Rate:F1} ticks/s; scheduler gap mean={GapMean:F1}ms "
                        + "max={GapMax:F1}ms; present work mean={WorkMean:F1}ms max={WorkMax:F1}ms "
                        + "over {WithFrame}/{Ticks} ticks with a frame.",
                    r.TicksPerSecond,
                    r.GapMeanMs,
                    r.GapMaxMs,
                    r.WorkMeanMs,
                    r.WorkMaxMs,
                    r.TicksWithFrame,
                    r.Ticks
                )
        );
    }

    // Liveness snapshot for the stall watchdog — read off the UI thread, so only volatile counters
    // and the published snapshot, whose sink is the one the view presents.
    private PresenterSample SampleStall()
    {
        StallSampling?.Invoke();
        return new(
            Stopwatch.GetTimestamp(),
            Volatile.Read(ref _framesPresented),
            Volatile.Read(ref _framesCommitted),
            Volatile.Read(ref _snapshot).Sink?.FramesAccepted ?? 0,
            Volatile.Read(ref _lastBltStartedTicks));
    }

    internal void OnStallDetected(PresenterStallInfo info)
    {
        // A sample the watchdog took as the view stopped presenting is not a stall of anything
        // on screen. Its timer runs off the UI thread, so it reads the published snapshot.
        if (!Volatile.Read(ref _snapshot).Presents)
            return;

        // The stalls counter lives on this presenter's own FrameFlow.Presenter meter, so it is
        // recorded here rather than inside the watchdog, which is presenter-agnostic and in
        // FrameFlow.Media. Still the rising edge: the watchdog raises Stalled once per stall.
        PresenterTeardownMetrics.RecordStall();
        PresenterStalled?.Invoke(this, info);
    }

    private void OnStallRecovered(PresenterRecoveryInfo info) => PresenterRecovered?.Invoke(this, info);

    // ── Composition / interop setup ────────────────────────────────
    // Runs once per attachment, from StartPresenting: once the view is initialized, attached (the
    // compositor exists) and holds a sink, whichever happens last.
    private void SetupComposition()
    {
        var selfVisual = ElementComposition.GetElementVisual(this);
        _compositor = selfVisual?.Compositor;
        if (_compositor is null)
        {
            _logger.LogError("No compositor for this control — cannot set up GPU interop.");
            return;
        }

        _surface = _compositor.CreateDrawingSurface();
        _surfaceVisual = _compositor.CreateSurfaceVisual();
        _surfaceVisual.Surface = _surface;
        ElementComposition.SetElementChildVisual(this, _surfaceVisual);
        UpdateSurfaceLayout();

        _ = InitInteropAsync(_compositor, _surface, _d3d12Retired);
    }

    private async Task InitInteropAsync(Compositor compositor, CompositionDrawingSurface surface, Task d3d12Retired)
    {
        try
        {
            var interop = await compositor.TryGetCompositionGpuInterop();

            // A reattach builds no new D3D12 converter until the one the last teardown took has
            // been disposed, which releases the decoder frames it held for its draws (ADR-0085,
            // decision 2). Until then this attachment presents nothing, and the frames wait in the
            // sink. Completed at once unless that converter is still being torn down; never faults.
            // Logged, so a stall seen meanwhile has its cause in the log.
            if (!d3d12Retired.IsCompleted)
            {
                _logger.LogInformation(
                    "Presenter waits for the previous attachment's D3D12 converter to be disposed before it presents (ADR-0085)."
                );
                await d3d12Retired;
                _logger.LogInformation("Presenter resumes: the previous D3D12 converter has been disposed.");
            }

            // The surface is this attachment's. A detach while the interop was on its way tore it
            // down, and a reattach has set up its own and asked for its own interop. The binding
            // number cannot say this: a sink assigned while the view presents moves the number and
            // keeps the surface, whose interop is still wanted.
            if (!ReferenceEquals(_surface, surface))
                return;

            _interop = interop;
            if (_interop is null)
            {
                _logger.LogError("ICompositionGpuInterop unavailable on this render backend.");
                return;
            }

            // Setup is complete, so anything PresentPending declined to take is now showable.
            // Without this a source that delivered during startup and then paused leaves its
            // last frame in the slot with nothing scheduled to collect it.
            SchedulePresentIfPending();

            var supported = _interop.SupportedImageHandleTypes;
            var ok = supported.Contains(
                KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle
            );
            _logger.LogInformation(
                "Compositor GPU interop ready. D3D11 global-shared-handle import supported: {Ok}. Types: [{Types}].",
                ok, string.Join(", ", supported)
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to obtain ICompositionGpuInterop.");
        }
    }

    /// <summary>
    /// Sizes + centers the surface visual to the video's display shape within the control bounds,
    /// letterboxed (the black window background shows in the bars) or filling them (#766), turned
    /// upright about its centre (#542). A GPU converter's ring holds only the part of the frame a fill
    /// shows (#767, #774), so the visual is that part's rectangle; the CPU uploader's ring holds the
    /// whole frame, which overflows the bounds under a fill, and the control's
    /// <see cref="Visual.ClipToBounds"/> cuts the surface visual, its child. Called on attach, on
    /// resize, when <see cref="Placement"/> changes, when the video size, pixel shape or rotation
    /// changes, and when the ring or the part it holds changes.
    /// </summary>
    private void UpdateSurfaceLayout()
    {
        if (_surfaceVisual is null)
            return;

        var b = Bounds;
        var videoWidth = _driver.Present.VideoWidth;
        var videoHeight = _driver.Present.VideoHeight;
        var placement = VideoPlacement.Of(Placement, b.Width, b.Height, videoWidth, videoHeight, _driver.VideoShape, _driver.VideoRotation);
        if (placement.IsEmpty)
        {
            _surfaceVisual.Size = new Vector(b.Width, b.Height);
            _surfaceVisual.Offset = new System.Numerics.Vector3(0f, 0f, 0f);
            _surfaceVisual.RotationAngle = 0f;
            return;
        }

        // The part of the frame the ring holds, drawn where the whole placed frame would draw it.
        var converter = RingConverter;
        var source = converter?.Source ?? SourceRect.Whole(videoWidth, videoHeight);
        var shown = placement.Shown(source.X, source.Y, source.Width, source.Height, videoWidth, videoHeight);
        double x = shown.DrawX, y = shown.DrawY;
        double w = shown.DrawWidth, h = shown.DrawHeight;

        // While the ring is the size its part is drawn at (#560, #767), snap the visual to physical
        // pixels, so the compositor draws the ring 1:1 rather than resampling it by a fraction of a
        // pixel. A ring of another size, mid-resize or held to the frame's size, is scaled as
        // before, and so is a quarter turn, which moves the corner the snap aligns.
        double scaling = RenderScaling;
        if (_driver.VideoRotation is VideoRotation.None or VideoRotation.Clockwise180
            && converter is not null
            && SuperResolutionPolicy.TargetSize(w, h, scaling) == (converter.Ring.Width, converter.Ring.Height))
        {
            w = converter.Ring.Width / scaling;
            h = converter.Ring.Height / scaling;
            x = Math.Round(x * scaling) / scaling;
            y = Math.Round(y * scaling) / scaling;
        }

        // The imported texture is the frame as coded. The visual is the frame's rectangle before
        // rotation, centred on the display area, so turning it about its centre fills the area.
        _surfaceVisual.Size = new Vector(w, h);
        _surfaceVisual.Offset = new System.Numerics.Vector3((float)x, (float)y, 0f);
        _surfaceVisual.CenterPoint = new Vector3D(w / 2, h / 2, 0);
        _surfaceVisual.RotationAngle = (float)placement.RotationRadians;
    }

    /// <summary>
    /// The GPU converter, D3D11 or D3D12, whose ring the surface shows, or null when another
    /// producer's does: the CPU uploader after a flip, or a converter not yet built for the video's
    /// size.
    /// </summary>
    private IViewSizedRing? RingConverter =>
        _driver.Present.ActiveIsGpu != false && ((IViewSizedRing?)_gpuConverter ?? _d3d12Converter) is { } c
            && c.Width == _driver.Present.VideoWidth && c.Height == _driver.Present.VideoHeight
            ? c
            : null;

    private RingPlan PlanRing(IVideoFrame frame) =>
        CompositionInteropDriver.PlanRing(Placement, Bounds.Width, Bounds.Height, RenderScaling, frame.Width, frame.Height, frame.SampleAspectRatio, frame.Rotation);

    /// <summary>
    /// Fits a GPU converter's ring to the view for <paramref name="frame"/> (#767, #774): the part of
    /// the frame it reads, at once, and the ring's size when <see cref="RingSettle"/> applies it. The
    /// D3D11 video processor mode keeps its size, which the super-resolution decision picks, and reads
    /// the part too (#772).
    /// </summary>
    private void FitRingToView(IViewSizedRing converter, IVideoFrame frame)
    {
        var plan = PlanRing(frame);
        (_driver, var fit) = CompositionInteropDriver.OnRingFit(
            _driver,
            converter.RingFollowsView,
            converter.Ring,
            converter.Source,
            in plan,
            RingSizeTime.GetTimestamp(),
            (long)(RingShrinkHold.TotalSeconds * RingSizeTime.TimestampFrequency)
        );
        bool changed = false;
        if (fit.ResizeTo is { } size)
            changed = ResizeRing(converter, size);
        if (fit.NewSource is { } source)
        {
            converter.SetSource(source);
            changed = true;
        }
        if (changed)
            UpdateSurfaceLayout();
    }

    /// <summary>
    /// Resizes the converter's ring for the view (#767, #774), counted apart from a resize for the
    /// frame's size. The old ring goes to the reaper, as a resized converter's parts do. Returns
    /// whether the ring changed; when it could not be allocated, the old one stays and the view scales
    /// it.
    /// </summary>
    private bool ResizeRing(IViewSizedRing converter, RingSize size)
    {
        // CA2000 is a false positive: the old ring is handed to the reaper below.
#pragma warning disable CA2000
        if (converter.TryResizeRing(size) is not { } retired)
#pragma warning restore CA2000
            return false;

        PresenterTeardownMetrics.RecordViewResize();
        _driver = CompositionInteropDriver.OnViewRingResized(_driver);
        RetireProducers(holdsDecoderFrames: false, retired);
        return true;
    }

    /// <summary>
    /// The layout changed. A playing source sends a frame soon, and its present fits the ring to the
    /// new layout. A paused one sends none, so when the ring is now too small or holds another part of
    /// the frame, the frame presented last is drawn again (#767). A smaller ring waits for a frame.
    /// </summary>
    private void RedrawForLayout()
    {
        (_driver, var shouldPost) = CompositionInteropDriver.RequestRedraw(_driver, _lastPresented is not null);
        if (!shouldPost)
            return;
        try
        {
            Dispatcher.UIThread.Post(RedrawLastPresented, DispatcherPriority.Render);
        }
        catch
        {
            // A dispatcher shutting down: nothing is drawn again.
            _driver = CompositionInteropDriver.ClearRedrawPosted(_driver);
        }
    }

    private void RedrawLastPresented()
    {
        var converter = RingConverter;
        var gpuFrame = _lastPresented as GpuVideoFrame;
        bool lastIsGpu = gpuFrame is not null
            && (gpuFrame.TryGetD3D11Texture(out _, out _, out _) || gpuFrame.TryGetD3D12Texture(out _, out _, out _, out _));
        var plan = converter is not null && lastIsGpu ? PlanRing(gpuFrame!) : default;
        (_driver, var kind) = CompositionInteropDriver.BeginRedraw(
            _driver,
            _lifecycle.Presents,
            _interop is not null && _surface is not null,
            _sink is { HasPendingFrame: true },
            converter is not null,
            lastIsGpu,
            converter?.RingFollowsView ?? false,
            converter?.Ring ?? default,
            converter?.Source ?? default,
            in plan
        );
        if (kind != RedrawKind.PresentLastFrame)
            return;

        _driver = CompositionInteropDriver.SetRedrawing(_driver, true);
        try
        {
            Present(gpuFrame!.AddRef());
        }
        finally
        {
            _driver = CompositionInteropDriver.SetRedrawing(_driver, false);
        }
    }

    // ── Per-frame present (UI thread, from the render tick) ────────
    // Takes ownership of the frame. The decisions run here, on the UI thread; the conversion into the
    // ring runs on the thread pool, and its completion hands the slot to the compositor (#781). One
    // drawn into the ring is kept as the frame presented last, and releases the one kept before, even
    // if its import or hand-off then fails: on D3D12VA the converter's draw holds it from there, so
    // the frame kept stays one of the draws and the sink's MaxHeldFrames holds. One that was dropped
    // before the draw, or could not be presented, is disposed, and the frame kept before stays.
    private void Present(IVideoFrame frame)
    {
        ConvertJob? job = null;
        try
        {
            if (_interop is null || _surface is null)
                return; // interop not ready yet — drop. PresentPending checked both; a guard.

            (_driver, var updateGeometry) = CompositionInteropDriver.UpdateFrameGeometry(_driver, frame.SampleAspectRatio, frame.Rotation);
            if (updateGeometry)
                UpdateSurfaceLayout();

            if (frame is GpuVideoFrame gpu && gpu.TryGetD3D11Texture(out var texture, out var slice, out var device))
            {
                var frameSpec = new D3D11FrameSpec(device, frame.Width, frame.Height, frame.Format);
                var cached = new CachedConverterMetadata(
                    HasCached: _gpuConverter is not null,
                    Device: _gpuConverter?.SourceDevicePointer ?? nint.Zero,
                    DeviceLost: _gpuConverter?.IsDeviceLost ?? false,
                    Width: _gpuConverter?.Width ?? 0,
                    Height: _gpuConverter?.Height ?? 0,
                    Format: _gpuConverter?.InputFormat,
                    Resizable: _gpuConverter is { Output.SuperResolution: false }
                );
                (_driver, var preStep) = CompositionInteropDriver.DecideD3D11PreStep(_driver, in frameSpec, in cached);
                if (preStep.DropBackendFirst)
                    DropGpuConverter(GpuConverterDropReason.BackendChange);

                switch (preStep.Action)
                {
                    case ConverterAction.RebuildForDeviceLoss:
                        DropGpuConverter(GpuConverterDropReason.DeviceLost);
                        break;
                    case ConverterAction.RebuildForResolutionChange:
                        DropGpuConverter(GpuConverterDropReason.ResolutionChange);
                        break;
                    case ConverterAction.ResizeInPlace:
                        ResizeGpuConverter(frame, texture);
                        break;
                    case ConverterAction.RebuildForFormatChange:
                        DropGpuConverter(GpuConverterDropReason.FormatChange);
                        break;
                    case ConverterAction.RebindDecodeDevice:
                        if (_gpuConverter!.TryRebindDecodeDevice(texture))
                            PresenterTeardownMetrics.RecordDeviceChangeRebind();
                        else
                            DropGpuConverter(GpuConverterDropReason.DeviceChangeRebindFailed);
                        break;
                }
                EnsureConverterOutput(frame, texture, device, preStep.DropForSuperResolutionToggle);
                FitRingToView(_gpuConverter!, frame);
                var converter = _gpuConverter!;
                converter.SetMatrix(gpu.Matrix);
                PresentRing(
                    ref job,
                    frame,
                    PresentSource.D3D11,
                    frame.Width,
                    frame.Height,
                    converter.Output.Width,
                    converter.Output.Height,
                    converter.GetSharedHandle,
                    i => converter.ConvertInto(i, texture, slice),
                    frame.Pts,
                    frame.Timeline
                );
            }
            else if (frame is GpuVideoFrame d3d12 && d3d12.TryGetD3D12Texture(out var d3d12Texture, out _, out _, out _))
            {
                ReportUnsupportedFrames();
                PresentD3D12(d3d12, d3d12Texture, ref job);
            }
            else if (frame.Format == FrameFlow.Media.PixelFormat.Bgra32 && frame.AsCpu() is { } cpu)
            {
                if (_cpuUploader is { IsDeviceLost: true })
                    DropCpuUploader();
                ReportUnsupportedFrames();
                if (_cpuUploader is null)
                {
                    _cpuUploader = new D3D11BgraUploader(frame.Width, frame.Height, _logger);
                    _driver = CompositionInteropDriver.OnBuiltCpuUploader(_driver);
                }
                var uploader = _cpuUploader;
                PresentRing(
                    ref job,
                    frame,
                    PresentSource.Cpu,
                    frame.Width,
                    frame.Height,
                    frame.Width,
                    frame.Height,
                    uploader.GetSharedHandle,
                    i => uploader.UploadInto(i, cpu),
                    frame.Pts,
                    frame.Timeline
                );
            }
            else
            {
                (_driver, var shouldWarn) = CompositionInteropDriver.TryClaimUnpresentableWarning(_driver);
                if (shouldWarn)
                    _logger.LogWarning(
                        "Unpresentable frame: domain={Domain}, format={Format}, type={Type}. "
                            + "Expected a D3D11VA or D3D12VA GpuVideoFrame or a Bgra32 CPU frame.",
                        frame.MemoryDomain, frame.Format, frame.GetType().Name
                    );
            }
        }
        catch (Exception ex)
        {
            WarnPresentFailure(ex);
            job = null;
        }
        finally
        {
            if (job is null)
                frame.Dispose();
        }

        if (job is not null)
            StartConvert(job);
    }

    private void WarnPresentFailure(Exception ex)
    {
        (_driver, var shouldWarn) = CompositionInteropDriver.TryClaimPresentFailureWarning(_driver);
        if (!shouldWarn)
            return;
        _logger.LogWarning(
            ex,
            "Present failed after {Frames} frame(s); suppressing further per-frame errors.",
            Volatile.Read(ref _framesPresented)
        );
    }

    /// <summary>
    /// Builds the D3D11 converter for <paramref name="frame"/> with the output the super-resolution
    /// decision wants (#560), rebuilding it when that output has been wanted for the settle
    /// interval, and records the status. Runs after the device-loss, resolution and rebind decisions,
    /// so a converter they dropped is built here at once.
    /// </summary>
    private void EnsureConverterOutput(IVideoFrame frame, nint texture, nint device, bool dropForToggle)
    {
        if (dropForToggle && _gpuConverter is not null)
            DropGpuConverter(GpuConverterDropReason.SuperResolutionToggled);

        var inputs = SuperResolutionInputsFor(frame, texture, device);
        var applied = _gpuConverter is { } built
            ? built.Output.SuperResolution ? built.Output : PresenterOutput.Shader(built.Width, built.Height)
            : (PresenterOutput?)null;
        (_driver, var wanted, var decided, var dropForOutputChange) =
            CompositionInteropDriver.AdvanceSuperResolutionOutput(_driver, in inputs, applied, Stopwatch.GetTimestamp(), OutputSettleTicks);

        if (dropForOutputChange && _gpuConverter is not null)
            DropGpuConverter(GpuConverterDropReason.OutputChange);

        if (_gpuConverter is null)
        {
            var output = wanted;
            if (output.SuperResolution && !SuperResolutionLease.Process.TryAcquire(this))
                output = PresenterOutput.Shader(frame.Width, frame.Height);

            if (!output.SuperResolution)
            {
                var ring = PlanRing(frame).Immediate;
                output = PresenterOutput.Shader(ring.Width, ring.Height);
            }

            _gpuConverter = new D3D11Nv12SharedConverter(texture, frame.Width, frame.Height, output, _logger);
            _driver = CompositionInteropDriver.OnBuiltGpuConverter(_driver, ActiveGpuBackend.D3D11);
            if (!_gpuConverter.Output.SuperResolution)
                SuperResolutionLease.Process.Release(this);
            UpdateSurfaceLayout();
        }

        (_driver, var status) = CompositionInteropDriver.RecordSuperResolutionBuildStatus(
            _driver,
            _gpuConverter.Output.SuperResolution,
            _gpuConverter.SuperResolutionFailed,
            decided
        );
        Volatile.Write(ref _superResolutionStatus, (int)status);
    }

    private SuperResolutionInputs SuperResolutionInputsFor(IVideoFrame frame, nint texture, nint device)
    {
        if (!_driver.DriverSuperResolution)
            return new SuperResolutionInputs { FrameWidth = frame.Width, FrameHeight = frame.Height };

        if (device == nint.Zero || device != _driver.VendorDevice)
        {
            var vendorId = D3D11Nv12SharedConverter.AdapterVendorOf(texture);
            _driver = CompositionInteropDriver.RecordAdapterVendor(_driver, device, vendorId);
        }

        var visible = VideoPlacement.Of(
                Placement, Bounds.Width, Bounds.Height, frame.Width, frame.Height, frame.SampleAspectRatio, frame.Rotation)
            .Visible(Bounds.Width, Bounds.Height, frame.Width, frame.Height);
        var (targetWidth, targetHeight) = visible.PhysicalSize(RenderScaling);
        var source = visible.IsEmpty
            ? new RingSize(frame.Width, frame.Height)
            : ViewSizedRingPolicy.Cap(
                new SourceRect(visible.SourceX, visible.SourceY, visible.SourceWidth, visible.SourceHeight), frame.Width, frame.Height);

        return new SuperResolutionInputs(
            Enabled: true,
            D3D11Nv12Frame: frame.Format == FrameFlow.Media.PixelFormat.Nv12,
            FrameWidth: frame.Width,
            FrameHeight: frame.Height,
            SourceWidth: source.Width,
            SourceHeight: source.Height,
            TargetWidth: targetWidth,
            TargetHeight: targetHeight,
            AdapterVendorId: _driver.VendorId,
            RemoteSession: RemoteSession.IsActive,
            LeaseAvailable: SuperResolutionLease.Process.IsAvailableTo(this),
            Failed: _driver.SuperResolutionFailed);
    }

    private void ReportUnsupportedFrames()
    {
        (_driver, var statusToWrite) = CompositionInteropDriver.ReportUnsupportedFrames(_driver);
        if (statusToWrite is { } status)
            Volatile.Write(ref _superResolutionStatus, (int)status);
    }

    private double RenderScaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;

    /// <summary>
    /// Presents a D3D12VA frame (#429): the same converter decisions as the D3D11VA path, except
    /// that a new decode device rebuilds the converter.
    /// </summary>
    private void PresentD3D12(GpuVideoFrame frame, nint texture, ref ConvertJob? job)
    {
        var frameSpec = new D3D12FrameSpec(D3D12YuvSharedConverter.DeviceIdentity(texture), frame.Width, frame.Height);
        var cached = new CachedConverterMetadata(
            HasCached: _d3d12Converter is not null,
            Device: _d3d12Converter?.SourceDevicePointer ?? nint.Zero,
            DeviceLost: _d3d12Converter?.IsDeviceLost ?? false,
            Width: _d3d12Converter?.Width ?? 0,
            Height: _d3d12Converter?.Height ?? 0,
            Format: null,
            Resizable: true
        );
        var preStep = CompositionInteropDriver.DecideD3D12PreStep(_driver, in frameSpec, in cached);
        if (preStep.DropBackendFirst)
            DropGpuConverter(GpuConverterDropReason.BackendChange);

        switch (preStep.Action)
        {
            case ConverterAction.RebuildForDeviceLoss:
                DropGpuConverter(GpuConverterDropReason.DeviceLost);
                break;
            case ConverterAction.RebuildForResolutionChange:
                DropGpuConverter(GpuConverterDropReason.ResolutionChange);
                break;
            case ConverterAction.ResizeInPlace:
                ResizeD3D12Converter(frame);
                break;
            case ConverterAction.RebindDecodeDevice when preStep.DropForDecodeDeviceChange:
                DropGpuConverter(GpuConverterDropReason.DecodeDeviceChange);
                break;
        }

        if (_d3d12Converter is null)
        {
            _d3d12Converter = new D3D12YuvSharedConverter(texture, frame.Width, frame.Height, PlanRing(frame).Immediate, _logger);
            _driver = CompositionInteropDriver.OnBuiltGpuConverter(_driver, ActiveGpuBackend.D3D12);
            UpdateSurfaceLayout();
        }

        var converter = _d3d12Converter;
        FitRingToView(converter, frame);
        PresentRing(
            ref job,
            frame,
            PresentSource.D3D12,
            frame.Width,
            frame.Height,
            converter.Ring.Width,
            converter.Ring.Height,
            converter.GetSharedHandle,
            i =>
            {
                bool converted = converter.ConvertInto(i, frame);
                if (!converted && !converter.IsDeviceLost)
                    Interlocked.Increment(ref _framesDropped);
                return converted;
            },
            frame.Pts,
            frame.Timeline
        );
    }

    /// <summary>
    /// Whether ring slot <paramref name="i"/> has no present in flight.
    /// </summary>
    private bool SlotFree(int i)
    {
        var t = _presentTasks[i];
        return t is null || t.IsCompleted;
    }

    private void PresentRing(
        ref ConvertJob? job,
        IVideoFrame frame,
        PresentSource source,
        int width,
        int height,
        int ringWidth,
        int ringHeight,
        Func<int, nint> getSharedHandle,
        Func<int, bool> fill,
        TimeSpan pts,
        TimelineId timeline
    )
    {
        (_driver, var plan) = CompositionInteropDriver.AdvancePresentRing(_driver, source, width, height, SlotFree);

        if (plan.ReimportRing)
            DetachRing();

        if (plan.UpdateLayout)
            UpdateSurfaceLayout();

        if (plan.Drop)
        {
            Interlocked.Increment(ref _framesDropped);
            return;
        }

        job = new ConvertJob(
            0,
            frame,
            plan.SlotIndex,
            source,
            ringWidth,
            ringHeight,
            getSharedHandle,
            fill,
            pts,
            timeline,
            _driver.Redrawing ? null : _sink,
            _lifecycle.Binding
        );
    }

    /// <summary>
    /// Runs <paramref name="job"/>'s conversion on the thread pool and has its completion hand the
    /// slot to the compositor on the UI thread (#781).
    /// </summary>
    private void StartConvert(ConvertJob job)
    {
        (_driver, var convertId) = CompositionInteropDriver.BeginConvert(_driver);
        job.ConvertId = convertId;
        _converting = job;
        job.Run = Task.Run(() => job.Execute(this));
        job.Run.ContinueWith(
            static (_, state) =>
            {
                var (view, done) = ((CompositionInteropVideoView, ConvertJob))state!;
                view.PostCompletion(done);
            },
            (this, job),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    /// <summary>
    /// Starts a conversion of <paramref name="frame"/> into ring slot 0 with <paramref name="fill"/>.
    /// For tests.
    /// </summary>
    internal Task ConvertForTest(IVideoFrame frame, Func<int, bool> fill)
    {
        var job = new ConvertJob(
            0, frame, 0, PresentSource.Cpu, frame.Width, frame.Height, _ => nint.Zero, fill, frame.Pts, frame.Timeline, _sink, _lifecycle.Binding)
        {
            Completed = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        StartConvert(job);
        return job.Completed.Task;
    }

    private void PostCompletion(ConvertJob job)
    {
        try
        {
            Dispatcher.UIThread.Post(() => CompleteConvert(job), DispatcherPriority.Render);
        }
        catch
        {
            // A dispatcher shutting down: nothing hands the slot off, and the view presents no more.
            job.Frame.Dispose();
            job.Completed?.TrySetResult();
        }
    }

    private void CompleteConvert(ConvertJob job)
    {
        try
        {
            CompleteConvertCore(job);
        }
        finally
        {
            job.Completed?.TrySetResult();
        }
    }

    private void CompleteConvertCore(ConvertJob job)
    {
        Volatile.Write(ref _lastConvertTicks, job.ElapsedTicks);
        PresenterTeardownMetrics.RecordConvert(job.ElapsedTicks, SourceTag(job.Source));

        (_driver, var decision) = CompositionInteropDriver.CompleteConvert(
            _driver,
            job.ConvertId,
            job.Error is not null,
            job.Filled
        );
        if (decision.Outcome == ConvertCompletionOutcome.Stale)
        {
            job.Frame.Dispose();
            return;
        }
        _converting = null;

        var kept = false;
        try
        {
            switch (decision.Outcome)
            {
                case ConvertCompletionOutcome.WarnAndDispose:
                    WarnPresentFailure(job.Error!);
                    break;
                case ConvertCompletionOutcome.KeepAndHandOff:
                    kept = true;
                    HandOff(job);
                    break;
            }
        }
        catch (Exception ex)
        {
            WarnPresentFailure(ex);
        }
        finally
        {
            if (kept)
                KeepPresented(job.Frame);
            else
                job.Frame.Dispose();

            if (decision.TriggerRedraw)
                RedrawForLayout();
            if (decision.SchedulePresentIfPending)
                SchedulePresentIfPending();
        }
    }

    private static string SourceTag(PresentSource source) =>
        source switch
        {
            PresentSource.Cpu => "cpu",
            PresentSource.D3D11 => "d3d11",
            _ => "d3d12",
        };

    /// <summary>
    /// Imports the slot <paramref name="job"/> filled, if it is not yet, and hands it to the surface.
    /// UI thread: every compositor call here is thread-affine.
    /// </summary>
    private void HandOff(ConvertJob job)
    {
        if (_interop is null || _surface is null)
            return;

        var idx = job.Slot;
        _imported[idx] ??= _interop.ImportImage(
            new PlatformHandle(
                job.GetSharedHandle(idx),
                KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle
            ),
            new PlatformGraphicsExternalImageProperties
            {
                // The ring's size, which is the frame's except while the driver upscales (#560).
                Width = job.RingWidth,
                Height = job.RingHeight,
                Format = PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm,
                // Our D3D11 textures are top-left origin (row 0 = top), like every D3D
                // surface. Avalonia defaults this flag to false (bottom-left / GL
                // convention), so a backend that honours it — e.g. the Intel HD 620's
                // ANGLE/GL compositor — samples the texture upside down.
                // Backends that happen to assume top-left ignore the flag, so the bug is
                // invisible on some GPUs and a vertical flip on others. Stating the true
                // origin makes orientation correct on every backend.
                TopLeftOrigin = true,
            }
        );

        var presentTask = _surface.UpdateWithKeyedMutexAsync(_imported[idx]!, 1, 0);
        TrackHandOff(idx, presentTask);

        // Count the COMMIT when the hand-off completes (ADR-0064 §Observability). Only RanToCompletion
        // bumps the committed counter — a faulted/cancelled present did not reach the screen.
        // Fire-and-forget off the UI thread; the drain/availability logic keys off the
        // original task (presentTask) so this continuation does not perturb sequencing.
        presentTask.ContinueWith(
            static (_, state) =>
            {
                var (self, sink, binding, framePts, frameTimeline) =
                    ((CompositionInteropVideoView, CompositionInteropVideoSink?, long, TimeSpan, TimelineId))state!;
                self.OnPresentCommitted(sink, binding, framePts, frameTimeline);
            },
            (this, job.PresentingSink, job.Binding, job.Pts, job.Timeline),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

        Interlocked.Increment(ref _framesPresented);
        // Stamp the presented frame's PTS + wallclock for the sink's diagnostics
        // snapshot (A/V drift). Single writer (this UI-thread present loop);
        // GetDiagnostics reads via Volatile from any thread.
        Volatile.Write(ref _lastPresentedPtsTicks, job.Pts.Ticks);
        Volatile.Write(ref _lastPresentedAtUtcTicks, DateTime.UtcNow.Ticks);
        LogProgress(job.Source);
    }

    /// <summary>
    /// One frame's conversion into ring slot <see cref="Slot"/>, run on the thread pool, and what the
    /// UI thread needs to hand the slot to the compositor once it has run (#781). It holds its own
    /// reference to the frame until the UI thread keeps or disposes it.
    /// </summary>
    private sealed class ConvertJob(
        long convertId,
        IVideoFrame frame,
        int slot,
        PresentSource source,
        int ringWidth,
        int ringHeight,
        Func<int, nint> getSharedHandle,
        Func<int, bool> fill,
        TimeSpan pts,
        TimelineId timeline,
        CompositionInteropVideoSink? presentingSink,
        long binding
    )
    {
        public long ConvertId { get; set; } = convertId;

        public IVideoFrame Frame { get; } = frame;

        public int Slot { get; } = slot;

        public PresentSource Source { get; } = source;

        public int RingWidth { get; } = ringWidth;

        public int RingHeight { get; } = ringHeight;

        public Func<int, nint> GetSharedHandle { get; } = getSharedHandle;

        public TimeSpan Pts { get; } = pts;

        public TimelineId Timeline { get; } = timeline;

        /// <summary>The sink told the frame was presented, or null for a redraw (#767).</summary>
        public CompositionInteropVideoSink? PresentingSink { get; } = presentingSink;

        public long Binding { get; } = binding;

        /// <summary>The conversion's run. Never faults: what the fill threw is <see cref="Error"/>.</summary>
        public Task Run { get; set; } = Task.CompletedTask;

        /// <summary>
        /// Completes once the UI thread has run the conversion's completion, whichever way it ended.
        /// Only a test's conversion has one.
        /// </summary>
        public TaskCompletionSource? Completed { get; init; }

        /// <summary>Whether the frame was drawn into the slot; false when device loss was observed.</summary>
        public bool Filled { get; private set; }

        public Exception? Error { get; private set; }

        public long ElapsedTicks { get; private set; }

        /// <summary>Fills the slot. Read once <see cref="Run"/> has completed.</summary>
        public void Execute(CompositionInteropVideoView view)
        {
            // Stamp "a Blt is about to start" for the stall watchdog: if fill() (the VideoProcessorBlt)
            // hangs in the GPU driver, this timestamp goes stale while the sink keeps accepting frames —
            // the watchdog's stall signature (investigation 2026-06-12 §9).
            var started = Stopwatch.GetTimestamp();
            Volatile.Write(ref view._lastBltStartedTicks, started);
            try
            {
                Filled = fill(Slot);
            }
            catch (Exception ex)
            {
                Error = ex;
            }
            ElapsedTicks = Stopwatch.GetTimestamp() - started;
        }
    }

    /// <summary>
    /// Records <paramref name="handOff"/>, a present's compositor hand-off, as in flight on ring slot
    /// <paramref name="slot"/>: the slot is not filled again, and the producer whose ring it is is
    /// not disposed, until it completes. UI thread. The present calls it; tests call it in place of
    /// a present, which the headless backend cannot make.
    /// </summary>
    internal void TrackHandOff(int slot, Task handOff) => _presentTasks[slot] = handOff;

    /// <summary>
    /// The compositor took a frame's hand-off. Counts the commit, and tells
    /// <paramref name="sink"/> its frame was presented, unless the binding it was presented
    /// under has ended (ADR-0085, decision 5). Runs on whichever thread completed the hand-off.
    /// </summary>
    /// <remarks>
    /// The commit is counted whatever the binding: the compositor did drain the hand-off, and the
    /// counters span the view's life. <c>FramePresented</c> rides the commit, not the enqueue, so
    /// it means the same thing the committed counter does: this frame reached the screen. A
    /// faulted or cancelled hand-off never gets here, so a consumer is never told about a frame
    /// that device loss ate, and a view that has stopped presenting tells nobody. The number is
    /// compared under <see cref="_presentGate"/>, and the handlers run outside it.
    /// </remarks>
    internal void OnPresentCommitted(CompositionInteropVideoSink? sink, long binding, TimeSpan pts, TimelineId timeline)
    {
        Interlocked.Increment(ref _framesCommitted);
        Volatile.Write(ref _lastCommittedAtUtcTicks, DateTime.UtcNow.Ticks);

        bool current;
        lock (_presentGate)
            current = CompositionInteropDriver.ShouldRaiseFramePresented(binding, _lifecycle.Binding, _lifecycle.Presents);

        if (current)
            sink?.RaiseFramePresented(pts, timeline);
    }

    private void LogProgress(PresentSource source)
    {
        var presented = Volatile.Read(ref _framesPresented);

        (_driver, var shouldLog) = CompositionInteropDriver.RecordPathLive(_driver, source);
        if (shouldLog)
        {
            if (source == PresentSource.D3D11)
            {
                _logger.LogInformation(
                    "ZERO-COPY PATH LIVE: D3D11VA NV12/P010 -> pixel-shader BGRA ({N}-buffer shared keyed-mutex "
                        + "ring) -> ICompositionGpuInterop.ImportImage -> compositor. No CPU round-trip.",
                    D3D11Nv12SharedConverter.BufferCount
                );
            }
            else if (source == PresentSource.D3D12)
            {
                _logger.LogInformation(
                    "ZERO-COPY PATH LIVE: D3D12VA NV12/P010 -> D3D12 pixel-shader BGRA -> D3D11 copy ({N}-buffer "
                        + "shared keyed-mutex ring) -> ICompositionGpuInterop.ImportImage -> compositor. No CPU round-trip.",
                    D3D12YuvSharedConverter.BufferCount
                );
            }
            else
            {
                _logger.LogInformation(
                    "CPU-UPLOAD FALLBACK LIVE: CPU BGRA frame -> staging -> shared keyed-mutex texture "
                        + "({N}-buffer ring) -> ICompositionGpuInterop.ImportImage -> compositor (software "
                        + "decode, or a hardware frame the decoder downloaded because the video path "
                        + "does not take GPU frames).",
                    D3D11Nv12SharedConverter.BufferCount
                );
            }
        }

        // Report the same total the diagnostics snapshot does. Logging only the ring-full
        // count printed "0 dropped" while the sink was superseding a third of the frames at
        // 1080p60 — that line is quoted in #128 as evidence the presenter was healthy.
        // Split the two so the operational signal says where the loss is.
        if (presented % 120 == 0)
            _logger.LogInformation(
                "Sustained presentation ({Mode}): {Presented} presented, {Dropped} dropped "
                    + "({Superseded} superseded at the sink, {Presenter} ring-full or GPU-busy).",
                source switch
                {
                    PresentSource.D3D11 => "zero-copy",
                    PresentSource.D3D12 => "zero-copy, D3D12",
                    _ => "cpu-upload",
                },
                presented,
                Volatile.Read(ref _framesDropped) + (_sink?.FramesSuperseded ?? 0),
                _sink?.FramesSuperseded ?? 0,
                Volatile.Read(ref _framesDropped)
            );
    }

    /// <summary>
    /// Tears the view down for good: the compositor side, if the view is presenting, and its sink.
    /// The view's own sink is disposed, even while a player still feeds it, which then has every
    /// frame disposed on arrival; a caller's sink is let go, not disposed. A frame the view still
    /// holds, the one it presented last while presenting, is released; one it handed back to a
    /// caller's sink at a detach stays with that sink while a player holds it. The view presents
    /// nothing afterwards, and <see cref="Sink"/> reads <see langword="null"/>.
    /// <see cref="EnsureSink"/>, <see cref="Initialize"/>, <see cref="IVideoSurface.AttachSink"/>
    /// and assigning a sink then throw <see cref="ObjectDisposedException"/>. Call on the UI
    /// thread.
    /// </summary>
    /// <returns>
    /// A task that completes once the producers are disposed, those the view dropped while it
    /// presented included, or handed to the background reaper when the compositor does not drain in
    /// time, and once a stall check already running, with any <see cref="PresenterStalled"/> or
    /// <see cref="PresenterRecovered"/> handler it raised, has returned. It faults with what any step
    /// threw, such as a frame that failed to release, after every step has run. A call made while
    /// the first one's teardown runs, or after, tears nothing down again: it waits for that teardown
    /// and ends as it did (ADR-0086, decision 3).
    /// </returns>
    public ValueTask DisposeAsync() =>
        _dispose.TryBegin() ? _dispose.EndAsync(TearDownAsync()) : _dispose.WaitAsync();

    /// <summary>
    /// The teardown the first <see cref="DisposeAsync"/> runs: the dispose's transition, on the UI
    /// thread up to the compositor's drain. Asynchronous, so what a step throws ends the task
    /// rather than the call, and the calls that wait for it see it.
    /// </summary>
    private async ValueTask TearDownAsync() =>
        await Combined(Apply(_lifecycle.Dispose())).ConfigureAwait(false);

    /// <summary>
    /// Observes the teardown a visual-tree detach (or window close), or clearing
    /// <see cref="Sink"/>, started and did not wait for:
    /// the UI thread is never blocked on the compositor. The teardown is self-contained (it owns
    /// snapshots of every resource it frees), so fire-and-forget is safe here;
    /// <see cref="DisposeAsync"/> returns the same work when a caller wants completion. A fault
    /// continuation observes the discarded task so a teardown error never surfaces as an
    /// unobserved task exception.
    /// </summary>
    private void ObserveTeardown(Task teardown)
    {
        if (!teardown.IsCompletedSuccessfully)
            teardown.ContinueWith(
                static (t, state) =>
                    ((ILogger)state!).LogWarning(t.Exception, "Presenter async teardown faulted."),
                _logger,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
    }

    /// <summary>
    /// Ordered teardown of one attachment's compositor side that never leaves the producer
    /// waiting on the compositor (investigation 2026-06-12, §6). Sequence: (1) stop producing,
    /// which the binding number has done: it moved before this ran, so nothing posts or commits
    /// a present for this attachment from here (ADR-0085, decision 5); (2) detach from the
    /// compositor and dispose the
    /// imported images through its render thread; (3) drain in-flight presents with a bounded
    /// wait; (4) on success dispose the producer off the UI thread, on timeout defer producer
    /// disposal to a background reaper (never block, never leak).
    /// </summary>
    /// <remarks>
    /// Everything that reads the view's fields runs here, on the UI thread, before the wait:
    /// the present tasks, the imported ring, the surface and the producers are taken and the
    /// fields cleared. The wait and what follows it run on <see cref="FinishTeardownAsync"/>,
    /// which sees only what it was handed. A reattach during the wait builds a new ring and new
    /// producers in the cleared fields, and this teardown can neither dispose them nor present
    /// into them (#650).
    /// </remarks>
    private Task StopPresenting()
    {
        // Observability (investigation 2026-06-12): time the ordered teardown so the healthy
        // "drained cleanly" path is visible in logs + the FrameFlow.Presenter meter, not just
        // the deferral. Without this a clean teardown leaves no trace and the fix can only be
        // seen when it hits the bad (wedged) path.
        var teardownStart = PresenterTeardownMetrics.BeginTeardown();

        // Stop the stall watchdog before teardown so it cannot fire on the intended stop. A check
        // already running reads the published snapshot, which says the view has stopped, and the
        // teardown ends only once it has returned (ADR-0086, decision 3).
        var watchdogStopped = _stallWatchdog?.DisposeAsync().AsTask() ?? Task.CompletedTask;
        _stallWatchdog = null;

        // Step 2: detach the surface visual from the control and dispose every imported
        // image via its IAsyncDisposable. ICompositionImportedGpuImage.DisposeAsync posts to
        // the compositor render thread, which releases the compositor's open copy of each
        // shared texture AND its keyed mutex — on the compositor's device. This must happen
        // before we destroy the producer ring, or the producer's Release blocks resolving a
        // mutex another (possibly wedged) device still holds.
        //
        // The surface visual + drawing surface are Avalonia composition objects: their teardown
        // serializes through the compositor's UI-thread commit cycle (non-blocking enqueue, not
        // a GPU release), so we dispose them HERE on the UI thread — they are not part of the
        // cross-device keyed-mutex rendezvous and must not be touched off-thread.
        if (_surfaceVisual is not null)
        {
            try { ElementComposition.SetElementChildVisual(this, null); }
            catch (Exception ex) { _logger.LogDebug(ex, "Detaching surface visual on teardown faulted (ignored)."); }
            _surfaceVisual = null;
        }

        // Snapshot the in-flight present tasks BEFORE disposing the imported ring — the image
        // disposal and the present hand-off are distinct pieces of compositor work, and the
        // snapshot must capture the present tasks while they're still referenced.
        var presentSnapshot = (Task?[])_presentTasks.Clone();
        Array.Clear(_presentTasks);

        var converting = _converting;
        _converting = null;
        (_driver, var stopDecision) = CompositionInteropDriver.OnStopPresenting(_driver);
        if (stopDecision.HadInFlightConvert && converting is not null)
            KeepPresented(converting.Frame.AddRef());

        var importedDisposal = DisposeImportedAsync();

        try { _surface?.Dispose(); }
        catch (Exception ex) { _logger.LogDebug(ex, "Disposing the drawing surface on teardown faulted (ignored)."); }
        _surface = null;

        _interop = null;
        _compositor = null;

        var converter = _gpuConverter;
        var d3d12Converter = _d3d12Converter;
        var uploader = _cpuUploader;
        _gpuConverter = null;
        _d3d12Converter = null;
        _cpuUploader = null;
        if (stopDecision.ReleaseSuperResolutionLease)
            SuperResolutionLease.Process.Release(this);

        var producersDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _d3d12Retired = D3D12GateAfterTeardown(_d3d12Retired, stopDecision.GateD3D12NextAttachment || d3d12Converter is not null, producersDisposed.Task);

        // What this attachment let go of while presenting: the rings it detached, whose release the
        // producers taken above wait for, since a source flip kept their producer; and the producers
        // it dropped, which the reaper disposes on its own.
        var ringsReleased = _ringsReleased;
        var retirements = _retirements;
        _ringsReleased = Task.CompletedTask;
        _retirements = Task.CompletedTask;

        // Step 3: drain in-flight presents (a present holding key 1 must finish and release
        // to 0). Both the imported disposal and the drain need the compositor render thread
        // to make progress, so wait on them together under one deferral deadline, with the rings
        // this attachment detached earlier. The view's own conversion is awaited separately
        // without the 250 ms compositor bound (#804).
        var presentDrain = DrainPresentsAsync(presentSnapshot);
        var convertingRun = converting?.Run ?? Task.CompletedTask;
        var gating = Task.WhenAll(importedDisposal, presentDrain, ringsReleased);
        return FinishTeardownAsync(
            gating,
            convertingRun,
            retirements,
            watchdogStopped,
            teardownStart,
            RetirementTime,
            _logger,
            producersDisposed,
            converter,
            d3d12Converter,
            uploader
        );
    }

    /// <summary>
    /// The gate the next attachment waits on once a teardown has run (ADR-0085, decision 2): the
    /// gate as it stood, joined with the disposal of the teardown's producers when it took a D3D12
    /// converter, which holds decoder frames for its draws until it is disposed. Joined, never
    /// replaced: a D3D12 converter dropped while presenting and still being disposed holds the next
    /// attachment as well.
    /// </summary>
    internal static Task D3D12GateAfterTeardown(Task gate, bool tookD3D12Converter, Task producersDisposed) =>
        tookD3D12Converter ? Join(gate, producersDisposed) : gate;

    /// <summary>
    /// Steps 3 and 4 of <see cref="StopPresenting"/>: waits for the view's own conversion (without
    /// the 250 ms compositor bound, #804) and for the compositor to drain on <paramref name="timeProvider"/>,
    /// then disposes the producers off the UI thread (or hands them to the reaper and awaits the
    /// full reclaim, so <see cref="DisposeAsync"/> completes only once teardown finishes).
    /// Visual-tree detach observes without awaiting so the UI thread stays free.
    /// </summary>
    private static async Task FinishTeardownAsync(
        Task gating,
        Task convertingRun,
        Task retirements,
        Task watchdogStopped,
        long teardownStart,
        TimeProvider timeProvider,
        ILogger logger,
        TaskCompletionSource producersDisposed,
        D3D11Nv12SharedConverter? converter,
        D3D12YuvSharedConverter? d3d12Converter,
        D3D11BgraUploader? uploader
    )
    {
        try
        {
            // Await any in-flight conversion without the 250 ms compositor bound (#804), logging
            // once if it exceeds SlowWorkWarning.DefaultInterval. Capture any fault so producer
            // disposal, retirements, and producersDisposed always run before surfacing it.
            Exception? conversionFault = null;
            try
            {
                await SlowWorkWarning.AwaitAsync(
                    convertingRun,
                    SlowWorkWarning.DefaultInterval,
                    timeProvider,
                    () =>
                    {
                        PresenterTeardownMetrics.RecordSlowConversion();
                        logger.LogWarning("Presenter teardown is still waiting for an in-flight conversion (#804).");
                    }
                ).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                conversionFault = ex;
            }

            // One bound for the compositor drain before deferring to the background reaper, driven
            // by the injected TimeProvider so tests advance deterministically without sleeping.
            var deadline = gating.IsCompleted
                ? Task.CompletedTask
                : Task.Delay(PresentDrainTimeout, timeProvider);
            var drained = await CompletesByAsync(gating, deadline).ConfigureAwait(false);

            Exception? fault = null;
            if (drained)
            {
                fault = await PresenterTeardownReaper
                    .DisposeOffThreadAsync([converter, d3d12Converter, uploader])
                    .ConfigureAwait(false);
                producersDisposed.TrySetResult();
            }
            else
            {
                logger.LogWarning(
                    "Presenter teardown: compositor did not drain in-flight presents within {Timeout}ms; "
                        + "deferring producer disposal to the background reaper to keep the UI thread free.",
                    (int)PresentDrainTimeout.TotalMilliseconds
                );
                PresenterTeardownMetrics.RecordDeferred();
                var reaping = PresenterTeardownReaper
                    .Enqueue(gating, logger, converter, d3d12Converter, uploader);
                await reaping.ConfigureAwait(false);
                producersDisposed.TrySetResult();
            }

            var drainDecision = CompositionInteropDriver.EvaluateTeardownDrain(
                drainedBeforeTimeout: drained,
                hasConversionFault: conversionFault is not null,
                hasDisposeFault: fault is not null
            );
            if (drainDecision.RecordCompleted)
            {
                var elapsedMs = PresenterTeardownMetrics.RecordCompleted(teardownStart);
                logger.LogInformation(
                    "Presenter teardown completed cleanly in {ElapsedMs:F0}ms: compositor drained in-flight "
                        + "presents and the producer rings were disposed off the UI thread (no deadlock).",
                    elapsedMs
                );
            }

            // Full teardown waits for every producer dropped earlier by this attachment (#804).
            await retirements.ConfigureAwait(false);
            switch (drainDecision.FaultKind)
            {
                case TeardownFaultKind.Aggregate:
                    throw new AggregateException(conversionFault!, fault!);
                case TeardownFaultKind.DisposeOnly:
                    ExceptionDispatchInfo.Throw(fault!);
                    break;
                case TeardownFaultKind.ConversionOnly:
                    ExceptionDispatchInfo.Throw(conversionFault!);
                    break;
            }
        }
        finally
        {
            producersDisposed.TrySetResult();
            await watchdogStopped.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Disposes the current <see cref="_imported"/> ring through the compositor and nulls the
    /// <see cref="_imported"/> slots (but <b>not</b> <see cref="_presentTasks"/> — the caller
    /// snapshots and drains those separately, since the in-flight present is a distinct piece
    /// of compositor work from the image disposal). Each
    /// <see cref="ICompositionImportedGpuImage"/> is an <see cref="IAsyncDisposable"/> whose
    /// <c>DisposeAsync</c> posts to the compositor render thread; the returned task completes
    /// when all of them finish (or never, if the compositor is wedged — bounded by the
    /// caller). Safe to call with an empty ring.
    /// </summary>
    private Task DisposeImportedAsync()
    {
        List<Task>? disposals = null;
        for (var i = 0; i < _imported.Length; i++)
        {
            var img = _imported[i];
            _imported[i] = null;
            if (img is null)
                continue;
            (disposals ??= new List<Task>()).Add(DisposeImportedOneAsync(img));
        }
        return disposals is null ? Task.CompletedTask : Task.WhenAll(disposals);
    }

    private async Task DisposeImportedOneAsync(ICompositionImportedGpuImage img)
    {
        try
        {
            await img.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Disposing an imported compositor image faulted (ignored).");
        }
    }

    /// <summary>
    /// Awaits the in-flight present hand-offs in <paramref name="presentTasks"/> (the
    /// compositor's <c>UpdateWithKeyedMutexAsync</c> tasks, captured by the caller before any
    /// ring clearing). Faults are swallowed — a faulted present has still released its keyed
    /// mutex, which is all the drain cares about.
    /// </summary>
    private static Task DrainPresentsAsync(Task?[] presentTasks)
    {
        List<Task>? inflight = null;
        foreach (var t in presentTasks)
        {
            if (t is { IsCompleted: false })
                (inflight ??= new List<Task>()).Add(t);
        }
        if (inflight is null)
            return Task.CompletedTask;
        return Task.WhenAll(inflight).ContinueWith(
            static _ => { },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    /// <summary>
    /// Awaits <paramref name="task"/> but returns <see langword="false"/> if it has not
    /// completed by <paramref name="deadline"/> (instead of blocking forever). The
    /// timed-out task is left running for the reaper to observe.
    /// </summary>
    private static async Task<bool> CompletesByAsync(Task task, Task deadline)
    {
        if (!task.IsCompleted)
            await Task.WhenAny(task, deadline).ConfigureAwait(false);
        return task.IsCompleted;
    }

    /// <summary>
    /// Disposes the imported ring through the compositor on a source flip or a producer drop, and
    /// clears the ring + present-task arrays. On the live present cadence (UI thread): the
    /// disposals are posted to the compositor render thread and not awaited here, so the UI thread
    /// is not blocked. The present-task slots are cleared so the next ring re-imports from scratch
    /// on the next present.
    /// </summary>
    /// <returns>
    /// The ring's release: completes once the compositor has disposed its imported images and the
    /// presents in flight on it have drained, in ADR-0064's order. Its producer may be disposed only
    /// after that. Never faults.
    /// </returns>
    private Task DetachImported()
    {
        // Snapshot the presents before the slots are cleared: they are what the release waits for.
        var presentSnapshot = (Task?[])_presentTasks.Clone();
        Array.Clear(_presentTasks);
        var importedDisposal = DisposeImportedAsync(); // nulls _imported slots, posts disposals to compositor.
        return Task.WhenAll(importedDisposal, DrainPresentsAsync(presentSnapshot));
    }

    /// <summary>
    /// Hands producers the view dropped while presenting to the reaper, which disposes them off the
    /// UI thread once the compositor has released the rings they filled: each ring's imported images
    /// disposed and the presents that used it drained (ADR-0064's keyed-mutex order; ADR-0086,
    /// decision 3). Detaches the current ring, so the next present imports a new one. The teardown
    /// waits for the disposal within its bounded drain. UI thread.
    /// </summary>
    /// <param name="holdsDecoderFrames">
    /// Whether a producer is a D3D12 converter, which holds decoder frames for its draws until it is
    /// disposed: the next attachment presents nothing until it is (ADR-0085, decision 2).
    /// </param>
    /// <param name="producers">The producers to dispose; null entries are skipped.</param>
    /// <returns>The disposal, which completes once they are disposed. Never faults.</returns>
    internal Task RetireProducers(bool holdsDecoderFrames, params IDisposable?[] producers)
    {
        // Gated on every ring detached so far, not only this one: a ring a source flip detached
        // earlier may be one of these producers' own.
        DetachRing();
        var retired = PresenterTeardownReaper.Retire(_ringsReleased, _logger, RetirementTime, producers);
        _retirements = Join(_retirements, retired);
        if (holdsDecoderFrames)
            _d3d12Retired = Join(_d3d12Retired, retired);
        return retired;
    }

    /// <summary>
    /// Detaches the imported ring, as a source flip does, and keeps its release with those of the
    /// rings detached before it, for whatever disposes their producers. UI thread. The flip calls
    /// it; tests call it in place of a flip, which needs frames from two sources.
    /// </summary>
    internal void DetachRing() => _ringsReleased = Join(_ringsReleased, DetachImported());

    /// <summary>
    /// A task that completes once <paramref name="held"/> and <paramref name="added"/> both have,
    /// and holds no more than the two that have not. Neither may fault.
    /// </summary>
    private static Task Join(Task held, Task added) =>
        held.IsCompleted ? added
        : added.IsCompleted ? held
        : Task.WhenAll(held, added);

    private void DropGpuConverter(GpuConverterDropReason reason)
    {
        switch (reason)
        {
            case GpuConverterDropReason.DeviceChangeRebindFailed:
                _logger.LogWarning(
                    "Presenter GPU converter could not rebind to the new decode device (warm-sink player swap, "
                        + "ADR-0064); falling back to dropping it and rebuilding on the new device on the next frame."
                );
                PresenterTeardownMetrics.RecordDeviceChangeRebuild();
                break;
            case GpuConverterDropReason.ResolutionChange:
                _logger.LogInformation(
                    "Presenter GPU converter dimensions changed (mixed-resolution playlist item); dropping it and "
                        + "rebuilding at the new size on the next frame."
                );
                PresenterTeardownMetrics.RecordResolutionChangeRebuild();
                break;
            case GpuConverterDropReason.BackendChange:
                _logger.LogInformation(
                    "Presenter frames switched between D3D11VA and D3D12VA; dropping the GPU converter and building "
                        + "the other one."
                );
                break;
            case GpuConverterDropReason.FormatChange:
                _logger.LogInformation(
                    "Presenter D3D11VA frames changed sample format; rebuilding the converter for it (#559)."
                );
                break;
            case GpuConverterDropReason.DecodeDeviceChange:
                _logger.LogInformation(
                    "Presenter D3D12VA frames come from a new decode device; rebuilding the D3D12 converter on it."
                );
                break;
            case GpuConverterDropReason.OutputChange:
                _logger.LogInformation(
                    "Presenter output settled on {Mode} at {W}x{H}; rebuilding the converter for it (#560).",
                    _driver.OutputSettle.Applied is { SuperResolution: true } ? "driver super resolution" : "the shader",
                    _driver.OutputSettle.Applied?.Width ?? 0,
                    _driver.OutputSettle.Applied?.Height ?? 0
                );
                break;
            case GpuConverterDropReason.SuperResolutionToggled:
                _logger.LogInformation(
                    "Presenter driver super resolution turned {State}; rebuilding the converter (#560).",
                    _driver.DriverSuperResolution ? "on" : "off"
                );
                break;
            default: // DeviceLost
                _logger.LogWarning(
                    "Presenter GPU converter device-loss (TDR / DEVICE_REMOVED) detected; dropping it and "
                        + "rebuilding on the next frame (step 6 guard)."
                );
                PresenterTeardownMetrics.RecordDeviceLostRebuild();
                break;
        }
        (_driver, var drop) = CompositionInteropDriver.OnDropGpuConverter(_driver);
        var conv = _gpuConverter;
        var d3d12 = _d3d12Converter;
        _gpuConverter = null;
        _d3d12Converter = null;
        if (drop.ReleaseSuperResolutionLease)
            SuperResolutionLease.Process.Release(this);
        RetireProducers(holdsDecoderFrames: drop.HoldsDecoderFrames || d3d12 is not null, conv, d3d12);
    }

    private void ResizeGpuConverter(IVideoFrame frame, nint texture)
    {
        // CA2000 is a false positive: the replaced parts are handed to the reaper below.
#pragma warning disable CA2000
        var retired = _gpuConverter!.TryResize(texture, frame.Width, frame.Height, PlanRing(frame).Immediate);
#pragma warning restore CA2000
        (_driver, var decision) = CompositionInteropDriver.OnResizeGpuConverter(
            _driver,
            succeeded: retired is not null,
            hasRetiredRing: retired is not null,
            deviceLost: _gpuConverter.IsDeviceLost
        );
        if (decision.FallbackDropReason is { } reason)
        {
            DropGpuConverter(reason);
            return;
        }
        if (decision.RecordResizeMetric)
            PresenterTeardownMetrics.RecordResolutionChangeResize();
        if (decision.RetireOldRing)
            RetireProducers(holdsDecoderFrames: false, retired);
    }

    private void ResizeD3D12Converter(IVideoFrame frame)
    {
#pragma warning disable CA2000
        bool ok = _d3d12Converter!.TryResize(frame.Width, frame.Height, PlanRing(frame).Immediate, out var retired);
#pragma warning restore CA2000
        (_driver, var decision) = CompositionInteropDriver.OnResizeGpuConverter(
            _driver,
            succeeded: ok,
            hasRetiredRing: retired is not null,
            deviceLost: _d3d12Converter.IsDeviceLost
        );
        if (decision.FallbackDropReason is { } reason)
        {
            DropGpuConverter(reason);
            return;
        }
        if (decision.RecordResizeMetric)
            PresenterTeardownMetrics.RecordResolutionChangeResize();
        if (decision.RetireOldRing)
            RetireProducers(holdsDecoderFrames: false, retired);
        if (decision.UpdateLayout)
            UpdateSurfaceLayout();
    }

    private void DropCpuUploader()
    {
        _logger.LogWarning(
            "Presenter CPU uploader device-loss (TDR / DEVICE_REMOVED) detected; dropping it and "
                + "rebuilding on the next frame (step 6 guard)."
        );
        PresenterTeardownMetrics.RecordDeviceLostRebuild();
        _driver = CompositionInteropDriver.OnDropCpuUploader(_driver);
        var upl = _cpuUploader;
        _cpuUploader = null;
        RetireProducers(holdsDecoderFrames: false, upl);
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using FFmpeg.AutoGen.Abstractions;
using FrameFlow.Decoding.Core;
using FrameFlow.Decoding.Diagnostics;
using FrameFlow.Decoding.Internal;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Media.Diagnostics;
using FrameFlow.Native.Core;
using FrameFlow.Native.Interop;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Decoding;

/// <summary>
/// Video decoder that accepts raw compressed packets and decodes them with FFmpeg, in
/// software or on a hardware backend. By default it converts each decoded frame to BGRA32,
/// reading a hardware frame back first, and yields managed <see cref="CpuVideoFrame"/>
/// instances with normalised presentation timestamps. With <see cref="YieldHardwareFrames"/>
/// it yields a hardware-decoded frame as a <see cref="GpuVideoFrame"/> instead, with no
/// transfer.
/// </summary>
/// <remarks>
/// <para>
/// <b>Ownership (ADR-0005, ADR-0012):</b>
/// This class owns the following native resources for its lifetime:
/// <list type="bullet">
///   <item><c>AVCodecContext*</c> (wrapped in <see cref="CodecContextHandle"/>)</item>
///   <item><c>AVFrame*</c> — one reusable decode frame (wrapped in <see cref="FrameHandle"/>)</item>
///   <item><c>AVPacket*</c> — one reusable packet (wrapped in <see cref="PacketHandle"/>)</item>
///   <item><c>SwsContext*</c> — pixel-format conversion context (wrapped in <see cref="SwsContextHandle"/>)</item>
/// </list>
/// After pixel data has been copied into the pooled managed buffer, the native frame is
/// unreffed and recycled. The managed <see cref="CpuVideoFrame"/> that crosses the queue
/// boundary carries only managed memory — no native pointers escape.
/// </para>
/// <para>
/// <b>Timestamps:</b>
/// Output PTS values are expressed as <see cref="TimeSpan"/> relative to the start of the
/// stream, normalised from the stream's time base using integer arithmetic.
/// Frames whose PTS is <c>AV_NOPTS_VALUE</c> are assigned <see cref="TimeSpan.Zero"/>.
/// Discontinuities are not corrected — the playback layer owns that policy.
/// </para>
/// <para>
/// <b>Threading (ADR-0009):</b>
/// Decode work runs on the thread that calls <see cref="DecodeAsync"/>. The caller is
/// responsible for running this on an appropriate worker task via <c>Task.Run</c>.
/// This class is not thread-safe; only one concurrent caller is supported.
/// </para>
/// <para>
/// <b>Pixel format:</b>
/// All output frames are converted to <c>BGRA32</c> via <c>sws_scale</c>.
/// The output stride is always <c>width * 4</c> (no padding).
/// </para>
/// </remarks>
public sealed partial class VideoDecoder : IVideoDecoder, IDecodeCodec<IVideoFrame>, IPoolWaiter
{
    private CodecContextHandle _codecCtx;
    private readonly FrameHandle _frame;
    private readonly PacketHandle _packet;
    private SwsContextHandle? _swsCtx;
    private readonly ILogger _logger;

    // Hardware-decode state (ADR-0033). Null/Zero when running software-only.
    // _hwDeviceCtxRef is an AVBufferRef* owned by this decoder, released on dispose.
    // _swFrame holds the CPU-side AVFrame target for av_hwframe_transfer_data.
    // _hwPixelFormat is the AVPixelFormat int we use to detect "this frame is on the GPU."
    private nint _hwDeviceCtxRef;

    // The shared device _hwDeviceCtxRef was borrowed from, lent or cached, which a device loss
    // is reported to (#759). Null for a device the decoder created, and once it is on software.
    // Read by the session through BoundDevice while the decode worker can clear it.
    private volatile HardwareDevice? _hwDeviceOwner;
    private FrameHandle? _swFrame;
    private int _hwPixelFormat = -1;

    // The unopened software context an Auto decoder reopens on if the hardware decoder rejects
    // the first packet (#572), with the codec it opens for. Null once the hardware decoder has
    // accepted a packet or the fallback has been taken. Touched under _codecSync.
    private CodecContextHandle? _softwareFallbackCtx;
    private nint _softwareFallbackCodec;

    // The threads the open context decodes on (#788). Set at open and again when the decoder falls
    // back to software; read by GetDiagnostics without taking the codec lock.
    private int _decodeThreads;

    // How the stream is meant to be shown (#542): the container's pixel shape, which wins over a
    // frame's, the codec parameters', which a frame without one falls back to, and the display
    // matrix's rotation. Set once by Open.
    private (int Num, int Den) _containerSampleAspectRatio;
    private (int Num, int Den) _codecSampleAspectRatio;
    private VideoRotation _rotation;

    // The caller's matrix for every frame's Bgra32 conversion and readback, or Auto (#841).
    private ColorMatrix _colorMatrix;

    // The hwframe pool the latest frame came from (#229), or null before the first hardware
    // frame and after a switch to software. Its size is mirrored in _hwPoolSize for the
    // snapshot. Written by the decode worker and on dispose, both under _codecSync.
    private DecodePoolGeneration? _pool;
    private int _hwPoolSize;

    // The surfaces the decoder opened with beyond the pool's default (extra_hw_frames, #384).
    // Set once by Open; part of every pool's budget.
    private int _extraHwFrames;

    // Set once the decoder has logged that a graph can hold more than its pool was opened for.
    private int _overPoolReported;

    // The most frames the decoder's graph can hold, from the last CheckFrameBudget; zero before
    // one. A growable pool is guarded at it (#416). Written by the graph, read by the decode
    // worker.
    private int _graphBudgetFrames;

    // Set once the decoder has logged a hardware pool format PixelFormat cannot name (#430).
    private int _unmappedFormatReported;

    /// <summary>
    /// Checks a graph's frame budget against the pool this decoder opened (ADR-0081, decision
    /// 4). A graph source calls it before each run.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The decoder hands the graph hardware frames, and a holder on the path declares no bound. A
    /// fixed pool has no size that is enough, a growable one takes GPU memory until an allocation
    /// fails, and a readback per frame is what yielding hardware frames exists to avoid, so the
    /// run is refused.
    /// </exception>
    internal void CheckFrameBudget(FrameBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        var backend = BoundBackend;

        // A growable pool is guarded at this count once its first frame arrives (#416). The
        // configurator's contract is to wire the same path for every graph, so every run's
        // budget is the same.
        if (budget.Frames is int frames)
            Volatile.Write(ref _graphBudgetFrames, frames);

        switch (DecodePoolGuard.Judge(backend, _extraHwFrames, YieldHardwareFrames, budget.Frames))
        {
            case PoolBudgetVerdict.Unbounded:
                throw new InvalidOperationException(
                    $"'{budget.UnboundedHolder}' declares no bound on the frames it holds, and "
                        + (DecodePoolGuard.SpareSurfaces(backend!.Value) is null
                            ? $"this decoder hands the graph frames from a {backend} pool that grows "
                                + "by a GPU surface for every frame held. "
                            : $"this decoder hands the graph frames from a fixed {backend} pool, which "
                                + "no size can cover. ")
                        + "Declare the node's Holding, or the sink's MaxHeldFrames (ADR-0081)."
                );
            case PoolBudgetVerdict.OverPool when Interlocked.Exchange(ref _overPoolReported, 1) == 0:
                LogBudgetOverPool(
                    _logger,
                    budget.Frames!.Value,
                    backend!.Value.ToString(),
                    DecodePoolGuard.BudgetFor(backend.Value, _extraHwFrames, graphFrames: 0)
                );
                break;
        }
    }

    /// <summary>
    /// The memory domains this decoder's frames can be in (#435). CPU and the bound backend's GPU
    /// domain (#566) when it yields hardware frames and a hardware backend bound, because it can
    /// still decode a frame in software after a renegotiation; CPU otherwise.
    /// </summary>
    internal FrameMemoryDomains EmittedDomains =>
        YieldHardwareFrames && BoundBackend is { } backend
            ? FrameMemoryDomains.Cpu | HardwareFrameDomains.Of(backend)
            : FrameMemoryDomains.Cpu;

    /// <summary>
    /// The backend the decoder opened on, or null when it opened for software decode. Unlike
    /// <see cref="HardwareBackend"/>, it does not follow a renegotiation to software.
    /// </summary>
    internal HardwareDecodeBackendKind? BoundBackend => BackendOf(_boundBackend);

    /// <summary>
    /// The shared device the decoder decodes on, lent or cached, which a device loss is reported
    /// to (#759). Null when it created its own device, opened for software decode, or fell back to
    /// software.
    /// </summary>
    internal HardwareDevice? BoundDevice => _hwDeviceOwner;

    /// <summary>
    /// The open codec context's <c>thread_count</c>, <c>thread_type</c> and
    /// <c>active_thread_type</c>, for the tests that check a context opened with the threading
    /// <see cref="DecoderThreading"/> chose (#788).
    /// </summary>
    internal unsafe (int Count, int Type, int Active) CodecThreads
    {
        get
        {
            lock (_codecSync)
            {
                ref AVCodecContext ctx = ref Unsafe.AsRef<AVCodecContext>((void*)_codecCtx.DangerousGetHandle());
                return (ctx.thread_count, ctx.thread_type, ctx.active_thread_type);
            }
        }
    }

    /// <summary>
    /// The backend a raw <c>_boundBackend</c> value names, or null for the software sentinel.
    /// Takes the value as an argument so a caller reads the field once: comparing it and then
    /// casting it is two reads, and the fallback can clear it between them (#579).
    /// </summary>
    internal static HardwareDecodeBackendKind? BackendOf(int raw) =>
        raw == NoHardwareBackend ? null : (HardwareDecodeBackendKind)raw;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The graph can hold {Frames} hardware frames, and the {Backend} pool was opened "
            + "for {Budget}. The decoder will wait at {Budget}; open it with "
            + "VideoDecoderOptions.HeldHardwareFrames = {Frames} to size the pool for the graph."
    )]
    private static partial void LogBudgetOverPool(ILogger logger, int frames, string backend, int budget);

    // Times the decoder waited at its pool budget before decoding (#383), counted as each wait
    // starts.
    private long _poolBudgetWaits;
    private int _poolWatchdogSuspended;
    private int _poolWatchdogEpoch;

    /// <summary>
    /// Set while playback is paused. Holders then keep their frames on purpose, and a decoder
    /// parked at its pool budget is the intended state, so the watchdog does not report it.
    /// </summary>
    internal bool PoolWatchdogSuspended
    {
        get => Volatile.Read(ref _poolWatchdogSuspended) != 0;
        set
        {
            if (Interlocked.Exchange(ref _poolWatchdogSuspended, value ? 1 : 0) != (value ? 1 : 0))
                Interlocked.Increment(ref _poolWatchdogEpoch);
        }
    }

    void IPoolWaiter.OnPoolWait() => Interlocked.Increment(ref _poolBudgetWaits);

    bool IPoolWaiter.PoolWatchdogSuspended => PoolWatchdogSuspended;

    int IPoolWaiter.PoolWatchdogEpoch => Volatile.Read(ref _poolWatchdogEpoch);

    /// <summary>
    /// The clock the pool guard's watchdog runs on. A test injects a fake to make the report
    /// deterministic.
    /// </summary>
    internal TimeProvider PoolWatchdogClock { get; set; } = TimeProvider.System;

    /// <summary>
    /// How long the decoder waits at its pool budget with no release before it reports a
    /// probable deadlock. It keeps waiting afterwards.
    /// </summary>
    internal TimeSpan PoolWatchdogInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Where the storage of the CPU frames this decoder builds comes from. Null, the default, is
    /// <see cref="ArrayPool{T}.Shared"/>. A test hands out storage that already holds a known
    /// pattern, so a pixel the conversion leaves unwritten shows up (#724).
    /// </summary>
    internal ArrayPool<byte>? FrameStoragePool { get; set; }

    /// <summary>
    /// The timeline this decoder stamps on every frame it makes (ADR-0084, decision 2).
    /// <see cref="TimelineId.None"/> until whoever runs the decoder sets one.
    /// </summary>
    /// <remarks>
    /// Set only between runs: once the previous run's tasks have stopped and
    /// <see cref="ISeekResettable.ResetForSeek"/> has dropped every packet read before the break
    /// and flushed the codec, and before the next run starts. Nothing from before the break is
    /// then left to decode under the new id. Starting the run's task publishes the value to the
    /// thread that decodes.
    /// </remarks>
    internal TimelineId Timeline { get; set; }

    /// <summary>
    /// Where the run about to start begins. Until a frame at or past it is decoded, the packets
    /// before it are decoded without their non-reference frames (#784, <see cref="PrerollDiscard"/>).
    /// </summary>
    /// <remarks>
    /// Set between runs, as <see cref="Timeline"/> is. Zero or less is a run with no start to reach.
    /// </remarks>
    internal TimeSpan PrerollFloor
    {
        set
        {
            lock (_codecSync)
            {
                _prerollFloor = PrerollDiscard.Arm(value);
                _prerollStartedAt = 0;
            }
        }
    }

    // #784: the run's start while no frame at or past it has been decoded, and the level the
    // decoder was given, which the preroll adds to and never lowers. Under _codecSync.
    private TimeSpan? _prerollFloor;
    private DecodeDiscardLevel _discardLevel;

    // #784: warm-up timing. Touched only by the single decode worker, under _codecSync.
    private long _firstSendEndedAt;
    private bool _firstFrameReceived;
    private long _prerollStartedAt;

    // ADR-0038: when true, hwaccel-active decoders yield GpuVideoFrame
    // (cloned AVFrame*) instead of doing the internal readback path.
    // Stored as int + Volatile so the decode worker reads a consistent
    // value if a producer toggles it from another thread.
    private int _yieldHardwareFrames;

    /// <summary>
    /// When <see langword="true"/> and this decoder is bound to a hardware
    /// accelerator (ADR-0033), <see cref="DecodeAsync"/> yields
    /// <see cref="GpuVideoFrame"/> instances that wrap the GPU-resident
    /// <c>AVFrame</c>; the consumer is responsible for either reading them
    /// back to CPU via <c>FrameFlow.Video</c>'s <c>VideoOperators.ToCpu(id)</c>
    /// or routing them to a GPU-aware sink (ADR-0038 Phase B). When
    /// <see langword="false"/> (the default), the decoder performs an
    /// internal <c>av_hwframe_transfer_data + sws_scale</c> readback and
    /// yields <see cref="CpuVideoFrame"/> as before — the pre-ADR-0038
    /// behavior. Software decoders ignore this flag and always yield CPU
    /// frames.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Safe to toggle at any time; the next call to
    /// <see cref="DecodeAsync"/> observes the new value. Existing in-flight
    /// frames are not retroactively converted.
    /// </para>
    /// <para>
    /// Set it to read back only the frames a caller selects: each yielded frame stays on the GPU
    /// until <see cref="GpuVideoFrame.ReadbackToCpuBgra32"/> is called on it, and disposing it
    /// costs no transfer. <see cref="GpuVideoFrame"/> has an example. Either way a hardware frame
    /// converts to the same pixels as a software decode of the same stream (#792).
    /// </para>
    /// </remarks>
    public bool YieldHardwareFrames
    {
        get => Volatile.Read(ref _yieldHardwareFrames) != 0;
        set => Volatile.Write(ref _yieldHardwareFrames, value ? 1 : 0);
    }

    /// <summary>
    /// Full-queue send policy (ADR-0060). When <see langword="false"/> (the
    /// default) a packet send that finds the bounded queue full <b>blocks</b>,
    /// pacing the single demux pump to the video consumer's rate — the correct
    /// backpressure when video is the sole consumed stream. When
    /// <see langword="true"/> the send instead <b>drops the packet</b>
    /// (drop-newest); that policy is only safe when an audio stream shares the
    /// pump, where blocking on a slow video chain would wedge the pump and
    /// starve audio. Defaulting to drop-newest let an <i>unthrottled</i> pump
    /// (e.g. after the audio stream was discarded for having no consumer,
    /// ADR-0059) read the whole file at IO speed and shed most of the video,
    /// starving playback after roughly one queue's worth of frames.
    /// </summary>
    public bool DropNewestWhenQueueFull
    {
        get => Volatile.Read(ref _dropNewestWhenQueueFull) != 0;
        set => Volatile.Write(ref _dropNewestWhenQueueFull, value ? 1 : 0);
    }

    private int _dropNewestWhenQueueFull;

    // ADR-0034: diagnostics counters. Single-writer (decode worker) so
    // Interlocked is sufficient for cross-thread snapshot reads.
    private long _framesDecoded;

    // Lateness recovery (the lateness-driven-decode-skip ADR). Both are set by the
    // playback layer, which owns the policy; the decoder only obeys.
    private int _readbackEveryN = 1;
    private long _receivedSinceRun;
    private long _decodeErrors;

    // Fires when the decode worker emits its first frame. Used by the
    // playback session's InitialBuffering warmup so hardware-decoder
    // cold-start latency is absorbed while the user still sees Loading,
    // not after audio has already begun playing. RunContinuationsAsynchronously
    // prevents the decode worker from inheriting the awaiter's continuation
    // on the hot path. Faulted in DisposeAsync so awaiters don't hang if
    // the decoder is torn down before producing a frame.
    private readonly TaskCompletionSource _firstFrameDecodedTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Packets that SendPacketAsync dropped (drop-newest) because the
    // bounded queue was full and blocking would have wedged the
    // shared demux pump. Healthy pipelines stay at zero; non-zero
    // means the video chain fell behind by more than the queue's
    // headroom (~17 s at 30 fps with cap=512).
    private long _packetsDroppedForBackpressure;

    // Packets shed because an earlier drop already broke the reference chain and
    // no keyframe has arrived since (#134). These are not the pipeline falling
    // behind — they are the cost of not handing the decoder frames it cannot
    // reconstruct. Counted apart from the backpressure drops so the two causes
    // stay distinguishable in diagnostics: the first number says how far behind
    // the video chain is, the second how much picture that cost.
    private long _packetsDroppedToGopResync;

    // GOP resync gate (#134). 0 = chain intact, 1 = awaiting a keyframe. Read on every
    // packet and written only at the boundaries, so it is a volatile int rather than
    // something taken under _shedGate; SendPacketAsync has a single caller (the demux
    // pump) and a torn read is not possible on an int regardless.
    private int _awaitingKeyframe;

    // Rate reporting for the drop path (#143). Guarded by _shedGate: SendPacketAsync is called
    // only from the single demux pump today, but the lock is taken solely on a drop, so it
    // costs nothing on a healthy pipeline and does not rely on that staying true.
    private readonly object _shedGate = new();
    private ShedWindow _shedWindow = ShedWindow.None;

    /// <summary>Stream time base numerator, used for PTS normalisation.</summary>
    private readonly int _timeBaseNum;

    /// <summary>Stream time base denominator, used for PTS normalisation.</summary>
    private readonly int _timeBaseDen;

    /// <summary>Width reported by the stream codec parameters (used for sws context sizing).</summary>
    private readonly int _width;

    /// <summary>Height reported by the stream codec parameters (used for sws context sizing).</summary>
    private readonly int _height;

    // Tracks the source geometry and input that the current swscale context was created for.
    // Some streams can change pixel format, range or dimensions mid-stream; reusing a stale
    // SwsContext across incompatible frames is unsafe.
    private int _swsSrcWidth = -1;
    private int _swsSrcHeight = -1;
    private BgraConversionInput _swsInput;

    // Depth of the bounded packet queue, configured at construction via
    // VideoDecoderOptions.PacketQueueCapacity (default 512). For video one demuxed
    // packet is one coded frame, so this is also a read-ahead bound in *frames*:
    // 512 ≈ 512 frames ≈ ~20 s at 25 fps. The audio/drop-newest path keeps the
    // larger value (a small queue trips drop-newest mid-GOP on seek — see
    // SendPacketAsync + ResetPacketQueue); the no-audio/block path can run a smaller
    // queue safely because a full-queue send blocks rather than dropping.
    private readonly int _packetQueueCapacity;

    // Packet queue for the session-driven decode path (fed by DecodingPipeline).
    // Created in the constructor and recreated by ResetPacketQueue via
    // CreatePacketQueue so the depth always reflects the configured capacity
    // (mirrors AudioDecoder).
    private Channel<(nint packetPtr, bool isFlush)> _packetQueue;

    // ADR-0055: the input packet currently held by the decode driver. Set when an input is
    // pulled, freed once the codec accepts it (SendCurrentInput), and retained across a
    // send-EAGAIN so the driver re-sends it. A packet still held when the worker is
    // cancelled stays here and is re-fed on the next DecodeAsync — pause must not drop it.
    private nint _pendingRetryPacketPtr;

    // ADR-0055: set true once the input queue is exhausted or a flush sentinel is read, so
    // SendCurrentInput sends a null flush packet. Cleared at the start of each DecodeAsync.
    private bool _inFlushMode;

    // The raw return of the last avcodec_send_packet or avcodec_receive_frame, which the
    // DecodeDriver reads to name the FFmpeg error behind a fault (#755).
    private int _lastReturnCode;

    // ADR-0055: the managed frame built under _codecSync by ReceiveFrame and handed to the
    // immediately-following BuildFrame. Touched only by the single decode worker.
    private IVideoFrame? _builtFrame;

    private readonly object _codecSync = new();
    private bool _disposed;

    /// <summary>
    /// Initialises a <see cref="VideoDecoder"/> for the given open codec context.
    /// </summary>
    /// <param name="codecCtx">
    /// An open <see cref="CodecContextHandle"/>. Ownership transfers to this decoder.
    /// </param>
    /// <param name="frame">
    /// A pre-allocated <see cref="FrameHandle"/> used as the decode target.
    /// Ownership transfers to this decoder.
    /// </param>
    /// <param name="packet">
    /// A pre-allocated <see cref="PacketHandle"/> used for packet submission.
    /// Ownership transfers to this decoder.
    /// </param>
    /// <param name="width">Frame width in pixels.</param>
    /// <param name="height">Frame height in pixels.</param>
    /// <param name="timeBaseNum">Numerator of the stream time base.</param>
    /// <param name="timeBaseDen">Denominator of the stream time base.</param>
    /// <param name="packetQueueCapacity">
    /// Depth of the bounded packet queue (see
    /// <see cref="VideoDecoderOptions.PacketQueueCapacity"/>). Defaults to 512. Must be at least 1.
    /// </param>
    /// <param name="logger">Optional logger for diagnostics (ADR-0010).</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="packetQueueCapacity"/> is less than 1.
    /// </exception>
    internal VideoDecoder(
        CodecContextHandle codecCtx,
        FrameHandle frame,
        PacketHandle packet,
        int width,
        int height,
        int timeBaseNum,
        int timeBaseDen,
        int packetQueueCapacity = 512,
        ILogger? logger = null
    )
    {
        if (packetQueueCapacity < 1)
            throw new ArgumentOutOfRangeException(
                nameof(packetQueueCapacity),
                packetQueueCapacity,
                $"{nameof(VideoDecoderOptions.PacketQueueCapacity)} must be at least 1."
            );

        _codecCtx = codecCtx;
        _frame = frame;
        _packet = packet;
        _width = width;
        _height = height;
        _timeBaseNum = timeBaseNum;
        _timeBaseDen = timeBaseDen;
        _logger = logger ?? NullLogger.Instance;

        _packetQueueCapacity = packetQueueCapacity;
        _packetQueue = CreatePacketQueue();
    }

    /// <summary>
    /// Creates and opens a <see cref="VideoDecoder"/> for the video stream at
    /// <paramref name="streamIndex"/> inside <paramref name="formatContextPtr"/>.
    /// </summary>
    /// <param name="formatContextPtr">
    /// A live <c>AVFormatContext*</c> pointer (not transferred; the caller retains ownership).
    /// </param>
    /// <param name="streamIndex">
    /// Index of the video stream to decode. Must be a valid stream index.
    /// </param>
    /// <param name="videoOptions">
    /// Optional decoder configuration (e.g.
    /// <see cref="VideoDecoderOptions.PacketQueueCapacity"/>). When null the defaults
    /// from <see cref="VideoDecoderOptions"/> are used.
    /// </param>
    /// <param name="logger">Optional logger; silent when null.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown if the codec cannot be found, the context cannot be allocated, or
    /// <c>avcodec_open2</c> fails.
    /// </exception>
    public static VideoDecoder Open(
        nint formatContextPtr,
        int streamIndex,
        VideoDecoderOptions? videoOptions = null,
        ILogger? logger = null
    ) =>
        Open(
            formatContextPtr,
            streamIndex,
            options: null,
            capabilities: null,
            videoOptions: videoOptions,
            logger: logger
        );

    /// <inheritdoc/>
    /// <remarks>
    /// ADR-0055: the send/receive sequencing now lives in the shared, FFmpeg-free
    /// <see cref="DecodeProtocol"/> Mealy core, cranked by <see cref="DecodeDriver"/>. This
    /// decoder supplies the effects (queue read, locked send/receive, hardware-or-CPU frame
    /// build) through <see cref="IDecodeCodec{T}"/>. Cancellation is propagated cleanly per
    /// ADR-0013, and a packet held un-accepted when the worker is cancelled stays in
    /// <see cref="_pendingRetryPacketPtr"/> and is re-fed on the next call — pause must not
    /// drop a packet, the same guarantee the previous hand-rolled loop gave.
    /// </remarks>
    public async IAsyncEnumerable<IVideoFrame> DecodeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        ThrowIfDisposed();

        // Clear the flush latch so a re-enumeration (pause/resume) starts a fresh session.
        _inFlushMode = false;

        await foreach (
            var frame in DecodeDriver
                .RunAsync<IVideoFrame>(this, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            yield return frame;
        }
    }

    // ── IDecodeCodec<IVideoFrame> — the effect surface DecodeDriver cranks (ADR-0055) ──

    /// <summary>
    /// Reads the next input from the packet queue. A packet retained from a cancelled
    /// session (in <see cref="_pendingRetryPacketPtr"/>) is re-fed first. Returns
    /// <see langword="false"/> on a flush sentinel or once the queue completes, putting the
    /// decoder into flush mode so <c>SendCurrentInput</c> sends a null packet.
    /// </summary>
    async ValueTask<bool> IDecodeCodec<IVideoFrame>.TryBeginNextInputAsync(
        CancellationToken cancellationToken
    )
    {
        bool pending;
        lock (_codecSync)
        {
            if (_disposed)
                return false;
            // A packet held un-accepted from a prior (cancelled) session is the next input.
            pending = _pendingRetryPacketPtr != nint.Zero;
        }

        if (pending)
        {
            await WaitForPoolRoomAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        while (await WaitForInputAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_packetQueue.Reader.TryRead(out var item))
            {
                if (item.isFlush)
                {
                    _inFlushMode = true;
                    return false;
                }

                lock (_codecSync)
                {
                    _pendingRetryPacketPtr = item.packetPtr;
                }

                // Held as the pending packet first, so a cancelled wait keeps it for the next
                // session rather than dropping it.
                await WaitForPoolRoomAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
        }

        // Queue completed without an explicit flush sentinel — flush and drain to EOF.
        _inFlushMode = true;
        return false;
    }

    private ValueTask<bool> WaitForInputAsync(CancellationToken cancellationToken)
    {
        var ready = _packetQueue.Reader.WaitToReadAsync(cancellationToken);
        return ready.IsCompleted || InputWaiting is not { } tell ? ready : TellAsync(ready, tell);

        static async ValueTask<bool> TellAsync(ValueTask<bool> ready, Action<bool> tell)
        {
            tell(true);
            try
            {
                return await ready.ConfigureAwait(false);
            }
            finally
            {
                tell(false);
            }
        }
    }

    /// <summary>
    /// Called on the decode loop with true as it begins to wait on its empty packet queue, and with false
    /// once that wait has ended, before it reads the packet. The loop has passed on every frame that the
    /// packets it read could give by then. Set between runs.
    /// </summary>
    internal Action<bool>? InputWaiting { get; set; }

    /// <summary>
    /// Sends the held input (or a null flush packet) under <see cref="_codecSync"/>. The
    /// packet is freed once the decoder accepts it; on <see cref="CodecReturn.Again"/> it is
    /// retained in <see cref="_pendingRetryPacketPtr"/> so the driver re-sends it and a
    /// cancellation preserves it for the next session.
    /// </summary>
    CodecReturn IDecodeCodec<IVideoFrame>.SendCurrentInput()
    {
        lock (_codecSync)
        {
            if (_disposed)
                return CodecReturn.EndOfStream;

            nint pktArg = _inFlushMode ? nint.Zero : _pendingRetryPacketPtr;
            var acceptedDiscard = pktArg != nint.Zero ? ApplyPrerollDiscard(pktArg) : (AVDiscard?)null;

            bool firstSend = _firstSendEndedAt == 0 && pktArg != nint.Zero;
            long sendStartedAt = firstSend ? Stopwatch.GetTimestamp() : 0;
            _lastReturnCode = FFAvCodec.avcodec_send_packet(_codecCtx.DangerousGetHandle(), pktArg);
            if (firstSend)
            {
                DecoderWarmupMetrics.Record(DecoderWarmupMetrics.FirstPacket, sendStartedAt);
                _firstSendEndedAt = Stopwatch.GetTimestamp();
            }
            CodecReturn result = DecodeDriver.Classify(_lastReturnCode);
            if (result == CodecReturn.Again && acceptedDiscard is { } accepted)
                RestoreDiscard(accepted);

            // A hardware decoder can bind and then refuse the stream at its first packet (a
            // progressive JPEG on the CUDA MJPEG decoder, #572). Under Auto the same packet goes
            // to the software decoder. FirstPacketFallback says when: not after the hardware
            // decoder has accepted a packet, because a later fault is mid-stream and a new decoder
            // has lost the references.
            switch (
                FirstPacketFallback.After(_inFlushMode, _softwareFallbackCtx is not null, result)
            )
            {
                case FirstPacketAction.ReopenOnSoftware:
                    if (TryFallBackToSoftware())
                    {
                        _lastReturnCode = FFAvCodec.avcodec_send_packet(
                            _codecCtx.DangerousGetHandle(),
                            pktArg
                        );
                        result = DecodeDriver.Classify(_lastReturnCode);
                    }
                    break;

                case FirstPacketAction.ReleaseFallback:
                    _softwareFallbackCtx?.Dispose();
                    _softwareFallbackCtx = null;
                    break;
            }

            if (
                !_inFlushMode
                && _pendingRetryPacketPtr != nint.Zero
                && result != CodecReturn.Again
            )
            {
                var ptr = _pendingRetryPacketPtr;
                FFAvCodec.av_packet_free(ref ptr);
                _pendingRetryPacketPtr = nint.Zero;
            }

            return result;
        }
    }

    /// <summary>
    /// Receives one frame and, on success, builds the managed frame and recycles the native
    /// frame — all under <see cref="_codecSync"/> so a concurrent <see cref="Flush"/> cannot
    /// unref the shared <c>AVFrame</c> mid-build. The ADR-0033/0038 GPU and CPU build paths
    /// are preserved; the built frame is stashed for <c>BuildFrame</c>.
    /// </summary>
    CodecReturn IDecodeCodec<IVideoFrame>.ReceiveFrame()
    {
        lock (_codecSync)
        {
            if (_disposed)
                return CodecReturn.EndOfStream;

            nint ctxPtr = _codecCtx.DangerousGetHandle();
            nint framePtr = _frame.DangerousGetHandle();
            int receiveRet = FFAvCodec.avcodec_receive_frame(ctxPtr, framePtr);
            _lastReturnCode = receiveRet;

            if (receiveRet >= 0)
            {
                var onHardware = HwAccelEngagement.IsHardwareFrame(
                    new AvFrameAccessor(framePtr).Format,
                    _hwPixelFormat
                );

                // Whether the bound backend is decoding is answered by the frames it
                // does or does not produce. avcodec_open2 succeeding only proves the
                // device opened; FFmpeg decides per stream in get_format, which runs
                // here. Tracked before the frame is built, because BuildGpuFrame stamps
                // HardwareBackend onto the frame.
                TrackHardwareEngagement(onHardware, framePtr);
                TrackPool(onHardware, framePtr);
                TrackWarmup(new AvFrameAccessor(framePtr).ComputePresentationTime(_timeBaseNum, _timeBaseDen));

                // Lateness recovery, cheapest rung. Skipping the copy costs a picture and
                // nothing else: the frame was decoded, so the codec's reference state is
                // untouched and no later frame is harmed. Counted on received frames,
                // which avcodec_receive_frame hands back in presentation order, so the
                // kept frames are evenly spaced in time and not merely in arrival.
                var everyN = Volatile.Read(ref _readbackEveryN);
                if (everyN > 1 && (++_receivedSinceRun % everyN) != 0)
                {
                    _builtFrame = null;
                    FFAvUtil.av_frame_unref(framePtr);
                    return CodecReturn.Ok;
                }

                // ADR-0038: yield a GpuVideoFrame when hardware-active and the frame is in
                // the hardware pixel format; otherwise the CPU readback path.
                if (YieldHardwareFrames && onHardware)
                {
                    _builtFrame = BuildGpuFrame(framePtr);
                }
                else
                {
                    _builtFrame = BuildManagedFrame(framePtr);
                }

                // Recycle the per-call AVFrame now that the managed wrapper holds its own
                // reference (av_frame_clone for GPU, plane copy for CPU).
                FFAvUtil.av_frame_unref(framePtr);
                return CodecReturn.Ok;
            }

            return DecodeDriver.Classify(receiveRet);
        }
    }

    /// <inheritdoc/>
    int IDecodeCodec<IVideoFrame>.LastReturnCode => _lastReturnCode;

    /// <summary>
    /// Reads the hardware device's removed reason after a fault, and reports it to the shared
    /// device the decoder borrowed, which raises its event the first time it is a loss (#759).
    /// </summary>
    int IDecodeCodec<IVideoFrame>.ProbeDeviceRemoved()
    {
        lock (_codecSync)
        {
            if (_disposed || BoundBackend is not { } backend)
                return 0;

            int reason = DeviceRemovedReason.Query(_hwDeviceCtxRef, backend);
            _hwDeviceOwner?.ReportRemovedReason(reason);
            return reason;
        }
    }

    /// <summary>
    /// Tracks <see cref="HardwareBackend"/> against each decoded frame, so it names the
    /// backend that produced the frame rather than the one <c>Open</c> bound.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every frame, not just the first. FFmpeg calls <c>get_format</c> again when a
    /// stream changes coded format or dimensions and can choose differently, so a value
    /// fixed on the first frame goes stale in both directions.
    /// </para>
    /// <para>
    /// It does not flap in practice: the decision is derived from the frame's pixel
    /// format, which is constant within one negotiation. It changes when the answer
    /// changed.
    /// </para>
    /// </remarks>
    private void TrackHardwareEngagement(bool onHardware, nint framePtr)
    {
        // Software-only decoder: nothing was bound, so there is nothing to track.
        if (_boundBackend == NoHardwareBackend)
            return;

        var next = onHardware ? _boundBackend : NoHardwareBackend;
        if (_hardwareBackend == next)
            return;

        var backend = ((HardwareDecodeBackendKind)_boundBackend).ToString();
        if (onHardware)
            LogHwEngaged(_logger, backend, _hwPixelFormat);
        else
            LogHwDisengaged(
                _logger,
                backend,
                new AvFrameAccessor(framePtr).Format,
                _hwPixelFormat
            );

        _hardwareBackend = next;
    }

    /// <summary>
    /// Spends the preroll floor on the first frame at or past it (#784), and times the decoder's
    /// first frame and the run's preroll. A frame whose time is not known leaves the floor armed:
    /// nothing says the run's start has been reached.
    /// </summary>
    private void TrackWarmup(TimeSpan? frameTime)
    {
        if (!_firstFrameReceived)
        {
            _firstFrameReceived = true;
            if (_firstSendEndedAt != 0)
                DecoderWarmupMetrics.Record(DecoderWarmupMetrics.FirstFrame, _firstSendEndedAt);
        }

        if (_prerollFloor is null)
            return;

        if (_prerollStartedAt == 0)
            _prerollStartedAt = Stopwatch.GetTimestamp();

        if (frameTime is not { } time)
            return;

        _prerollFloor = PrerollDiscard.After(_prerollFloor, time);
        if (_prerollFloor is null)
            DecoderWarmupMetrics.Record(DecoderWarmupMetrics.Preroll, _prerollStartedAt);
    }

    /// <summary>
    /// Waits, before a packet is decoded, while the current pool has handed out its budget
    /// (ADR-0081 decision 5). Decoding into an exhausted pool fails the call and faults the
    /// decoder (#370), so the pool paces the decoder instead. A flush never reaches here:
    /// draining allocates nothing.
    /// </summary>
    private async ValueTask WaitForPoolRoomAsync(CancellationToken cancellationToken)
    {
        if (_pool is not { } pool)
            return;

        await pool
            .WaitForRoomAsync(PoolWatchdogClock, PoolWatchdogInterval, this, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Follows the pool the decoded frame came from. The pool is created in <c>get_format</c>,
    /// so the first hardware frame is the earliest point it is known; a renegotiation can
    /// replace it with another, or with software decode, which has none.
    /// </summary>
    private void TrackPool(bool onHardware, nint framePtr)
    {
        var accessor = new AvFrameAccessor(framePtr);
        nint framesContext = onHardware ? accessor.GetHwFramesContextPointer() : nint.Zero;
        if (framesContext == (_pool?.FramesContext ?? nint.Zero))
            return;

        var backend = (HardwareDecodeBackendKind)_boundBackend;
        SetPool(
            framesContext == nint.Zero
                ? null
                : new DecodePoolGeneration(
                    framesContext,
                    accessor.GetHwFramesPoolSize(),
                    DecodePoolGuard.BudgetFor(backend, _extraHwFrames, Volatile.Read(ref _graphBudgetFrames)),
                    _logger,
                    backend.ToString()
                )
        );
    }

    /// <summary>
    /// Lets go of the current pool and adopts <paramref name="pool"/>. A released pool stays in
    /// the capacity until the frames built from it are released too.
    /// </summary>
    private void SetPool(DecodePoolGeneration? pool)
    {
        _pool?.Release();
        _pool = pool;
        Volatile.Write(ref _hwPoolSize, pool?.Size ?? 0);
    }

    /// <summary>
    /// Returns the frame stashed by the preceding <c>ReceiveFrame</c> (may be
    /// <see langword="null"/> when conversion produced nothing), updating the frames-decoded
    /// counter and first-frame signal. No lock needed: the stash is only touched by the
    /// single decode worker between a receive and this call.
    /// </summary>
    IVideoFrame? IDecodeCodec<IVideoFrame>.BuildFrame()
    {
        var frame = _builtFrame;
        _builtFrame = null;

        if (frame is not null)
        {
            if (Interlocked.Increment(ref _framesDecoded) == 1)
                _firstFrameDecodedTcs.TrySetResult();
            LogVideoFrameDecoded(_logger, frame.Width, frame.Height, frame.Pts.TotalMilliseconds);
        }

        return frame;
    }

    /// <summary>
    /// Queues a raw video packet for decoding. Never blocks the caller.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Drop-newest semantics.</b> The packet queue is bounded; when
    /// full, this method frees the NEW packet (drop-newest) and
    /// returns immediately, instead of awaiting space. The demux pump
    /// MUST not block on video send because the pump is single-
    /// threaded across both streams — a blocked video send starves the
    /// audio decoder, drains the audio sink, freezes the master clock,
    /// freezes <c>FrameFlow.Playback.PaceUntil</c>, and
    /// permanently stalls the video chain (self-reinforcing deadlock
    /// that only a manual seek can recover from). This is the
    /// "AvaloniaPlayer freezes video on seek; audio continues several
    /// seconds, then cuts" symptom from docs/DEFERRED_WORK.md.
    /// </para>
    /// <para>
    /// <b>Why drop-newest, not drop-oldest.</b> Drop-oldest would
    /// evict whatever's at the front of the queue — typically a
    /// keyframe right after a seek. Losing the keyframe corrupts the
    /// rest of the GOP and produces visibly garbled frames until the
    /// next IDR. Drop-newest preserves the queued prefix (decoder sees
    /// a complete keyframe + immediate P-frames + tail-truncated GOP),
    /// so the visible artifact is "video stops on the last good frame
    /// for a beat" rather than "video shows corrupt frames." Audio is
    /// unaffected either way. The drop count surfaces in
    /// <see cref="GetDiagnostics"/> so the operator can observe the
    /// shedding without log noise.
    /// </para>
    /// <para>
    /// <b>Why the truncation has to reach the next keyframe (#134).</b> Dropping
    /// the newest packet truncates the tail of a GOP only if nothing after it is
    /// admitted. It is not: the queue drains, the send resumes mid-GOP, and the
    /// decoder is handed P- and B-frames that predict from packets it never
    /// received. FFmpeg reconstructs them anyway and reports no error, so
    /// <c>DecodeErrors</c> stays at zero while the picture fills with
    /// macroblock-aligned garbage. <see cref="GopShedGate"/> closes that: the
    /// first shed arms a gate that sheds every following packet until a keyframe,
    /// which is the only point a decoder can resume from nothing. Load shedding
    /// that keeps frames belongs to <see cref="DecodeDiscardLevel"/>, which
    /// discards with knowledge of frame types and cannot break a chain.
    /// </para>
    /// <para>
    /// <b>When healthy pipelines hit this path.</b> They don't, in
    /// practice. The 512-slot queue holds ~17 s of footage at 30 fps;
    /// typical seek transients clear in under a second. Sustained
    /// drops correlate with a real video-chain regression (slow
    /// downstream consumer, GPU contention, etc.) — investigate the
    /// chain when the count climbs, not this method.
    /// </para>
    /// </remarks>
    public ValueTask SendPacketAsync(nint packetPtr, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled(cancellationToken);

        // #134: a shed packet breaks the reference chain. Everything from there to the next
        // keyframe predicts from data the decoder never received, and FFmpeg will decode it
        // anyway without erroring. Hold the gate shut and shed the rest of the GOP instead.
        var (nextShedState, admission) = GopShedGate.Offer(
            ReadGopShedState(),
            IsKeyframePacket(packetPtr)
        );
        if (admission == PacketAdmission.Shed)
        {
            var unusable = packetPtr;
            FFAvCodec.av_packet_free(ref unusable);
            ReportShedRate(toGopResync: true);
            return ValueTask.CompletedTask;
        }

        WriteGopShedState(nextShedState);

        // Fast path: queue has room.
        if (_packetQueue.Writer.TryWrite((packetPtr, isFlush: false)))
            return ValueTask.CompletedTask;

        // Queue full (ADR-0060).
        if (!DropNewestWhenQueueFull)
        {
            // Default / no audio sharing the pump: BLOCK so the single demux
            // pump is paced to the video consumer's rate. Without this, a pump
            // that nothing else throttles (e.g. the audio stream was discarded
            // for having no consumer, ADR-0059) reads the whole file at IO
            // speed and the drop path below sheds most of the video — starving
            // playback after roughly one queue's worth of frames. On
            // cancellation the caller (DecodingPipeline) retains the packet for
            // re-feed, so ownership stays consistent with the fast path.
            return _packetQueue.Writer.WriteAsync((packetPtr, isFlush: false), cancellationToken);
        }

        // Drop-newest: an audio stream shares this pump, so the video send must
        // never wedge it (that would starve audio + freeze the clock). Free the
        // new packet so we don't leak, and arm the gate so nothing is fed to the
        // decoder until a keyframe restores a chain it can actually reconstruct
        // from (#134).
        var ptr = packetPtr;
        FFAvCodec.av_packet_free(ref ptr);
        WriteGopShedState(GopShedGate.AfterShed(nextShedState));
        ReportShedRate(toGopResync: false);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Reads <c>AV_PKT_FLAG_KEY</c> off a native packet. The pointer does not escape and
    /// nothing is retained, so this stays inside the ADR-0005 interop boundary.
    /// </summary>
    internal static unsafe bool IsKeyframePacket(nint packetPtr) =>
        packetPtr != nint.Zero
        && (Unsafe.AsRef<AVPacket>((void*)packetPtr).flags & FFmpegConstants.PktFlagKey) != 0;

    private GopShedState ReadGopShedState() =>
        new(AwaitingKeyframe: Volatile.Read(ref _awaitingKeyframe) != 0);

    private void WriteGopShedState(GopShedState state) =>
        Volatile.Write(ref _awaitingKeyframe, state.AwaitingKeyframe ? 1 : 0);

    /// <summary>
    /// Copy one received frame in N to host memory; skip the rest. 1 copies every
    /// frame, which is the normal state.
    /// </summary>
    /// <remarks>
    /// Only the copy is skipped — every frame is still decoded — so this costs
    /// picture and never correctness. On the hardware path it is the expensive
    /// half: a skipped frame does not pay the GPU-to-CPU transfer, which at
    /// 2160p60 is 12.44 MB a frame.
    /// </remarks>
    public int ReadbackEveryN
    {
        get => Volatile.Read(ref _readbackEveryN);
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            Volatile.Write(ref _readbackEveryN, value);
        }
    }

    /// <summary>
    /// How much of the decode to skip. Applied to the codec context immediately.
    /// </summary>
    /// <remarks>
    /// Synchronous, and safe because it takes the lock the decode calls already
    /// hold. <c>AVCodecContext</c> is not a thread-safe control surface, but
    /// <c>_codecSync</c> already serialises <c>avcodec_send_packet</c>,
    /// <c>avcodec_receive_frame</c> and <c>Flush</c> against each other, so a
    /// write under it lands while no decode call is inside the context.
    /// </remarks>
    public void SetDiscardLevel(DecodeDiscardLevel level)
    {
        var discard = ToAvDiscard(level);

        lock (_codecSync)
        {
            if (_disposed)
                return;
            _discardLevel = level;
            unsafe
            {
                ref AVCodecContext ctx = ref Unsafe.AsRef<AVCodecContext>(
                    (void*)_codecCtx.DangerousGetHandle()
                );
                ctx.skip_frame = discard;
            }
        }
    }

    private static AVDiscard ToAvDiscard(DecodeDiscardLevel level) =>
        level switch
        {
            DecodeDiscardLevel.None => AVDiscard.AVDISCARD_NONE,
            DecodeDiscardLevel.NonReference => AVDiscard.AVDISCARD_NONREF,
            DecodeDiscardLevel.Bidirectional => AVDiscard.AVDISCARD_BIDIR,
            DecodeDiscardLevel.KeyframesOnly => AVDiscard.AVDISCARD_NONKEY,
            _ => throw new ArgumentOutOfRangeException(nameof(level), level, null),
        };

    /// <summary>
    /// Sets the codec's discard level for the packet about to be sent (#784), and returns the
    /// level it replaced. Under <see cref="_codecSync"/>, so it lands while no decode call is
    /// inside the context.
    /// </summary>
    /// <remarks>
    /// <c>skip_frame</c> is context state, read when a packet is decoded rather than when it is
    /// sent. The decode driver drains every frame before it sends again, so a packet is decoded
    /// inside its own send. The exception is a send refused with <c>EAGAIN</c>: the drain that
    /// follows decodes the packet accepted before it, so the caller puts that packet's level back
    /// until the refused one is sent again.
    /// </remarks>
    private unsafe AVDiscard ApplyPrerollDiscard(nint packetPtr)
    {
        ref AVCodecContext ctx = ref Unsafe.AsRef<AVCodecContext>((void*)_codecCtx.DangerousGetHandle());
        long pts = new AvPacketAccessor(packetPtr).Pts;
        var level = PrerollDiscard.For(
            _discardLevel,
            _prerollFloor,
            ComputePresentationTime(pts),
            ctx.has_b_frames > 0
        );
        var previous = ctx.skip_frame;
        ctx.skip_frame = ToAvDiscard(level);
        return previous;
    }

    private unsafe void RestoreDiscard(AVDiscard discard) =>
        Unsafe.AsRef<AVCodecContext>((void*)_codecCtx.DangerousGetHandle()).skip_frame = discard;

    /// <summary>Signals end-of-stream to flush buffered frames.</summary>
    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _packetQueue.Writer.WriteAsync((nint.Zero, isFlush: true), cancellationToken);
    }

    /// <summary>Marks the packet queue as complete.</summary>
    public void CompletePacketQueue() => _packetQueue.Writer.TryComplete();

    /// <inheritdoc/>
    public VideoDecoderDiagnosticsSnapshot GetDiagnostics() =>
        new(
            FramesDecoded: Interlocked.Read(ref _framesDecoded),
            DecodeErrors: Interlocked.Read(ref _decodeErrors),
            HardwareBackend: HardwareBackend,
            PacketsDroppedForBackpressure: Interlocked.Read(ref _packetsDroppedForBackpressure),
            PacketsDroppedToGopResync: Interlocked.Read(ref _packetsDroppedToGopResync),
            HardwarePoolSize: Volatile.Read(ref _hwPoolSize),
            HardwareFramesOutstanding: _pool?.Outstanding ?? 0,
            HardwareFrameBudget: _pool?.Budget ?? 0,
            PoolBudgetWaits: Interlocked.Read(ref _poolBudgetWaits)
        )
        {
            DecodeThreads = Volatile.Read(ref _decodeThreads),
            ColorMatrix = _colorMatrix,
        };

    /// <summary>The threads an open context decodes on, as the diagnostics report them.</summary>
    private static unsafe int DecodeThreadsOf(CodecContextHandle codecCtx)
    {
        ref AVCodecContext ctx = ref Unsafe.AsRef<AVCodecContext>((void*)codecCtx.DangerousGetHandle());

        // A decoder that runs its own threads (libdav1d) takes the count while FFmpeg runs none.
        bool ownThreads =
            ctx.codec != null && (ctx.codec->capabilities & ffmpeg.AV_CODEC_CAP_OTHER_THREADS) != 0;
        return ctx.active_thread_type != 0 || ownThreads ? Math.Max(ctx.thread_count, 1) : 1;
    }

    /// <inheritdoc/>
    public Task FirstFrameDecoded => _firstFrameDecodedTcs.Task;

    /// <summary>
    /// Replaces the completed packet queue with a fresh one so that the decoder
    /// can accept new packets after a pause/resume cycle. Any unread packets in the
    /// old queue are drained and freed.
    /// </summary>
    /// <remarks>
    /// Draining discards content the decoder never saw, so a reset that freed anything
    /// leaves the packet stream awaiting a keyframe exactly as a shed does (#134). See the
    /// comment on the arming line for why this is a no-op on an ordinary seek.
    /// </remarks>
    public void ResetPacketQueue()
    {
        var discarded = false;

        // Drain and free any leftover packets from the old queue.
        while (_packetQueue.Reader.TryRead(out var item))
        {
            if (!item.isFlush && item.packetPtr != nint.Zero)
            {
                var ptr = item.packetPtr;
                FFAvCodec.av_packet_free(ref ptr);
                discarded = true;
            }
        }

        discarded |= FreePendingRetryPacket();

        // A reset that threw packets away is a shed by another name (#134); the gate owns
        // the rule and AfterReset's remarks carry the reasoning.
        WriteGopShedState(GopShedGate.AfterReset(ReadGopShedState(), discarded));

        // Recreate at the SAME configured depth (_packetQueueCapacity). Every seek and
        // every loop iteration calls this method, so the reset-path depth must match the
        // construction depth — that sync is load-bearing for the drop-newest (audio
        // present) path: 7af6a83 bumped the default from 64 to 512 because a 64-deep
        // queue fills during the post-seek GOP burst and trips drop-newest mid-GOP,
        // breaking P-frame reconstruction ("AvaloniaPlayer freezes video on seek; audio
        // continues several seconds, then cuts" + garbled frames on loop). The no-audio
        // block path can run a smaller depth safely because a full-queue send blocks
        // instead of dropping; SubstrateSession picks the depth per stream-set.
        _packetQueue = CreatePacketQueue();
    }

    /// <summary>
    /// Creates the bounded packet queue at the configured
    /// <see cref="VideoDecoderOptions.PacketQueueCapacity"/>. Used by the constructor and
    /// <see cref="ResetPacketQueue"/> so both paths share the same depth and channel options.
    /// </summary>
    /// <remarks>
    /// <c>FullMode = Wait</c>: a full-queue send either blocks (block mode, the no-audio
    /// default) or is intercepted by <see cref="SendPacketAsync"/>'s drop-newest fast-path
    /// before it would ever wait (drop mode, when audio shares the pump). See
    /// <see cref="DropNewestWhenQueueFull"/>.
    /// </remarks>
    private Channel<(nint packetPtr, bool isFlush)> CreatePacketQueue() =>
        Channel.CreateBounded<(nint, bool)>(
            new BoundedChannelOptions(_packetQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
            }
        );

    /// <summary>
    /// Flushes the codec's internal decode buffers after a seek so that stale
    /// state is discarded before new packets arrive.
    /// </summary>
    public void Flush()
    {
        ThrowIfDisposed();

        lock (_codecSync)
        {
            if (_disposed)
            {
                return;
            }

            nint codecPtr = _codecCtx.DangerousGetHandle();
            FFAvCodec.avcodec_flush_buffers(codecPtr);

            // Restart the readback cadence with the run. Carrying the count across a
            // seek would phase the kept frames against wherever the old run happened
            // to stop, which is arbitrary; the discard level is deliberately left
            // alone, because how late the pipeline is does not change at a seek.
            _receivedSinceRun = 0;

            // Defence-in-depth residual-frame drain: avcodec_flush_buffers is not guaranteed
            // to empty every decoder's output queue across every codec/version combination.
            // Pull any residual frames out explicitly so the post-flush decode loop never sees
            // a stale-PTS leftover. Shared with AudioDecoder.Flush via DecodeDriver — the two
            // copies that used to cite each other to stay in sync are now one function
            // (ADR-0055 §Context).
            nint framePtr = _frame.DangerousGetHandle();
            DecodeDriver.DrainResidualFrames(
                () => FFAvCodec.avcodec_receive_frame(codecPtr, framePtr),
                () => FFAvUtil.av_frame_unref(framePtr)
            );
        }
    }

    /// <summary>
    /// Frees the input packet the decode driver was still holding, if any. Returns whether
    /// there was one — a freed packet is content the decoder never got, which
    /// <see cref="ResetPacketQueue"/> treats the same way as a shed (#134).
    /// </summary>
    private bool FreePendingRetryPacket()
    {
        nint packetPtr;
        lock (_codecSync)
        {
            packetPtr = _pendingRetryPacketPtr;
            _pendingRetryPacketPtr = nint.Zero;
        }

        if (packetPtr == nint.Zero)
            return false;

        FFAvCodec.av_packet_free(ref packetPtr);
        return true;
    }

    /// <summary>
    /// Copies pixel data from the native <c>AVFrame</c> into a pooled managed buffer
    /// and returns a <see cref="CpuVideoFrame"/>.
    /// Returns <see langword="null"/> if the conversion context cannot be created.
    /// </summary>
    /// <remarks>
    /// When the decoder is bound to a hardware accelerator (ADR-0033) and the
    /// frame's pixel format matches the hardware format
    /// (e.g. <c>AV_PIX_FMT_CUDA</c>), this method first calls
    /// <c>av_hwframe_transfer_data</c> to copy the frame into a CPU-side
    /// <c>AVFrame</c>, then runs the existing sws_scale path on the CPU copy.
    /// </remarks>
    /// <summary>
    /// ADR-0038 GPU yield path: clones the hardware-resident
    /// <c>AVFrame*</c> via <c>av_frame_clone</c> and wraps it in a
    /// <see cref="GpuVideoFrame"/>. The decoder's per-call AVFrame is
    /// then unref'd by the caller; the clone holds an independent
    /// reference to the same device-side buffer (ref-counted by
    /// FFmpeg's <c>AVBufferRef</c>).
    /// </summary>
    private GpuVideoFrame? BuildGpuFrame(nint framePtr)
    {
        var accessor = new AvFrameAccessor(framePtr);
        var pts = accessor.ComputePresentationTime(_timeBaseNum, _timeBaseDen);

        // The frame reports what av_hwframe_transfer_data would produce on readback, which is
        // the pool's sw_format: NV12 for an 8-bit stream, P010 for a 10-bit one (#430).
        int softwareFormat = accessor.GetHwFramesSoftwareFormat();
        var format = GpuFrameFormat.From(softwareFormat);
        if (format is null && Interlocked.Exchange(ref _unmappedFormatReported, 1) == 0)
            LogUnmappedGpuFormat(_logger, softwareFormat);

        var managed = GpuVideoFrame.CloneFrom(
            sourceAvFrame: framePtr,
            width: accessor.Width,
            height: accessor.Height,
            softwareFormat: format ?? PixelFormat.Nv12,
            pts: pts,
            duration: accessor.ComputeDuration(_timeBaseNum, _timeBaseDen),
            backend: HardwareBackend ?? HardwareDecodeBackendKind.Other,
            pool: _pool,
            sampleAspectRatio: DisplayGeometry.Resolve(_containerSampleAspectRatio, accessor.SampleAspectRatio, _codecSampleAspectRatio),
            rotation: _rotation,
            timeline: Timeline,
            colorMatrix: _colorMatrix
        );

        if (managed is null)
        {
            Interlocked.Increment(ref _decodeErrors);
        }

        return managed;
    }

    private unsafe CpuVideoFrame? BuildManagedFrame(nint framePtr)
    {
        // If this decoder is running hwaccel and the incoming frame is in the
        // hardware pixel format, transfer to a CPU-side AVFrame first. The
        // downstream sws_scale path then operates on the CPU copy and is
        // identical to the pure-software path.
        if (
            _swFrame is not null
            && _hwPixelFormat >= 0
            && new AvFrameAccessor(framePtr).Format == _hwPixelFormat
        )
        {
            nint swPtr = _swFrame.DangerousGetHandle();
            // av_hwframe_transfer_data with dst->format = AV_PIX_FMT_NONE
            // (the default after av_frame_alloc) selects an appropriate CPU
            // format for the source — typically NV12 for CUDA / VAAPI / D3D11.
            bool timed = DecodeStageMetrics.Enabled;
            long startedAt = timed ? Stopwatch.GetTimestamp() : 0;
            int rc = FFAvUtil.av_hwframe_transfer_data(swPtr, framePtr, 0);
            if (timed)
                DecodeStageMetrics.RecordHardwareTransfer(Stopwatch.GetTimestamp() - startedAt);
            if (rc < 0)
            {
                Interlocked.Increment(ref _decodeErrors);
                LogHwTransferFailed(_logger, rc);
                return null;
            }

            FrameCopyMetrics.Record(FrameCopySite.DecoderDownload);

            // Copy the timing fields from the GPU frame so the CPU copy carries the
            // same timestamp and display interval — av_hwframe_transfer_data
            // propagates neither.
            unsafe
            {
                ref AVFrame src = ref Unsafe.AsRef<AVFrame>((void*)framePtr);
                ref AVFrame dst = ref Unsafe.AsRef<AVFrame>((void*)swPtr);
                dst.pts = src.pts;
                dst.best_effort_timestamp = src.best_effort_timestamp;
                dst.time_base = src.time_base;
                dst.duration = src.duration;
                dst.sample_aspect_ratio = src.sample_aspect_ratio;
                // Nor the range and the matrix, which the conversion reads (#792, #796).
                dst.color_range = src.color_range;
                dst.colorspace = src.colorspace;
            }

            try
            {
                long convertStartedAt = timed ? Stopwatch.GetTimestamp() : 0;
                var converted = BuildManagedFrameFromCpu(swPtr);
                if (timed)
                {
                    DecodeStageMetrics.RecordColorConvert(
                        Stopwatch.GetTimestamp() - convertStartedAt
                    );
                }
                return converted;
            }
            finally
            {
                // Free the buffers the transfer allocated so the next decode
                // cycle starts clean.
                FFAvUtil.av_frame_unref(swPtr);
            }
        }

        return BuildManagedFrameFromCpu(framePtr);
    }

    private unsafe CpuVideoFrame? BuildManagedFrameFromCpu(nint framePtr)
    {
        var accessor = new AvFrameAccessor(framePtr);

        int srcWidth = accessor.Width;
        int srcHeight = accessor.Height;
        int srcFormat = accessor.Format;
        TimeSpan? presentationTime = accessor.ComputePresentationTime(_timeBaseNum, _timeBaseDen);
        TimeSpan duration = accessor.ComputeDuration(_timeBaseNum, _timeBaseDen);

        if (srcWidth <= 0 || srcHeight <= 0)
            return null;

        // Ensure the sws context matches the current frame dimensions and input.
        // The first frame initialises it; format, range or matrix changes (rare) rebuild it.
        var input = BgraConversionInput.For(
            srcFormat,
            accessor.ColorRange,
            BgraConversionInput.MatrixFor(accessor.ColorSpace, srcHeight, _colorMatrix)
        );
        EnsureSwsContext(srcWidth, srcHeight, input);

        if (_swsCtx is null || _swsCtx.IsInvalid)
            return null;

        try
        {
            // Destination: BGRA32, tightly packed. The fill converts straight into the
            // frame's storage; nothing writes to it after Create returns.
            return CpuVideoFrame.CreateDecoded(
                PixelFormat.Bgra32,
                srcWidth,
                srcHeight,
                presentationTime,
                duration,
                Timeline,
                (SwsCtx: _swsCtx.DangerousGetHandle(), Input: input, Source: framePtr),
                static (planes, s) => ScaleInto(planes, s.SwsCtx, s.Input, s.Source),
                pool: FrameStoragePool,
                sampleAspectRatio: DisplayGeometry.Resolve(_containerSampleAspectRatio, accessor.SampleAspectRatio, _codecSampleAspectRatio),
                rotation: _rotation
            );
        }
        catch (ScaleFailedException ex)
        {
            // Count it. A conversion that fails for every frame of a stream
            // otherwise reports nothing: the demuxer reads every packet, this
            // returns null each time, and playback reaches Ended with zero
            // frames and zero errors. That is how the four-plane bug below
            // stayed invisible. The factory has already returned the storage.
            Interlocked.Increment(ref _decodeErrors);
            LogScaleFailed(_logger, srcWidth, srcHeight, srcFormat, ex.RowsWritten);
            return null;
        }
    }

    /// <summary>
    /// Converts the decoded <c>AVFrame</c> at <paramref name="source"/> into the frame's
    /// BGRA plane. Throws <see cref="ScaleFailedException"/> when swscale writes no rows.
    /// </summary>
    private static void ScaleInto(CpuVideoFramePlanes planes, nint swsCtx, BgraConversionInput input, nint source)
    {
        // Through BgraConversion, as the hardware readback does, so a frame converts the same
        // whichever decoder produced it (#792). It hands swscale all four source planes: four-plane
        // formats such as yuva420p fail swscale's pointer check with a null fourth plane.
        int rowsWritten = BgraConversion.Convert(swsCtx, input, source, planes.Y, planes.Width, planes.StrideY);

        if (rowsWritten <= 0)
            throw new ScaleFailedException(rowsWritten);
        FrameCopyMetrics.Record(FrameCopySite.DecoderConvert);
    }

    /// <summary>swscale wrote no rows. Carries its return value out of the fill callback.</summary>
    private sealed class ScaleFailedException(int rowsWritten)
        : Exception($"sws_scale returned {rowsWritten}.")
    {
        public int RowsWritten { get; } = rowsWritten;
    }

    /// <summary>
    /// Ensures the <c>SwsContext</c> is allocated and matches the given source
    /// dimensions and input. Rebuilds it if either changes.
    /// </summary>
    private void EnsureSwsContext(int srcWidth, int srcHeight, BgraConversionInput input)
    {
        // Reuse only when the existing context matches the current frame exactly.
        if (
            _swsCtx is not null
            && !_swsCtx.IsInvalid
            && _swsSrcWidth == srcWidth
            && _swsSrcHeight == srcHeight
            && _swsInput == input
        )
            return;

        _swsCtx?.Dispose();
        _swsCtx = null;
        _swsSrcWidth = -1;
        _swsSrcHeight = -1;
        _swsInput = default;

        nint ctx = BgraConversion.CreateContext(srcWidth, srcHeight, input);

        if (ctx == nint.Zero)
        {
            _swsCtx = null;
            return;
        }

        _swsCtx = new SwsContextHandle(ctx);
        _swsSrcWidth = srcWidth;
        _swsSrcHeight = srcHeight;
        _swsInput = input;
    }

    /// <summary>
    /// The time of the frame a packet with this PTS decodes to, or null for
    /// <c>AV_NOPTS_VALUE</c>.
    /// </summary>
    private TimeSpan? ComputePresentationTime(long pts) =>
        pts == FFAvUtil.AvNoPtsValue || _timeBaseDen == 0
            ? null
            : FrameTime.FromTimestamp(pts, _timeBaseNum, _timeBaseDen);

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        lock (_codecSync)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;

            // Release anyone awaiting first-frame readiness — the decoder is
            // going away, so the warmup contract can no longer be fulfilled.
            // No-op if the first frame already landed.
            _firstFrameDecodedTcs.TrySetException(
                new ObjectDisposedException(nameof(VideoDecoder))
            );

            // Complete the packet queue so no new writers can enqueue, then drain any
            // packets that were queued but never consumed by DecodeAsync (e.g. on
            // cancellation). Each clone was allocated by DecodingPipeline and must be
            // freed exactly once; DecodeAsync frees them in its finally block, but if
            // it exited early the packets are still alive in the channel.
            _packetQueue.Writer.TryComplete();
            while (_packetQueue.Reader.TryRead(out var item))
            {
                if (!item.isFlush && item.packetPtr != nint.Zero)
                {
                    var ptr = item.packetPtr;
                    FFAvCodec.av_packet_free(ref ptr);
                }
            }

            if (_pendingRetryPacketPtr != nint.Zero)
            {
                var pendingPtr = _pendingRetryPacketPtr;
                _pendingRetryPacketPtr = nint.Zero;
                FFAvCodec.av_packet_free(ref pendingPtr);
            }

            // ADR-0055: dispose a frame built under the lock but not yet yielded
            // (decoder torn down mid-drain).
            _builtFrame?.Dispose();
            _builtFrame = null;

            _swsCtx?.Dispose();
            _swsSrcWidth = -1;
            _swsSrcHeight = -1;
            _swsInput = default;

            // ADR-0033: release hwaccel resources. The codec context owns one
            // ref on the hw_device_ctx — disposing it (via avcodec_free_context)
            // unrefs that one. The decoder still holds the original ref from
            // av_hwdevice_ctx_create which we release explicitly.
            _swFrame?.Dispose();
            _swFrame = null;

            _packet.Dispose();
            _frame.Dispose();
            _codecCtx.Dispose();
            _softwareFallbackCtx?.Dispose();
            _softwareFallbackCtx = null;

            if (_hwDeviceCtxRef != nint.Zero)
            {
                FFAvUtil.av_buffer_unref(ref _hwDeviceCtxRef);
            }

            // The decoder lets go of its pool. Frames still held downstream keep it alive, and
            // its surfaces stay in the capacity until the last of them is released.
            SetPool(null);
        }

        return ValueTask.CompletedTask;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(VideoDecoder));
    }

    // ── Source-generated log methods (ADR-0010: hot-path decode loop) ────────

    /// <summary>
    /// Surfaces sustained shedding as a rate. The count has always been recorded; nothing
    /// ever said it out loud, so a pipeline dropping a third of its packets read as healthy
    /// in the logs and three separate investigations went looking elsewhere (#143, #145).
    /// </summary>
    /// <param name="toGopResync">
    /// True when the packet was shed to hold the stream shut until the next keyframe (#134),
    /// false when it was shed because the queue was full. Both are shedding and both belong
    /// in the rate, but they are counted separately in <see cref="GetDiagnostics"/>.
    /// </param>
    private void ReportShedRate(bool toGopResync)
    {
        lock (_shedGate)
        {
            // Increment inside the gate so the total a report carries cannot be older than one
            // an earlier report already showed. Incrementing outside lets two callers acquire
            // in the opposite order and emit a decreasing cumulative count.
            var total = toGopResync
                ? Interlocked.Increment(ref _packetsDroppedToGopResync)
                    + Interlocked.Read(ref _packetsDroppedForBackpressure)
                : Interlocked.Increment(ref _packetsDroppedForBackpressure)
                    + Interlocked.Read(ref _packetsDroppedToGopResync);

            (_shedWindow, var report) = ShedRateAccounting.Observe(
                _shedWindow,
                Stopwatch.GetTimestamp(),
                Stopwatch.Frequency,
                ShedRateAccounting.DefaultReportEvery,
                total
            );

            // Emitted under the gate so the log order matches the order the reports were
            // produced in. Holding a lock across a logger call is normally worth avoiding, but
            // a window closes at most once per report interval and only while shedding, so the
            // contention this can cause is one line every ten seconds on a path that is already
            // dropping packets.
            if (report is { } r)
                LogShedRate(_logger, r.Dropped, r.Seconds, r.PerSecond, r.TotalDropped);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Video packets shed to backpressure: {Dropped} in {Seconds:F1}s "
            + "({PerSecond:F1}/s), {TotalDropped} this session. The demux pump is delivering "
            + "faster than the video chain consumes. Each drop also sheds the rest of its GOP "
            + "(#134), so sustained shedding leaves whole-GOP gaps in the decoded timeline and "
            + "shows up downstream as a stalling presenter."
    )]
    private static partial void LogShedRate(
        ILogger logger,
        long dropped,
        double seconds,
        double perSecond,
        long totalDropped
    );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The hardware pool's sw_format {SoftwareFormat} has no PixelFormat member, so its "
            + "frames report Nv12, which they do not hold. Read the texture's own format to "
            + "interpret them."
    )]
    private static partial void LogUnmappedGpuFormat(ILogger logger, int softwareFormat);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Video decoder opened for stream {StreamIndex}: {Width}x{Height}, codecId={CodecId}"
    )]
    private static partial void LogVideoDecoderOpened(
        ILogger logger,
        int streamIndex,
        int width,
        int height,
        int codecId
    );

    [LoggerMessage(
        Level = LogLevel.Trace,
        Message = "Decoded video frame {Width}x{Height} pts={PtsMs:F1}ms"
    )]
    private static partial void LogVideoFrameDecoded(
        ILogger logger,
        int width,
        int height,
        double ptsMs
    );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "av_hwframe_transfer_data failed with code {ReturnCode}; dropping frame."
    )]
    private static partial void LogHwTransferFailed(ILogger logger, int returnCode);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "sws_scale returned {RowsWritten} for a {Width}x{Height} "
            + "AVPixelFormat {SourceFormat} frame; dropping frame."
    )]
    private static partial void LogScaleFailed(
        ILogger logger,
        int width,
        int height,
        int sourceFormat,
        int rowsWritten
    );
}

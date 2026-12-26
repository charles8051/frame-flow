// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Threading.Channels;
using FrameFlow.Decoding.Core;
using FrameFlow.Decoding.Internal;
using FrameFlow.Media;
using FrameFlow.Native.Interop;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Decoding;

/// <summary>
/// Orchestrates packet reading from a <see cref="DemuxSession"/> and routes packets
/// to video and/or audio decoders. This class owns the demux read loop and ensures
/// packets are delivered to the correct decoder by stream index.
/// </summary>
/// <remarks>
/// <para>
/// The PlaybackSession uses this class instead of calling decoder APIs directly,
/// because both the <see cref="VideoDecoder"/> and <see cref="AudioDecoder"/> need
/// native <c>AVPacket*</c> pointers that only exist within the native demux layer.
/// </para>
/// <para>
/// Threading: the demux pump, video decode, and audio decode run on separate tasks.
/// The demux pump reads packets sequentially from a single <c>AVFormatContext</c>
/// (per ADR-0009), then routes each packet to the appropriate decoder via its
/// internal queue. The decoders drain their queues independently.
/// </para>
/// <para>
/// Disposal (ADR-0086, decision 3.5): no lock fences the pump's packet or the pending packet, so
/// the owner ends the pump, the decoder flush and any seek reset before it disposes the pipeline.
/// A Debug build checks that.
/// </para>
/// </remarks>
public sealed partial class DecodingPipeline : IAsyncDisposable, ISeekResettable
{
    private readonly DemuxSession _demuxSession;
    private readonly VideoDecoder? _videoDecoder;
    private readonly AudioDecoder? _audioDecoder;
    private readonly ILogger _logger;
    private readonly int _videoStreamIndex;
    private readonly int _audioStreamIndex;
    private nint _pendingPacketPtr;

    // Per-stream container-to-media-time offsets, in each stream's own time base (#358).
    private readonly long _videoPacketOffset;
    private readonly long _audioPacketOffset;
    private readonly int _videoTimeBaseNum;
    private readonly int _videoTimeBaseDen;
    private readonly int _audioTimeBaseNum;
    private readonly int _audioTimeBaseDen;
    private int _pendingPacketStreamIndex = -1;
    private bool _disposed;

    // Debug-only: the pump, flushes and resets in flight, which the dispose checks is zero.
    private UseCounter _uses;

    // ── Park seam (test observability, ADR-0072) ────────────────────────────
    //
    // The pump's defining behaviour is that it blocks when a decoder's queue is full: that is
    // what paces it to the consumer, and what an undrained stream turns into a deadlock
    // (ADR-0059, ADR-0060). A test that wants to show the pump blocked used to wait a fixed time
    // and assert it had not finished — a claim about a duration rather than about the pump.
    //
    // "Parked" is the pump suspended on a queue write that did not complete synchronously. Only
    // writes that actually suspend count, and only the pump's own: a write with room completes
    // inline and is the pump carrying on. Level-triggered, because every caller so far asks "is
    // it blocked now, or will it be", after arranging that nothing can unblock it.
    //
    // Production cost is an IsCompleted check per packet, and a lock only on the path that is
    // about to suspend anyway.
    private readonly object _parkGate = new();
    private bool _isParked;
    private readonly List<TaskCompletionSource> _parkWaiters = [];

    /// <summary>
    /// Creates a decoding pipeline for the given demux session and decoders.
    /// </summary>
    public DecodingPipeline(
        DemuxSession demuxSession,
        VideoDecoder? videoDecoder,
        AudioDecoder? audioDecoder,
        ILogger? logger = null
    )
    {
        _demuxSession = demuxSession ?? throw new ArgumentNullException(nameof(demuxSession));
        _videoDecoder = videoDecoder;
        _audioDecoder = audioDecoder;
        _logger = logger ?? NullLogger.Instance;

        _videoStreamIndex = DecoderFactories.SelectPrimaryVideoStream(demuxSession.MediaInfo.VideoStreams)?.StreamIndex ?? -1;
        _audioStreamIndex = demuxSession.MediaInfo.AudioStreams.FirstOrDefault()?.StreamIndex ?? -1;

        // Each stream's share of the container's start offset, in that stream's own time
        // base, resolved once here because neither the origin nor a time base changes over
        // a session (#358). The pump subtracts it from every packet it reads, which is the
        // single point where container time becomes media time: decoders derive frame
        // timestamps from the packets they are sent, so nothing below this needs to know.
        _videoPacketOffset = StreamOffset(demuxSession, _videoStreamIndex);
        _audioPacketOffset = StreamOffset(demuxSession, _audioStreamIndex);
        (_videoTimeBaseNum, _videoTimeBaseDen) = StreamTimeBase(demuxSession, _videoStreamIndex);
        (_audioTimeBaseNum, _audioTimeBaseDen) = StreamTimeBase(demuxSession, _audioStreamIndex);
    }

    private static unsafe (int Num, int Den) StreamTimeBase(DemuxSession demuxSession, int streamIndex)
    {
        nint ctx = demuxSession.FormatContextPtr;
        if (streamIndex < 0 || ctx == nint.Zero)
            return (0, 0);

        var stream = new AvStreamAccessor(new AvFormatContextAccessor(ctx).GetStream(streamIndex));
        return (stream.TimeBaseNum, stream.TimeBaseDen);
    }

    /// <summary>
    /// The pump's bound for a run that ends at <paramref name="end"/>: a cutoff for each stream
    /// it feeds, in that stream's time base, or no bound for a run to the end of the source.
    /// </summary>
    private ReadBound BoundFor(TimeSpan? end) =>
        end is { } until
            ? new ReadBound(
                _videoDecoder is null ? null : StreamCutoff(_demuxSession, _videoStreamIndex, until),
                _audioDecoder is null ? null : StreamCutoff(_demuxSession, _audioStreamIndex, until)
            )
            : ReadBound.Unbounded;

    private static unsafe long? StreamCutoff(DemuxSession demuxSession, int streamIndex, TimeSpan end)
    {
        nint ctx = demuxSession.FormatContextPtr;
        if (streamIndex < 0 || ctx == nint.Zero)
            return null;

        var stream = new AvStreamAccessor(new AvFormatContextAccessor(ctx).GetStream(streamIndex));
        return ReadBound.CutoffIn(end, stream.TimeBaseNum, stream.TimeBaseDen);
    }

    private static unsafe long StreamOffset(DemuxSession demuxSession, int streamIndex)
    {
        var origin = demuxSession.Origin;
        nint ctx = demuxSession.FormatContextPtr;
        if (origin.IsZero || streamIndex < 0 || ctx == nint.Zero)
            return 0;

        var stream = new AvStreamAccessor(new AvFormatContextAccessor(ctx).GetStream(streamIndex));
        return origin.InStreamUnits(stream.TimeBaseNum, stream.TimeBaseDen);
    }

    /// <summary>
    /// Completes when the demux pump is suspended on a full decoder queue: at once if it already
    /// is, otherwise when it next suspends.
    /// </summary>
    /// <remarks>
    /// Race it against the pump task. A pump that reaches end-of-stream or faults never parks,
    /// and awaiting this alone would then wait for the test timeout. The answer is only lasting
    /// if the caller has arranged that nothing will drain the queue afterwards.
    /// </remarks>
    internal Task WaitUntilParkedAsync()
    {
        lock (_parkGate)
        {
            if (_isParked)
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _parkWaiters.Add(signal);
            return signal.Task;
        }
    }

    /// <summary>
    /// The media time at which the pump stops feeding the decoders, or null to read to the end
    /// of the source. A pass bounded to a range sets it before the pump runs (#483), and a player
    /// item with an end sets it before each run; what is fed and when the pump stops is
    /// <see cref="ReadBound"/>'s. The pump reads it when it starts, so it is set while no pump
    /// runs.
    /// </summary>
    internal TimeSpan? ReadUntil { get; set; }

    /// <summary>
    /// Read-only access to the underlying demux session, exposed so the
    /// playback layer can roll up its diagnostics (ADR-0034). Do not call
    /// mutating operations through this accessor.
    /// </summary>
    public IDemuxSession DemuxSession => _demuxSession;

    /// <summary>
    /// Runs the demux pump: reads packets from the format context and routes them to
    /// the video and audio decoders by stream index. Returns when natural EOF is
    /// reached or the <paramref name="cancellationToken"/> is cancelled.
    /// Non-EOF demux failures and malformed native return codes fault the pump.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This method does <b>not</b> finalize decoder queues. The caller is responsible
    /// for calling <see cref="FinalizeDecodersAsync"/> after the pump exits to flush
    /// and complete the decoder queues, or for managing decoder queue lifecycle
    /// directly (e.g., in the long-lived worker model per ADR-0022).
    /// </para>
    /// <para>
    /// Call this from a dedicated Task. It runs until EOF or cancellation.
    /// </para>
    /// <para>
    /// <paramref name="cancellationToken"/> also reaches a read blocked in FFmpeg, on a stalled
    /// network source for instance: the demux session's interrupt callback observes it for the
    /// whole run, and the read gives up (#709). A read that returns, ends or fails once the token
    /// is cancelled ends the pump as a cancellation does, not as the end of the source or a fault,
    /// and the part of a packet a read cut short brought back is dropped, not routed. Such a read
    /// leaves the demuxer's position unreliable, so the next run, like any read of the session,
    /// is refused until a seek (<see cref="DemuxSession.ReadPacketAsync"/>).
    /// </para>
    /// </remarks>
    public async Task RunDemuxPumpAsync(CancellationToken cancellationToken)
    {
        // The run is one use of this pipeline and of the demux session, from the first read to
        // the last, and the session's interrupt callback observes the run's token throughout.
        _uses.Enter();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var demuxUse = _demuxSession.BeginRead(cancellationToken);
            await PumpAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _uses.Exit();
        }
    }

    /// <summary>The body of <see cref="RunDemuxPumpAsync"/>, inside the run's use.</summary>
    private async Task PumpAsync(CancellationToken cancellationToken)
    {
        var fmtCtx = _demuxSession.FormatContextPtr;

        // Allocate a reusable packet for reading.
        nint packetPtr = FFAvCodec.av_packet_alloc();
        if (packetPtr == nint.Zero)
            throw new InvalidOperationException("Failed to allocate AVPacket for demux pump.");

        LogDemuxPumpStarted(_logger, _videoStreamIndex, _audioStreamIndex);

        // The pure routing/sequencing core (DemuxPump) decides every branch below; this
        // method is the thin imperative shell that performs the native read, the clone+queue,
        // the discard, and the EOF/fault effect each action names — and owns await,
        // cancellation, and the native pointer it can never hand to the core (ADR-0005).
        // Seed the phase from whether a packet was retained on a prior (pre-resume) run: a
        // held packet is delivered before any further reads. The native clone itself lives in
        // the shell's _pendingPacketPtr field across runs (it can never enter the pure core,
        // ADR-0005); the phase is re-derived from it via the same Retain transition the
        // cancellation path models.
        var state = _pendingPacketPtr != nint.Zero
            ? DemuxPump.Retain(DemuxPumpState.Initial)
            : DemuxPumpState.Initial;
        var bound = BoundFor(ReadUntil);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var step = DemuxPump.Step(state);

                if (step.Action == DemuxPumpAction.DeliverPending)
                {
                    // SendPendingPacketAsync re-retains the clone (leaving _pendingPacketPtr set)
                    // and rethrows if its queue write is interrupted; reaching the next line means
                    // the pending packet was delivered.
                    await SendPendingPacketAsync(cancellationToken).ConfigureAwait(false);
                    state = DemuxPump.PendingDelivered(state);
                    continue;
                }

                // step.Action == DemuxPumpAction.ReadNext
                var readKind = _demuxSession.ReadNextNativePacket(
                    packetPtr,
                    cancellationToken,
                    "reading a packet",
                    out int readRet
                );

                int streamIndex = -1;
                long? decodeTimestamp = null;
                if (readKind == DemuxReadResultKind.PacketAvailable)
                {
                    var pkt = new AvPacketAccessor(packetPtr);
                    streamIndex = pkt.StreamIndex;

                    // Container time -> media time, before the packet is routed or cloned,
                    // so it happens exactly once per packet and a retained pending packet
                    // is already shifted when it is delivered on a later run (#358).
                    if (streamIndex == _videoStreamIndex)
                        pkt.ShiftToMediaTime(_videoPacketOffset);
                    else if (streamIndex == _audioStreamIndex)
                        pkt.ShiftToMediaTime(_audioPacketOffset);

                    if (pkt.Dts != FFAvUtil.AvNoPtsValue)
                        decodeTimestamp = pkt.Dts;

                    // ADR-0034: bump the demux session's packet/bytes counters. The
                    // pump reads directly from the format context for performance,
                    // so the session's GetDiagnostics counters wouldn't otherwise see
                    // this traffic. Bump before routing so a packet that is about to be
                    // discarded (no consumer) is still counted, matching prior behaviour.
                    TimeSpan? packetPts = null;
                    long rawMediaTs = pkt.Pts != FFAvUtil.AvNoPtsValue ? pkt.Pts : pkt.Dts;
                    if (rawMediaTs != FFAvUtil.AvNoPtsValue)
                    {
                        if (streamIndex == _videoStreamIndex && _videoTimeBaseDen > 0)
                            packetPts = global::FrameFlow.Decoding.DemuxSession.RescaleToTimeSpan(rawMediaTs, _videoTimeBaseNum, _videoTimeBaseDen);
                        else if (streamIndex == _audioStreamIndex && _audioTimeBaseDen > 0)
                            packetPts = global::FrameFlow.Decoding.DemuxSession.RescaleToTimeSpan(rawMediaTs, _audioTimeBaseNum, _audioTimeBaseDen);
                    }
                    _demuxSession.RecordPacketRead(pkt.Size, packetPts);
                }

                var outcome = DemuxPump.Route(
                    readKind,
                    streamIndex,
                    _videoStreamIndex,
                    _audioStreamIndex,
                    _videoDecoder is not null,
                    _audioDecoder is not null
                );

                // A run with an end stops feeding each stream at its cutoff, and stops reading
                // once every stream it feeds has passed one (#483).
                (bound, outcome) = bound.Offer(outcome, decodeTimestamp);

                var transition = DemuxPump.Advance(state, outcome);
                state = transition.State;

                switch (transition.Action)
                {
                    case DemuxPumpAction.RouteToVideo:
                    case DemuxPumpAction.RouteToAudio:
                        // Clone the packet for the async decoder queue; validate alloc and ref.
                        nint clone = FFAvCodec.av_packet_alloc();
                        if (clone == nint.Zero)
                        {
                            FFAvCodec.av_packet_unref(packetPtr);
                            throw new OutOfMemoryException("Failed to allocate AVPacket for decoder queue.");
                        }
                        int refRc = FFAvCodec.av_packet_ref(clone, packetPtr);
                        if (refRc < 0)
                        {
                            FFAvCodec.av_packet_free(ref clone);
                            FFAvCodec.av_packet_unref(packetPtr);
                            throw new MediaException(
                                $"av_packet_ref failed with code {refRc}.",
                                refRc,
                                MediaFailureStage.DemuxRead
                            );
                        }
                        await QueueClonedPacketAsync(clone, streamIndex, cancellationToken)
                            .ConfigureAwait(false);
                        FFAvCodec.av_packet_unref(packetPtr);
                        break;

                    case DemuxPumpAction.DiscardUnselected:
                        // No consumer for this stream (ADR-0059): free the read buffer, read on.
                        FFAvCodec.av_packet_unref(packetPtr);
                        break;

                    case DemuxPumpAction.Complete:
                        // ADR-0034: latch EOF for the session's diagnostics surface. A run that
                        // ended at its cutoff has read everything it will read, too.
                        _demuxSession.RecordEndOfStream();
                        if (readKind == DemuxReadResultKind.PacketAvailable)
                            LogDemuxPumpReachedReadUntil(_logger, ReadUntil);
                        else
                            LogDemuxPumpEof(_logger);
                        return;

                    case DemuxPumpAction.FaultRead:
                        if (readKind == DemuxReadResultKind.Malformed)
                        {
                            LogDemuxPumpUnexpectedReadResult(_logger, readRet);
                        }
                        else
                        {
                            LogDemuxPumpReadFault(_logger, readRet);
                        }
                        throw CreateDemuxReadFailureException(readRet, readKind);

                    default:
                        throw new InvalidOperationException(
                            $"Unhandled demux pump action {transition.Action} from a read step."
                        );
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal exit
        }
        finally
        {
            FFAvCodec.av_packet_free(ref packetPtr);
        }
    }

    internal enum DemuxReadResultKind
    {
        PacketAvailable = 0,
        EndOfStream,
        Fault,
        Malformed,
    }

    internal static int EndOfStreamReadCode => FFAvUtil.AvErrorEof;

    internal static DemuxReadResultKind ClassifyDemuxReadResult(int readResult)
    {
        if (readResult == 0)
            return DemuxReadResultKind.PacketAvailable;
        if (readResult == FFAvUtil.AvErrorEof)
            return DemuxReadResultKind.EndOfStream;
        if (readResult < 0)
            return DemuxReadResultKind.Fault;
        return DemuxReadResultKind.Malformed;
    }

    internal static MediaException CreateDemuxReadFailureException(
        int readResult,
        DemuxReadResultKind readOutcome
    ) =>
        readOutcome switch
        {
            DemuxReadResultKind.Fault => new MediaException(
                $"Demux pump read failed with FFmpeg error code {readResult}.",
                readResult,
                MediaFailureStage.DemuxRead
            ),
            DemuxReadResultKind.Malformed => new MediaException(
                $"Demux pump received unexpected av_read_frame result {readResult}. Expected 0 for a packet, {FFAvUtil.AvErrorEof} for EOF, or a negative FFmpeg error code.",
                readResult,
                MediaFailureStage.DemuxRead
            ),
            _ => throw new ArgumentOutOfRangeException(
                nameof(readOutcome),
                readOutcome,
                "A demux read failure exception can only be created for fault or malformed outcomes."
            ),
        };

    /// <summary>
    /// Flushes both decoders (draining remaining buffered frames) and then completes
    /// their packet queues so that <c>DecodeAsync</c> enumerations terminate.
    /// Call this after <see cref="RunDemuxPumpAsync"/> returns for normal EOF handling.
    /// </summary>
    public async Task FinalizeDecodersAsync(CancellationToken cancellationToken = default)
    {
        _uses.Enter();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_videoDecoder is not null)
            {
                try
                {
                    await _videoDecoder.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (ChannelClosedException) { }
                _videoDecoder.CompletePacketQueue();
            }

            if (_audioDecoder is not null)
            {
                try
                {
                    await _audioDecoder.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (ChannelClosedException) { }
                _audioDecoder.CompletePacketQueue();
            }
        }
        finally
        {
            _uses.Exit();
        }
    }

    /// <summary>
    /// Drops any packet the demux pump stashed for redelivery after a
    /// cancellation. Call this between pump runs when the source position
    /// has changed (i.e. after a seek) — otherwise the next pump run
    /// will deliver the pre-seek packet to the decoder before any
    /// post-seek packets, producing a stale-PTS frame at the head of the
    /// post-seek stream. Safe to call when no packet is pending (no-op).
    /// </summary>
    /// <remarks>
    /// The retention behaviour itself is correct for pause/resume — we
    /// don't want to lose work the pump already did. It's only seek that
    /// invalidates the retained packet, because the new pump will start
    /// reading from the seeked file position and the retained packet
    /// belongs to the pre-seek timeline.
    /// </remarks>
    public void DiscardPendingPacket()
    {
        _uses.Enter();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Drive the drop/no-op decision through the pure core's Seek transition: the phase is
            // re-derived from whether the native clone field is set (the pointer lives only in the
            // shell, ADR-0005). DropPending => free the retained clone; None => nothing was held.
            var phase =
                _pendingPacketPtr != nint.Zero ? DemuxPumpPhase.HavePending : DemuxPumpPhase.NeedRead;
            var transition = DemuxPump.Seek(new DemuxPumpState(phase));

            if (transition.Action == DemuxPumpAction.DropPending)
            {
                LogDiscardPendingPacket(_logger, _pendingPacketStreamIndex);
                FFAvCodec.av_packet_free(ref _pendingPacketPtr);
                _pendingPacketStreamIndex = -1;
            }
        }
        finally
        {
            _uses.Exit();
        }
    }

    /// <summary>
    /// <see cref="ISeekResettable"/> implementation (ADR-0056): on a seek, drop the pump's
    /// retained pre-seek packet so it is not delivered as the head of the post-seek stream.
    /// </summary>
    public void ResetForSeek() => DiscardPendingPacket();

    /// <summary>
    /// Frees the packet the pump retained, if any. The decoders and the demux session are the
    /// caller's.
    /// </summary>
    /// <remarks>
    /// The owner ends the pump, the decoder flush and any seek reset first (ADR-0086, decision
    /// 3.5). In a Debug build one still in flight makes this throw
    /// <see cref="InvalidOperationException"/> and free nothing.
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        if (_disposed)
            return ValueTask.CompletedTask;
        _uses.ThrowIfInUse(this);
        _disposed = true;

        if (_pendingPacketPtr != nint.Zero)
        {
            FFAvCodec.av_packet_free(ref _pendingPacketPtr);
            _pendingPacketStreamIndex = -1;
        }

        // Decoders and demux session are owned by the caller (PlaybackSession).
        return ValueTask.CompletedTask;
    }

    private async Task QueueClonedPacketAsync(
        nint clone,
        int streamIndex,
        CancellationToken cancellationToken
    )
    {
        try
        {
            if (streamIndex == _videoStreamIndex && _videoDecoder is not null)
            {
                await ParkedAwaitAsync(_videoDecoder.SendPacketAsync(clone, cancellationToken))
                    .ConfigureAwait(false);
            }
            else if (streamIndex == _audioStreamIndex && _audioDecoder is not null)
            {
                await ParkedAwaitAsync(_audioDecoder.SendPacketAsync(clone, cancellationToken))
                    .ConfigureAwait(false);
            }
            else
            {
                FFAvCodec.av_packet_free(ref clone);
                return;
            }

            clone = nint.Zero;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _pendingPacketPtr = clone;
            _pendingPacketStreamIndex = streamIndex;
            clone = nint.Zero;
            throw;
        }
        finally
        {
            if (clone != nint.Zero)
            {
                FFAvCodec.av_packet_free(ref clone);
            }
        }
    }

    // Awaits a decoder queue write, publishing a park only if the write is still pending when the
    // park goes out. The completion test and the publish share one critical section, so a write
    // that completed in the meantime publishes nothing. What cannot be excluded is a write that
    // completes the instant after — a real suspension followed by a real wake — and the pump did
    // reach a full queue, which is what the waiter was told.
    private async ValueTask ParkedAwaitAsync(ValueTask send)
    {
        if (send.IsCompleted)
        {
            await send.ConfigureAwait(false);
            return;
        }

        TaskCompletionSource[]? ready = null;
        lock (_parkGate)
        {
            if (!send.IsCompleted)
            {
                _isParked = true;
                ready = [.. _parkWaiters];
                _parkWaiters.Clear();
            }
        }

        if (ready is null)
        {
            await send.ConfigureAwait(false);
            return;
        }

        foreach (var signal in ready)
            signal.TrySetResult();

        try
        {
            await send.ConfigureAwait(false);
        }
        finally
        {
            lock (_parkGate)
                _isParked = false;
        }
    }

    private async Task SendPendingPacketAsync(CancellationToken cancellationToken)
    {
        if (_pendingPacketPtr == nint.Zero)
        {
            return;
        }

        var pendingPacketPtr = _pendingPacketPtr;
        var pendingStreamIndex = _pendingPacketStreamIndex;
        _pendingPacketPtr = nint.Zero;
        _pendingPacketStreamIndex = -1;

        await QueueClonedPacketAsync(pendingPacketPtr, pendingStreamIndex, cancellationToken)
            .ConfigureAwait(false);
    }

    // ── Source-generated log methods (ADR-0010: hot-path packet pump) ────────

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Demux pump started. VideoStreamIndex={VideoStreamIndex}, AudioStreamIndex={AudioStreamIndex}"
    )]
    private static partial void LogDemuxPumpStarted(
        ILogger logger,
        int videoStreamIndex,
        int audioStreamIndex
    );

    [LoggerMessage(Level = LogLevel.Debug, Message = "Demux pump reached end of stream.")]
    private static partial void LogDemuxPumpEof(ILogger logger);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Demux pump stopped: every stream it feeds reached {ReadUntil}."
    )]
    private static partial void LogDemuxPumpReachedReadUntil(ILogger logger, TimeSpan? readUntil);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Demux pump read fault. ErrorCode={ErrorCode}"
    )]
    private static partial void LogDemuxPumpReadFault(ILogger logger, int errorCode);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Demux pump received unexpected av_read_frame result {ReadResult}."
    )]
    private static partial void LogDemuxPumpUnexpectedReadResult(ILogger logger, int readResult);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Demux pump pending packet discarded (streamIndex={StreamIndex}). Pre-seek retained packet dropped to prevent stale-PTS frame at head of post-seek stream."
    )]
    private static partial void LogDiscardPendingPacket(ILogger logger, int streamIndex);
}

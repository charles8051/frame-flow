// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;
using FrameFlow.Decoding.Core;
using FrameFlow.Decoding.Diagnostics;
using FrameFlow.Decoding.Internal;
using FrameFlow.Media;
using FrameFlow.Native.Core;
using FrameFlow.Native.Interop;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Decoding;

/// <summary>
/// FFmpeg-backed implementation of <see cref="IDemuxSession"/> that opens a media
/// source, inspects its streams, reads packets, and supports seeking.
/// </summary>
/// <remarks>
/// <para>
/// Resource ownership (ADR-0005): this class owns one <c>AVFormatContext*</c> wrapped in a
/// <see cref="FormatContextHandle"/>, and one <c>AVPacket*</c> used as a reusable read
/// buffer. Both are disposed in <see cref="DisposeAsync"/>.
/// </para>
/// <para>
/// Threading (ADR-0009): this class is not thread-safe. Only one async operation should
/// be in flight at a time. In the standard pipeline the demux loop is the sole caller.
/// </para>
/// <para>
/// Timestamp semantics: all timestamps in <see cref="DemuxPacket"/> are normalized to
/// <see cref="TimeSpan"/> using the stream's <c>AVStream.time_base</c>. Packets whose
/// <c>pts</c> or <c>dts</c> equals <c>AV_NOPTS_VALUE</c> are surfaced with
/// <c>HasPts</c>/<c>HasDts</c> = <see langword="false"/> and a zero <see cref="TimeSpan"/>.
/// </para>
/// <para>
/// Cancellation (ADR-0013): <see cref="CancellationToken"/> parameters cancel only the
/// current operation, not the session. The session remains open after cancellation, and
/// readable unless a read or a seek was given up partway, as the next paragraph says.
/// </para>
/// <para>
/// A cancellation reaches a call blocked in FFmpeg as well (#709). The format context carries an
/// interrupt callback (<see cref="FormatContextInterrupt"/>) that answers from the token of the
/// operation using the context: a read's, a seek's, and the token a demux pump runs on
/// (<see cref="BeginUse"/>). A read or a seek over a stalled network source then gives up once its
/// token is cancelled, and throws <see cref="OperationCanceledException"/>.
/// </para>
/// <para>
/// A read given up partway leaves the demuxer's position unreliable: <c>mov</c>, for one, has
/// already moved past the packet it was reading, and a protocol can be left midway through its own
/// framing. So a read that the interrupt cut short, or that returned once its token was cancelled,
/// returns no packet, and the session reads nothing more until a seek has put it somewhere known:
/// <see cref="ReadPacketAsync"/> and a demux pump throw <see cref="InvalidOperationException"/>
/// until then. A seek that does not complete, cancelled or failed, may have moved the demuxer
/// partway, and leaves the session the same way. After a cancelled read or seek, seek before
/// reading on.
/// </para>
/// <para>
/// Disposal (ADR-0086, decision 3.5): no lock fences the native calls, so the owner ends every
/// use, a pump's included, before it disposes the session. A Debug build checks that.
/// </para>
/// </remarks>
public sealed class DemuxSession : IDemuxSession
{
    // Owned native resources — both freed deterministically in DisposeAsync.
    private readonly FormatContextHandle _formatCtx;
    private readonly nint _packet; // AVPacket* — reused for every av_read_frame call
    private readonly ILogger _logger;

    // What the context's interrupt callback reads (#709). Owned and freed by _formatCtx.
    private readonly FormatContextInterrupt? _interrupt;

    // Debug-only: the uses of the context in flight, which the dispose checks is zero.
    private UseCounter _uses;

    private bool _disposed;

    // Set when a read was given up partway, or while a seek is under way and when one does not
    // complete (#709): the demuxer's position is not reliable, and reads are refused until a seek
    // completes. Written and read only by uses, which do not overlap.
    private bool _positionLost;

    // ADR-0034: diagnostics counters. Single-writer (demux pump per ADR-0009)
    // + multi-reader (snapshot call from any thread). Interlocked is sufficient
    // — no multi-field invariant is needed; each counter stands alone.
    private long _packetsRead;
    private long _bytesRead;
    private long _seeksPerformed;
    private long _latestPacketPtsTicks = -1; // -1 = none observed since open/seek
    private int _endOfStreamReached; // bool encoded as int for Interlocked.Exchange

    // Container time minus media time (#358). Read once at construction because
    // AVFormatContext.start_time does not change over a session's life.
    private readonly MediaTimeOrigin _origin;

    /// <summary>
    /// Internal constructor — callers must use <see cref="DemuxSessionFactory.OpenAsync"/>
    /// which validates arguments and performs the FFmpeg open sequence.
    /// </summary>
    /// <param name="formatCtx">
    /// The <see cref="FormatContextHandle"/> wrapping the opened <c>AVFormatContext*</c>.
    /// Ownership transfers to this session.
    /// </param>
    /// <param name="packet">
    /// A pre-allocated <c>AVPacket*</c> used as the reusable read buffer.
    /// Ownership transfers to this session.
    /// </param>
    /// <param name="mediaInfo">Pre-populated metadata for this session.</param>
    /// <param name="logger">Optional logger; silent when null.</param>
    internal DemuxSession(
        FormatContextHandle formatCtx,
        nint packet,
        MediaInfo mediaInfo,
        ILogger? logger = null
    )
    {
        _formatCtx = formatCtx ?? throw new ArgumentNullException(nameof(formatCtx));
        _interrupt = formatCtx.Interrupt;
        _packet = packet;
        MediaInfo = mediaInfo ?? throw new ArgumentNullException(nameof(mediaInfo));
        _logger = logger ?? NullLogger.Instance;
        _origin = ReadOrigin(_formatCtx.DangerousGetHandle());
    }

    /// <summary>
    /// The offset between this container's timestamps and media time, which the decoding
    /// pipeline applies to the packets it reads from the same context.
    /// </summary>
    internal MediaTimeOrigin Origin => _origin;

    private static unsafe MediaTimeOrigin ReadOrigin(nint ctx)
    {
        if (ctx == nint.Zero)
            return MediaTimeOrigin.Zero;

        long startTime = new AvFormatContextAccessor(ctx).StartTime;
        return MediaTimeOrigin.FromContainerStartTime(
            startTime != FFAvUtil.AvNoPtsValue,
            startTime
        );
    }

    /// <inheritdoc/>
    public MediaInfo MediaInfo { get; }

    /// <summary>
    /// Gets the raw <c>AVFormatContext*</c> pointer for use by decoder factories within
    /// the <c>FrameFlow.Decoding</c> layer. External consumers should not use this directly.
    /// </summary>
    public nint FormatContextPtr => _formatCtx.DangerousGetHandle();

    /// <inheritdoc/>
    /// <exception cref="ObjectDisposedException">Thrown when the session has been disposed.</exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled, before the read or while it ran. A read
    /// that returns once the token is cancelled returns no packet, and the next read needs a seek
    /// first.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A read or a seek before this one was given up partway and no seek has completed since, or
    /// FFmpeg gave up this read although nothing cancelled it, or the read failed.
    /// </exception>
    public ValueTask<DemuxPacket?> ReadPacketAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        // av_read_frame is a synchronous call and returns quickly for file-backed sources.
        // For streaming sources it may block on I/O, on the caller's thread; the token
        // interrupts it there (#709).
        using var use = BeginRead(cancellationToken);
        var packet = ReadNextPacket(cancellationToken);
        return ValueTask.FromResult(packet);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The keyframe is the video stream's: the first video stream in <see cref="MediaInfo"/>
    /// that is not a cover picture and that <see cref="DiscardStream"/> has not discarded. A
    /// session with no such stream seeks by the container alone, since every audio packet
    /// decodes on its own.
    /// </para>
    /// <para>
    /// A container that seeks by timestamp, such as MPEG-TS, lands on the packet nearest the
    /// position whether or not it is a keyframe (#495). So the seek probes: it reads the stream's
    /// packets after each seek, and <see cref="KeyframeSearch"/> decides where the next probe
    /// goes and where the last seek lands. Each probe stops just past where the one before it
    /// landed, so the search reads the packets from where its last probe lands up to the
    /// position about once. On a container that seeks to keyframes the first packet of the
    /// stream is one, and the seek reads that packet and seeks to the position again. The
    /// packets a probe reads are read again after the last seek, and are not counted in
    /// <see cref="GetDiagnostics"/>.
    /// </para>
    /// <para>
    /// A packet with no presentation time is placed by its decode time, so the keyframe the seek
    /// lands on can present up to the stream's reorder delay after the position. A packet the
    /// container fails to read ends the search with the container's own seek to the position, as
    /// do a packet with neither timestamp and a stream with no decode times. That seek need not
    /// land on a keyframe.
    /// </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">Thrown when the session has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the container fails to seek, or when FFmpeg gave up on the seek although
    /// <paramref name="cancellationToken"/> was not cancelled. Reads then wait for a seek that
    /// completes.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled, before the seek, while it ran, or by the
    /// time it returned. The seek may have moved the container partway, so reads wait for a seek
    /// that completes.
    /// </exception>
    public ValueTask SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        // The seek observes its own token, whatever a run before it was cancelled with (#709).
        // Until it completes, it may have moved the demuxer partway, and reads wait for one that
        // does: a seek cancelled while FFmpeg ran it, or by the time it returned, has not.
        using var use = BeginUse(cancellationToken);
        _positionLost = true;
        if (KeyframeStream() is { } stream)
            SeekToKeyframe(position, stream, cancellationToken);
        else
            SeekContainer(position, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // The demuxer is somewhere known again, whatever a read or a seek before this one gave up.
        _positionLost = false;

        _logger.LogDebug("Seek completed to position {Position}", position);
        Volatile.Write(ref _latestPacketPtsTicks, -1);
        Interlocked.Increment(ref _seeksPerformed);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Seeks so that the packets of the stream at <paramref name="streamIndex"/> start from the
    /// nearest keyframe at or before <paramref name="position"/>.
    /// </summary>
    private void SeekToKeyframe(
        TimeSpan position,
        int streamIndex,
        CancellationToken cancellationToken
    )
    {
        for (var search = KeyframeSearch.For(position); ; search = search.Back())
        {
            SeekContainer(search.Probe, cancellationToken);

            while (!search.Finished)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int result = ReadProbePacket(out var packet, cancellationToken);
                if (result == FFAvUtil.AvErrorEof)
                    break;
                if (result < 0)
                {
                    _logger.LogWarning(
                        "Reading a packet while seeking to {Position} failed (error code "
                            + "{ErrorCode}); seeking without the keyframe search",
                        position,
                        result
                    );
                    SeekContainer(position, cancellationToken);
                    return;
                }

                if (packet.StreamIndex == streamIndex)
                    search = search.Read(packet.IsKeyframe, packet.Pts, packet.Dts);
            }

            if (search.Landing is { } landing)
            {
                SeekContainer(landing, cancellationToken);
                return;
            }
        }
    }

    /// <summary>
    /// Whether the opened container says it can be sought: its demuxer has not marked it unseekable,
    /// and its byte stream, where it has one, can be sought by position.
    /// </summary>
    /// <remarks>
    /// <see cref="IMediaSource.IsSeekable"/> says what kind of source was asked for, and is false for
    /// every URI that is not a file. This reads what was opened. A demuxer that seeks by another route,
    /// such as a segmented stream whose playlist came over a connection with no byte ranges, can answer
    /// false here and still seek. A caller that would leave a run it cannot replace errs that way.
    /// </remarks>
    // [[frame-step-adr/D9]]
    internal unsafe bool CanSeek
    {
        get
        {
            if (_disposed || _formatCtx.IsInvalid)
                return false;

            var flags = Unsafe.AsRef<AVFormatContext>((void*)_formatCtx.DangerousGetHandle()).ctx_flags;
            AVIOContext* io = Io;
            return (flags & FFmpegConstants.FormatContextUnseekable) == 0
                && (io == null || (io->seekable & FFmpegConstants.IoSeekableNormal) != 0);
        }
    }

    /// <summary>
    /// The stream whose keyframe <see cref="SeekAsync"/> lands on, or null when there is none.
    /// </summary>
    private unsafe int? KeyframeStream()
    {
        ref AVFormatContext fmtCtx = ref Unsafe.AsRef<AVFormatContext>(
            (void*)_formatCtx.DangerousGetHandle()
        );

        foreach (var video in MediaInfo.VideoStreams)
        {
            if ((uint)video.StreamIndex >= fmtCtx.nb_streams)
                continue;

            // A cover picture is one packet the demuxer hands out again after each seek, not a
            // stream with keyframes to search.
            AVStream* stream = fmtCtx.streams[video.StreamIndex];
            if (
                stream != null
                && stream->discard != AVDiscard.AVDISCARD_ALL
                && (stream->disposition & FFmpegConstants.DispositionAttachedPic) == 0
            )
                return video.StreamIndex;
        }

        return null;
    }

    /// <summary>
    /// Seeks the container to <paramref name="position"/>, on whichever packet it lands on, and
    /// drops what it had read ahead.
    /// </summary>
    private void SeekContainer(TimeSpan position, CancellationToken cancellationToken)
    {
        // Seek using the global time base (stream_index = -1, timestamp in microseconds).
        //
        // The caller's position is media time, which starts at zero; av_seek_frame wants
        // the container's own domain, which need not (#358). Converting back here is the
        // inverse of the shift applied to every packet leaving this session, so a seek to
        // the position a frame reported lands on that frame.
        long timestamp = _origin.ToContainerMicroseconds(position);
        nint ctxPtr = _formatCtx.DangerousGetHandle();
        int result = FFAvFormat.av_seek_frame(
            ctxPtr,
            streamIndex: -1,
            timestamp,
            flags: FFAvFormat.AvseekFlagBackward
        );

        if (result < 0)
        {
            ThrowIfInterrupted(result, cancellationToken, "seeking");
            _logger.LogWarning(
                "Seek failed for position {Position} (error code {ErrorCode})",
                position,
                result
            );
            throw new MediaException(
                $"FFmpeg seek failed with error code {result} for position {position}.",
                result,
                MediaFailureStage.Seek
            );
        }

        // Discard any per-stream packets the demuxer pre-fetched before
        // the seek. Without this, the next av_read_frame can return a
        // stale audio packet whose PTS is well before the seek target —
        // the audio sink then captures that stale PTS as its
        // _baseSourceTime, the master clock starts way behind the post-
        // seek video frames, and PaceUntil hangs waiting for the clock
        // to catch up. Verified repro on a 213 s H.264/AAC clip: seek to 42s,
        // audio's first buffer had PTS ~17.5s (a 24.5 s gap),
        // PaceUntil waited for the clock to advance 24.5 s of realtime
        // before forwarding the first post-seek video frame.
        FFAvFormat.avformat_flush(ctxPtr);
    }

    /// <summary>
    /// Forgets a read the interrupt callback gave up, so the operation about to begin reads from
    /// the source again rather than taking that interrupt for an end or a failure of its own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A read the callback cut short leaves <c>AVERROR_EXIT</c> on the I/O context and marks it at
    /// its end (#709). libavformat answers the next read with that error, or with the end of the
    /// stream where the demuxer checks the mark, and once a seek has cleared the mark, it answers
    /// the read that finds no more data with the old error rather than the end. A packet read after
    /// a cancelled one would fail, and a run after a seek would end in a fault where the source
    /// ended.
    /// </para>
    /// <para>
    /// The interrupt sets both together, and nothing reads past the mark, so an error of
    /// <c>AVERROR_EXIT</c> says the mark is the interrupt's. Any other error, and a real end, are
    /// left as they are.
    /// </para>
    /// <para>
    /// Only the context's own I/O is cleared. A demuxer that reads through I/O contexts of its own,
    /// the segment readers of HLS and DASH or the external references of <c>mov</c>, keeps the
    /// error on those.
    /// </para>
    /// </remarks>
    private unsafe void ForgetInterruptedRead()
    {
        AVIOContext* io = Io;
        if (io == null || io->error != FFAvUtil.AvErrorExit)
            return;

        io->error = 0;
        io->eof_reached = 0;
    }

    /// <summary>The format context's I/O context, or null for a demuxer that has none.</summary>
    private unsafe AVIOContext* Io =>
        Unsafe.AsRef<AVFormatContext>((void*)_formatCtx.DangerousGetHandle()).pb;

    /// <summary>
    /// Gives up a read the interrupt cut short, or one that returned once its token was cancelled,
    /// and returns for any other read, which the caller reports as before.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A read cut short partway through a packet returns the part that arrived, as a packet, and
    /// leaves <c>AVERROR_EXIT</c> on the I/O context; one cut short before any data arrived returns
    /// <c>AVERROR_EXIT</c> itself (#709). Either way the demuxer may have moved past the packet. The
    /// part is unreferenced, and so is a whole packet read as the token was cancelled, and the
    /// session refuses reads until a seek (<see cref="BeginRead"/>).
    /// </para>
    /// <para>
    /// Then the read throws <see cref="OperationCanceledException"/> when
    /// <paramref name="cancellationToken"/> is cancelled, whatever FFmpeg returned, and
    /// <see cref="InvalidOperationException"/> naming <c>AVERROR_EXIT</c> for an interrupt nothing
    /// asked for. A read that ended or failed once the token was cancelled, with no interrupt, also
    /// throws <see cref="OperationCanceledException"/>, and leaves the position as it was.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Reads the next native packet, enforces the interrupt/cancellation protocol (#709), and
    /// classifies the raw <c>av_read_frame</c> return code across every read path (#835).
    /// </summary>
    /// <param name="packetPtr">The <c>AVPacket*</c> to read into.</param>
    /// <param name="cancellationToken">The read's token.</param>
    /// <param name="doing">What the read was for, for the message.</param>
    /// <param name="rawResult">The raw return code from <c>av_read_frame</c>.</param>
    internal DecodingPipeline.DemuxReadResultKind ReadNextNativePacket(
        nint packetPtr,
        CancellationToken cancellationToken,
        string doing,
        out int rawResult
    )
    {
        rawResult = FFAvFormat.av_read_frame(_formatCtx.DangerousGetHandle(), packetPtr);
        ThrowIfReadGivenUp(rawResult, packetPtr, cancellationToken, doing);
        return DecodingPipeline.ClassifyDemuxReadResult(rawResult);
    }

    /// <summary>
    /// Throws if a read was interrupted or cancelled, unreferencing any partial packet and
    /// marking the demuxer position as lost when needed.
    /// </summary>
    private unsafe void ThrowIfReadGivenUp(
        int result,
        nint packet,
        CancellationToken cancellationToken,
        string doing
    )
    {
        AVIOContext* io = Io;
        bool interrupted =
            result == FFAvUtil.AvErrorExit || (io != null && io->error == FFAvUtil.AvErrorExit);
        if (!interrupted && !cancellationToken.IsCancellationRequested)
            return;

        if (result >= 0)
            FFAvCodec.av_packet_unref(packet);
        if (interrupted || result >= 0)
            _positionLost = true;

        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException(
            $"FFmpeg gave up {doing} although the operation was not cancelled (AVERROR_EXIT)."
        );
    }

    /// <summary>
    /// Throws for a native call other than a read that failed because the operation was cancelled
    /// or interrupted, and returns for any other failure, which the caller reports as before.
    /// </summary>
    /// <remarks>
    /// <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> is
    /// cancelled: the interrupt callback gave up the call for it, whatever code FFmpeg passed
    /// back (#709). <see cref="InvalidOperationException"/> for <c>AVERROR_EXIT</c> with the token
    /// not cancelled: an interrupt this operation did not ask for, a fault rather than an end.
    /// </remarks>
    private static void ThrowIfInterrupted(int result, CancellationToken cancellationToken, string doing)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (result == FFAvUtil.AvErrorExit)
        {
            throw new InvalidOperationException(
                $"FFmpeg gave up {doing} although the operation was not cancelled (AVERROR_EXIT)."
            );
        }
    }

    /// <summary>
    /// Marks the stream at <paramref name="streamIndex"/> for full discard at the
    /// demuxer (FFmpeg <c>AVDISCARD_ALL</c>) so <c>av_read_frame</c> skips its
    /// packets (ADR-0059).
    /// </summary>
    /// <param name="streamIndex">Index of the stream within the format context.</param>
    /// <remarks>
    /// <para>
    /// Use this for streams the pipeline has no consumer for. A discarded stream's
    /// packets are dropped by the read loop instead of being copied into managed
    /// memory, counted in <see cref="GetDiagnostics"/>, or routed to a decoder.
    /// This is what keeps an unconsumed audio stream from backpressuring the single
    /// shared demux pump and starving video (ADR-0059): without it, audio packets
    /// pile up in a decoder queue that nothing drains, the pump blocks once that
    /// queue fills, and it stops reading video.
    /// </para>
    /// <para>
    /// Because the flag is set after <c>avformat_find_stream_info</c>, a small
    /// number of packets the probe had already buffered can still be returned on
    /// the first reads; every packet read fresh from the file afterwards is
    /// skipped. Callers that must not feed even those few packets to a decoder
    /// should also skip constructing the stream's decoder (as
    /// <c>SubstrateSession</c> does).
    /// </para>
    /// <para>
    /// The discard flag lives on the <c>AVStream</c> and persists across
    /// <see cref="SeekAsync"/> — once discarded, a stream stays discarded for the
    /// lifetime of the session.
    /// </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">Thrown when the session has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="streamIndex"/> is negative or not a valid stream index.
    /// </exception>
    public unsafe void DiscardStream(int streamIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var use = BeginUse(CancellationToken.None);

        nint ctx = _formatCtx.DangerousGetHandle();
        ref AVFormatContext fmtCtx = ref Unsafe.AsRef<AVFormatContext>((void*)ctx);

        if ((uint)streamIndex >= fmtCtx.nb_streams)
            throw new ArgumentOutOfRangeException(
                nameof(streamIndex),
                streamIndex,
                $"Stream index must be in [0, {fmtCtx.nb_streams})."
            );

        AVStream* stream = fmtCtx.streams[streamIndex];
        if (stream == null)
            return;

        stream->discard = AVDiscard.AVDISCARD_ALL;
        _logger.LogDebug("Stream {StreamIndex} marked AVDISCARD_ALL at the demuxer.", streamIndex);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The owner ends every use first, a demux pump's included (ADR-0086, decision 3.5). In a Debug
    /// build a use still in flight makes this throw <see cref="InvalidOperationException"/> and
    /// free nothing.
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        if (_disposed)
            return ValueTask.CompletedTask;

        _uses.ThrowIfInUse(this);
        _disposed = true;
        _logger.LogDebug("DemuxSession disposing.");

        // Free the reusable packet first (data is already unref'd after each read).
        // av_packet_free is in libavcodec, not libavutil.
        var pkt = _packet;
        if (pkt != nint.Zero)
            FFAvCodec.av_packet_free(ref pkt);

        // Free the format context. FormatContextHandle interrupts any call still blocked in it,
        // calls avformat_close_input, and then frees the interrupt state.
        _formatCtx.Dispose();

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Begins a use of the format context by one operation: counts it in a Debug build, forgets a
    /// read the last operation's cancellation gave up, and has the interrupt callback observe
    /// <paramref name="cancellationToken"/> until the use ends.
    /// </summary>
    /// <remarks>
    /// Call it on the thread that makes the operation's native calls, and dispose the result when
    /// the operation is over. The demux pump begins one for its whole run with the run's token,
    /// since it reads the context directly (<see cref="DecodingPipeline.RunDemuxPumpAsync"/>).
    /// Uses do not overlap: the session is not thread-safe.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The session has been disposed.</exception>
    internal Use BeginUse(CancellationToken cancellationToken)
    {
        _uses.Enter();
        if (_disposed)
        {
            _uses.Exit();
            throw new ObjectDisposedException(nameof(DemuxSession));
        }

        ForgetInterruptedRead();
        var replaced = _interrupt?.Enter(cancellationToken) ?? default;
        return new Use(this, replaced);
    }

    /// <summary>
    /// Begins a use that reads packets: <see cref="BeginUse"/>, refused while a read or a seek
    /// given up partway has not been followed by a seek that completes.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The session has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The demuxer's position is not reliable.</exception>
    internal Use BeginRead(CancellationToken cancellationToken)
    {
        var use = BeginUse(cancellationToken);
        if (_positionLost)
        {
            use.Dispose();
            throw new InvalidOperationException(
                "A read or a seek of this demux session was given up partway (#709), so the "
                    + "demuxer's position is not reliable. Seek before reading on."
            );
        }

        return use;
    }

    /// <summary>One operation's use of the format context, ended by <see cref="Dispose"/>.</summary>
    internal readonly struct Use : IDisposable
    {
        private readonly DemuxSession? _session;
        private readonly CancellationToken _replaced;

        internal Use(DemuxSession session, CancellationToken replaced)
        {
            _session = session;
            _replaced = replaced;
        }

        /// <summary>Restores the token the use replaced, and ends the use.</summary>
        public void Dispose()
        {
            if (_session is null)
                return;
            _session._interrupt?.Exit(_replaced);
            _session._uses.Exit();
        }
    }

    // -------------------------------------------------------------------------
    // Private helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Reads the next packet from the format context.
    /// Returns <see langword="null"/> at end of stream.
    /// </summary>
    private unsafe DemuxPacket? ReadNextPacket(CancellationToken cancellationToken)
    {
        nint ctx = _formatCtx.DangerousGetHandle();

        var kind = ReadNextNativePacket(_packet, cancellationToken, "reading a packet", out int result);

        if (kind == DecodingPipeline.DemuxReadResultKind.EndOfStream)
        {
            // ADR-0034: latch EOF for diagnostics. We use Exchange rather than
            // a plain write so future readers can tell whether EOF was a
            // fresh observation or a repeat (not used today, but the latch
            // semantic is part of the snapshot contract).
            Interlocked.Exchange(ref _endOfStreamReached, 1);
            return null;
        }

        if (kind == DecodingPipeline.DemuxReadResultKind.Malformed)
        {
            FFAvCodec.av_packet_unref(_packet);
            throw new MediaException(
                $"FFmpeg av_read_frame returned unexpected positive code {result}.",
                result,
                MediaFailureStage.DemuxRead
            );
        }

        if (kind == DecodingPipeline.DemuxReadResultKind.Fault)
            throw new MediaException(
                $"FFmpeg av_read_frame failed with error code {result}.",
                result,
                MediaFailureStage.DemuxRead
            );

        try
        {
            var packet = BuildManagedPacket(ctx);
            RecordPacketRead(packet.Data.Length, packet.HasPts ? packet.Pts : (packet.HasDts ? packet.Dts : null));
            return packet;
        }
        finally
        {
            // Unref the packet data. The AVPacket struct itself is reused next call.
            // av_packet_unref is in libavcodec, not libavutil.
            FFAvCodec.av_packet_unref(_packet);
        }
    }

    /// <inheritdoc/>
    public DemuxSessionDiagnosticsSnapshot GetDiagnostics() =>
        new(
            PacketsRead: Interlocked.Read(ref _packetsRead),
            BytesRead: Interlocked.Read(ref _bytesRead),
            SeeksPerformed: Interlocked.Read(ref _seeksPerformed),
            EndOfStreamReached: Volatile.Read(ref _endOfStreamReached) == 1,
            LatestPacketPts: Volatile.Read(ref _latestPacketPtsTicks) is >= 0 and var t ? TimeSpan.FromTicks(t) : null
        );
    /// <summary>Internal hook bumping demux diagnostics counters from direct pump reads (ADR-0034).</summary>
    internal void RecordPacketRead(int packetSizeBytes, TimeSpan? packetPts = null)
    {
        Interlocked.Increment(ref _packetsRead);
        if (packetSizeBytes > 0) Interlocked.Add(ref _bytesRead, packetSizeBytes);
        if (packetPts is { } pts && pts >= TimeSpan.Zero)
        {
            long ticks = pts.Ticks, observed;
            while (ticks > (observed = Volatile.Read(ref _latestPacketPtsTicks)) && Interlocked.CompareExchange(ref _latestPacketPtsTicks, ticks, observed) != observed) { }
        }
    }

    /// <summary>
    /// Internal counter hook called by <c>DecodingPipeline.RunDemuxPumpAsync</c>
    /// when the pump observes EOF from the format context (ADR-0034).
    /// </summary>
    internal void RecordEndOfStream() => Interlocked.Exchange(ref _endOfStreamReached, 1);

    /// <summary>
    /// Copies the current packet's data and metadata into a managed <see cref="DemuxPacket"/>.
    /// Called while <c>_packet</c> still holds valid reference-counted data.
    /// </summary>
    private unsafe DemuxPacket BuildManagedPacket(nint ctx)
    {
        ref AVPacket pkt = ref Unsafe.AsRef<AVPacket>((void*)_packet);

        long rawPts = pkt.pts;
        long rawDts = pkt.dts;
        int streamIndex = pkt.stream_index;
        int flags = pkt.flags;
        int size = pkt.size;
        byte* dataPtr = pkt.data;
        long rawDuration = pkt.duration;

        bool isKeyFrame = (flags & FFmpegConstants.PktFlagKey) != 0;

        // Read the stream's time base to normalize timestamps.
        GetStreamTimeBase(ctx, streamIndex, out int timeBaseNum, out int timeBaseDen);

        TimeSpan? pts = ToMediaTime(rawPts, timeBaseNum, timeBaseDen);
        TimeSpan? dts = ToMediaTime(rawDts, timeBaseNum, timeBaseDen);
        TimeSpan duration =
            rawDuration > 0
                ? RescaleToTimeSpan(rawDuration, timeBaseNum, timeBaseDen)
                : TimeSpan.Zero;

        // Copy packet data into a managed byte array.
        // This satisfies ADR-0005: no native pointers escape this layer.
        byte[] data;
        if (size > 0 && dataPtr != null)
        {
            data = new byte[size];
            new ReadOnlySpan<byte>(dataPtr, size).CopyTo(data);
        }
        else
        {
            data = [];
        }

        return new DemuxPacket(
            streamIndex: streamIndex,
            pts: pts ?? TimeSpan.Zero,
            hasPts: pts is not null,
            dts: dts ?? TimeSpan.Zero,
            hasDts: dts is not null,
            duration: duration,
            data: data,
            isKeyFrame: isKeyFrame
        );
    }

    /// <summary>
    /// Converts a timestamp in a stream's time base to media time, or null when it is
    /// <c>AV_NOPTS_VALUE</c>.
    /// </summary>
    /// <remarks>
    /// Media time, not container time (#358): a packet's timestamps are on the same scale as
    /// the positions the rest of the API takes and reports.
    /// </remarks>
    private TimeSpan? ToMediaTime(long rawTimestamp, int timeBaseNum, int timeBaseDen) =>
        ToMediaTimestamp(rawTimestamp, timeBaseNum, timeBaseDen) is { } media
            ? RescaleToTimeSpan(media, timeBaseNum, timeBaseDen)
            : null;

    /// <summary>
    /// As <see cref="ToMediaTime"/>, at the precision of a decoded frame's time.
    /// </summary>
    /// <remarks>
    /// A seek to the time a frame reported is compared with these. Placed any finer, a keyframe
    /// could present after its own frame, and the search would go back one group of pictures too
    /// far.
    /// </remarks>
    private TimeSpan? ToFrameTime(long rawTimestamp, int timeBaseNum, int timeBaseDen) =>
        ToMediaTimestamp(rawTimestamp, timeBaseNum, timeBaseDen) is { } media
            ? FrameTime.FromTimestamp(media, timeBaseNum, timeBaseDen) // [[frame-step-adr/D3]]
            : null;

    private long? ToMediaTimestamp(long rawTimestamp, int timeBaseNum, int timeBaseDen) =>
        rawTimestamp == FFAvUtil.AvNoPtsValue
            ? null
            : MediaTimeOrigin.ToMediaTimestamp(
                rawTimestamp,
                hasTimestamp: true,
                _origin.InStreamUnits(timeBaseNum, timeBaseDen)
            );

    /// <summary>What a keyframe search reads of one packet.</summary>
    private readonly record struct ProbePacket(
        int StreamIndex,
        bool IsKeyframe,
        TimeSpan? Pts,
        TimeSpan? Dts
    );

    /// <summary>
    /// Reads the next packet's stream, keyframe flag and times for a keyframe search, without
    /// copying its data or counting it in the diagnostics.
    /// </summary>
    /// <returns>0 for a packet, <c>AVERROR_EOF</c> at the end, or another negative FFmpeg error code.</returns>
    /// <exception cref="OperationCanceledException">The seek's token was cancelled.</exception>
    /// <exception cref="InvalidOperationException">FFmpeg gave up the read with nothing cancelled.</exception>
    private unsafe int ReadProbePacket(out ProbePacket packet, CancellationToken cancellationToken)
    {
        packet = default;
        nint ctx = _formatCtx.DangerousGetHandle();

        var kind = ReadNextNativePacket(_packet, cancellationToken, "reading a packet while seeking", out int result);
        if (kind == DecodingPipeline.DemuxReadResultKind.Malformed)
        {
            FFAvCodec.av_packet_unref(_packet);
            throw new MediaException(
                $"FFmpeg av_read_frame returned unexpected positive code {result} while seeking.",
                result,
                MediaFailureStage.DemuxRead
            );
        }
        if (kind != DecodingPipeline.DemuxReadResultKind.PacketAvailable)
            return result;

        try
        {
            ref AVPacket pkt = ref Unsafe.AsRef<AVPacket>((void*)_packet);
            GetStreamTimeBase(ctx, pkt.stream_index, out int timeBaseNum, out int timeBaseDen);
            packet = new ProbePacket(
                pkt.stream_index,
                (pkt.flags & FFmpegConstants.PktFlagKey) != 0,
                ToFrameTime(pkt.pts, timeBaseNum, timeBaseDen),
                ToFrameTime(pkt.dts, timeBaseNum, timeBaseDen)
            );
            return 0;
        }
        finally
        {
            FFAvCodec.av_packet_unref(_packet);
        }
    }

    /// <summary>
    /// Reads the <c>time_base</c> of the stream at <paramref name="streamIndex"/> from
    /// the format context's stream array.
    /// </summary>
    private static unsafe void GetStreamTimeBase(
        nint ctx,
        int streamIndex,
        out int num,
        out int den
    )
    {
        ref AVFormatContext fmtCtx = ref Unsafe.AsRef<AVFormatContext>((void*)ctx);

        uint nbStreams = fmtCtx.nb_streams;

        if ((uint)streamIndex >= nbStreams)
        {
            // Defensive fallback: use AV_TIME_BASE (1/1000000) so timestamps are in microseconds.
            num = 1;
            den = FFAvUtil.AvTimeBase;
            return;
        }

        // streams is AVStream** — an array of pointers to AVStream.
        AVStream* stream = fmtCtx.streams[streamIndex];

        num = stream->time_base.num;
        den = stream->time_base.den;

        // Guard against degenerate time bases (denominator must be > 0).
        if (den <= 0)
        {
            num = 1;
            den = FFAvUtil.AvTimeBase;
        }
    }

    /// <summary>
    /// Converts an FFmpeg timestamp in stream time base units to a .NET
    /// <see cref="TimeSpan"/> (1 tick = 100 ns = 10^-7 s).
    /// </summary>
    /// <remarks>
    /// The conversion is:
    ///   ticks = timestamp * timeBaseNum * TimeSpan.TicksPerSecond / timeBaseDen
    ///
    /// Intermediate multiplication uses <see cref="long"/> arithmetic. For typical
    /// time bases (1/90000, 1/44100, etc.) this will not overflow for media files
    /// with durations under ~29 years.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static TimeSpan RescaleToTimeSpan(long timestamp, int timeBaseNum, int timeBaseDen)
    {
        if (timeBaseDen <= 0)
            return TimeSpan.Zero;

        Int128 ticks = (Int128)timestamp * timeBaseNum * TimeSpan.TicksPerSecond / timeBaseDen;
        return TimeSpan.FromTicks((long)Int128.Clamp(ticks, long.MinValue, long.MaxValue));
    }

    /// <summary>
    /// Builds a <see cref="MediaInfo"/> from an opened <c>AVFormatContext*</c>.
    /// Called by <see cref="DemuxSessionFactory"/> after a successful open.
    /// </summary>
    /// <param name="ctx">The raw <c>AVFormatContext*</c> pointer.</param>
    /// <returns>A fully populated <see cref="MediaInfo"/> instance.</returns>
    internal static unsafe MediaInfo BuildMediaInfo(nint ctx)
    {
        ref AVFormatContext fmtCtx = ref Unsafe.AsRef<AVFormatContext>((void*)ctx);

        // Duration is in AV_TIME_BASE (microseconds).
        long rawDuration = fmtCtx.duration;
        TimeSpan duration =
            rawDuration > 0 ? TimeSpan.FromMicroseconds(rawDuration) : TimeSpan.Zero;

        uint nbStreams = fmtCtx.nb_streams;
        AVStream** streamsArr = fmtCtx.streams;

        var videoStreams = new List<VideoStreamInfo>();
        var audioStreams = new List<AudioStreamInfo>();

        for (uint i = 0; i < nbStreams; i++)
        {
            AVStream* stream = streamsArr[i];
            if (stream == null)
                continue;

            int streamIdx = stream->index;

            AVCodecParameters* codecPar = stream->codecpar;
            if (codecPar == null)
                continue;

            int mediaType = (int)codecPar->codec_type;
            int codecId = (int)codecPar->codec_id;

            string codecName = FFAvCodec.avcodec_get_name(codecId);

            if (mediaType == FFAvUtil.AvMediaTypeVideo)
            {
                int width = codecPar->width;
                int height = codecPar->height;

                int fpsNum = stream->avg_frame_rate.num;
                int fpsDen = stream->avg_frame_rate.den;
                double fps = fpsDen > 0 ? (double)fpsNum / fpsDen : 0.0;

                var codecParameters = new AvCodecParAccessor((nint)codecPar);
                videoStreams.Add(
                    new VideoStreamInfo(streamIdx, codecName, width, height, fps)
                    {
                        // A frame can carry another pixel shape; this is the stream's (#542).
                        SampleAspectRatio = DisplayGeometry.Resolve(
                            (stream->sample_aspect_ratio.num, stream->sample_aspect_ratio.den),
                            codecParameters.SampleAspectRatio),
                        Rotation = DisplayGeometry.RotationOf(codecParameters.DisplayRotationDegrees),
                        // An item whose video is one of these holds on a paused seek. [[frame-step-adr/D1]]
                        IsAttachedPicture =
                            (stream->disposition & FFmpegConstants.DispositionAttachedPic) != 0,
                    }
                );
            }
            else if (mediaType == FFAvUtil.AvMediaTypeAudio)
            {
                int sampleRate = codecPar->sample_rate;
                int channels = codecPar->ch_layout.nb_channels;

                audioStreams.Add(new AudioStreamInfo(streamIdx, codecName, sampleRate, channels));
            }
            // Other stream types (subtitle, data, etc.) are not surfaced in Phase 02.
        }

        // The demuxer's short name, as ffprobe prints format_name. iformat is set by a
        // successful avformat_open_input, which is the only way here.
        AVInputFormat* inputFormat = fmtCtx.iformat;
        string containerName =
            (inputFormat is null ? null : Marshal.PtrToStringUTF8((nint)inputFormat->name))
            ?? "unknown";

        return new MediaInfo(containerName, duration, videoStreams, audioStreams);
    }
}

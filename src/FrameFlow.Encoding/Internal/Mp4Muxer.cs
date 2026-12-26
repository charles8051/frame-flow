// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding;
using FrameFlow.Encoding.Core;
using FrameFlow.Media;
using FrameFlow.Native.Interop;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Encoding.Internal;

/// <summary>
/// libavformat-backed MP4 muxer (ADR-0040). Writes a single video stream of
/// <see cref="EncodedPacket"/>s into an MP4 (MPEG-4 Part 14) container — the
/// mux mirror of <c>FrameFlow.Decoding.DemuxSession</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Native ownership (ADR-0005).</b> Owns the output
/// <c>AVFormatContext</c> (<see cref="OutputFormatContextHandle"/>, which also
/// closes the AVIO file on release) and one reusable write
/// <c>AVPacket</c>. The video stream's codec parameters — including the H.264
/// SPS/PPS <c>extradata</c> the MP4 <c>avcC</c> box requires — are copied from
/// the encoder's open codec context via <c>avcodec_parameters_from_context</c>.
/// </para>
/// <para>
/// <b>Timestamps.</b> Each packet's PTS/DTS/duration arrive in the encoder's
/// time base and are rescaled into the stream's time base (which the muxer
/// fixes during <c>avformat_write_header</c>) before
/// <c>av_interleaved_write_frame</c>.
/// </para>
/// <para>
/// <b>Threading.</b> Not thread-safe; a single caller sequences
/// <see cref="StartAsync"/> → <see cref="WriteAsync(EncodedPacket, CancellationToken)"/> → <see cref="CompleteAsync"/>.
/// </para>
/// </remarks>
internal sealed class Mp4Muxer : IMuxer
{
    private readonly string _path;
    private readonly ILogger _logger;

    private OutputFormatContextHandle? _fmtCtx;
    private PacketHandle? _writePacket;
    private readonly List<MuxStreamState> _streams = [];

    private bool _started;
    private bool _completed;
    private bool _disposed;

    private sealed class MuxStreamState(nint streamPtr, int outputIndex, int srcTbNum, int srcTbDen)
    {
        public nint StreamPtr { get; } = streamPtr;
        public int OutputIndex { get; } = outputIndex;
        public int SrcTbNum { get; } = srcTbNum;
        public int SrcTbDen { get; } = srcTbDen;
        public int DstTbNum { get; set; }
        public int DstTbDen { get; set; }
        public RemuxStreamState RemuxState { get; set; }
    }

    internal Mp4Muxer(string path, ILoggerFactory? loggerFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _logger = loggerFactory?.CreateLogger<Mp4Muxer>() ?? NullLogger<Mp4Muxer>.Instance;

        int rc = FFAvFormat.avformat_alloc_output_context2(
            out nint ctxPtr,
            nint.Zero,
            "mp4",
            _path
        );
        if (rc < 0 || ctxPtr == nint.Zero)
            throw new InvalidOperationException(
                $"avformat_alloc_output_context2 failed for '{_path}' (mp4): AVERROR {rc}."
            );
        _fmtCtx = new OutputFormatContextHandle(ctxPtr);
    }

    /// <inheritdoc/>
    public int AddVideoStream(IVideoEncoder encoder)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(encoder);
        if (_started)
            throw new InvalidOperationException("Cannot add a stream after the muxer has started.");
        if (!encoder.IsOpen || encoder is not INativeVideoEncoder native)
            throw new InvalidOperationException(
                "The encoder must be open (have encoded at least one frame) before it is added "
                    + "to the muxer, so its codec parameters and extradata are available."
            );

        nint ctxPtr = _fmtCtx!.DangerousGetHandle();
        nint streamPtr = FFAvFormat.avformat_new_stream(ctxPtr, nint.Zero);
        if (streamPtr == nint.Zero)
            throw new InvalidOperationException("avformat_new_stream failed.");

        var stream = new AvStreamWriter(streamPtr);
        int rc = FFAvCodec.avcodec_parameters_from_context(
            stream.CodecPar,
            native.CodecContext.DangerousGetHandle()
        );
        if (rc < 0)
            throw new InvalidOperationException(
                $"avcodec_parameters_from_context failed: AVERROR {rc}."
            );

        // Hint the stream time base to the encoder's; the muxer may override
        // it during avformat_write_header (we re-read it afterwards).
        stream.SetTimeBase(native.TimeBaseNumerator, native.TimeBaseDenominator);

        _streams.Add(new MuxStreamState(streamPtr, stream.Index, native.TimeBaseNumerator, native.TimeBaseDenominator));
        return stream.Index;
    }

    /// <inheritdoc/>
    public int AddStreamCopy(IDemuxSession source, int sourceStreamIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(source);
        if (_started)
            throw new InvalidOperationException("Cannot add a stream after the muxer has started.");
        if (source is not DemuxSession concrete)
        {
            throw new NotSupportedException(
                $"Stream copy requires a {nameof(DemuxSession)} exposing native codec parameters; got {source.GetType().Name}."
            );
        }

        var srcFmt = new AvFormatContextAccessor(concrete.FormatContextPtr);
        if ((uint)sourceStreamIndex >= srcFmt.NbStreams)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sourceStreamIndex),
                sourceStreamIndex,
                $"Source stream index must be between 0 and {srcFmt.NbStreams - 1}."
            );
        }

        var srcStream = new AvStreamAccessor(srcFmt.GetStream(sourceStreamIndex));
        nint ctxPtr = _fmtCtx!.DangerousGetHandle();
        nint dstStreamPtr = FFAvFormat.avformat_new_stream(ctxPtr, nint.Zero);
        if (dstStreamPtr == nint.Zero)
            throw new InvalidOperationException("avformat_new_stream failed.");

        var dstStream = new AvStreamWriter(dstStreamPtr);
        int rc = FFAvCodec.avcodec_parameters_copy(dstStream.CodecPar, srcStream.CodecPar);
        if (rc < 0)
            throw new InvalidOperationException(
                $"avcodec_parameters_copy failed for stream {sourceStreamIndex}: AVERROR {rc}."
            );

        dstStream.ClearCodecTag();
        dstStream.SetTimeBase(srcStream.TimeBaseNum, srcStream.TimeBaseDen);

        _streams.Add(new MuxStreamState(dstStreamPtr, dstStream.Index, srcStream.TimeBaseNum, srcStream.TimeBaseDen));
        return dstStream.Index;
    }

    /// <inheritdoc/>
    public ValueTask StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started)
            throw new InvalidOperationException("Muxer already started.");
        if (_streams.Count == 0)
            throw new InvalidOperationException("Add a stream before starting the muxer.");
        ct.ThrowIfCancellationRequested();

        nint ctxPtr = _fmtCtx!.DangerousGetHandle();
        var fmt = new AvOutputFormatContextAccessor(ctxPtr);

        // Open the output file unless the muxer manages its own I/O (mp4 does not).
        if ((fmt.OutputFormatFlags & FFAvFormat.AvfmtNoFile) == 0)
        {
            nint pb = nint.Zero;
            int openRc = FFAvFormat.avio_open(ref pb, _path, FFAvFormat.AvioFlagWrite);
            if (openRc < 0)
                throw new InvalidOperationException(
                    $"avio_open failed for '{_path}': AVERROR {openRc}."
                );
            fmt.Pb = pb;
        }

        int headerRc = FFAvFormat.avformat_write_header(ctxPtr, nint.Zero);
        if (headerRc < 0)
            throw new InvalidOperationException(
                $"avformat_write_header failed: AVERROR {headerRc}."
            );

        // The muxer may have rewritten each stream time base; re-read them as the
        // authoritative target for packet rescaling.
        foreach (var state in _streams)
        {
            var stream = new AvStreamWriter(state.StreamPtr);
            state.DstTbNum = stream.TimeBaseNum;
            state.DstTbDen = stream.TimeBaseDen;
        }

        nint pktPtr = FFAvCodec.av_packet_alloc();
        if (pktPtr == nint.Zero)
            throw new InvalidOperationException("av_packet_alloc failed for the muxer write packet.");
        _writePacket = new PacketHandle(pktPtr);

        _started = true;
        LogStarted(_logger, _path, _streams[0].DstTbNum, _streams[0].DstTbDen);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask WriteAsync(EncodedPacket packet, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(packet);
        if (!_started)
            throw new InvalidOperationException("Call StartAsync before writing packets.");
        if (_completed)
            throw new InvalidOperationException("Cannot write after CompleteAsync.");
        ct.ThrowIfCancellationRequested();

        WritePacketCore(packet);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask WriteAsync(
        DemuxPacket packet,
        int outputStreamIndex,
        TimeSpan? timestampOffset = null,
        CancellationToken ct = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(packet);
        if (!_started)
            throw new InvalidOperationException("Call StartAsync before writing packets.");
        if (_completed)
            throw new InvalidOperationException("Cannot write after CompleteAsync.");
        if ((uint)outputStreamIndex >= (uint)_streams.Count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(outputStreamIndex),
                outputStreamIndex,
                $"Output stream index must be between 0 and {_streams.Count - 1}."
            );
        }
        ct.ThrowIfCancellationRequested();

        var state = _streams[outputStreamIndex];
        var (nextState, ts) = RemuxTimestampRebaser.RebasePacket(
            state.RemuxState,
            packet.Pts,
            packet.HasPts,
            packet.Dts,
            packet.HasDts,
            packet.Duration,
            timestampOffset ?? TimeSpan.Zero,
            state.DstTbNum,
            state.DstTbDen,
            FFAvUtil.AvNoPtsValue
        );
        state.RemuxState = nextState;

        WriteRawPacket(
            packet.Data,
            state.OutputIndex,
            ts.Pts,
            ts.Dts,
            ts.Duration,
            packet.IsKeyFrame
        );
        return ValueTask.CompletedTask;
    }

    private void WritePacketCore(EncodedPacket packet)
    {
        if ((uint)packet.StreamIndex >= (uint)_streams.Count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(packet),
                packet.StreamIndex,
                $"Packet stream index must be between 0 and {_streams.Count - 1}."
            );
        }

        var state = _streams[packet.StreamIndex];
        long pts = RescaleTimestamp(packet.Pts, state.SrcTbNum, state.SrcTbDen, state.DstTbNum, state.DstTbDen);
        long dts = RescaleTimestamp(packet.Dts, state.SrcTbNum, state.SrcTbDen, state.DstTbNum, state.DstTbDen);
        long dur = packet.Duration > 0
            ? RescaleTimestamp(packet.Duration, state.SrcTbNum, state.SrcTbDen, state.DstTbNum, state.DstTbDen)
            : 0;

        WriteRawPacket(packet.Data.Span, state.OutputIndex, pts, dts, dur, packet.IsKeyFrame);
    }

    private void WriteRawPacket(
        ReadOnlySpan<byte> data,
        int streamIndex,
        long pts,
        long dts,
        long duration,
        bool isKeyFrame
    )
    {
        nint ctxPtr = _fmtCtx!.DangerousGetHandle();
        nint pktPtr = _writePacket!.DangerousGetHandle();

        FFAvCodec.av_packet_unref(pktPtr);
        int allocRc = FFAvCodec.av_new_packet(pktPtr, data.Length);
        if (allocRc < 0)
            throw new InvalidOperationException($"av_new_packet failed: AVERROR {allocRc}.");

        var pkt = new AvEncodedPacketAccessor(pktPtr);
        pkt.WriteData(data);
        pkt.StreamIndex = streamIndex;
        pkt.Pts = pts;
        pkt.Dts = dts;
        pkt.Duration = duration;
        if (isKeyFrame)
            pkt.Flags |= FFmpegConstants.PktFlagKey;

        int writeRc = FFAvFormat.av_interleaved_write_frame(ctxPtr, pktPtr);
        // av_interleaved_write_frame consumes the packet's buffer ref; reset
        // the struct for reuse regardless of outcome.
        FFAvCodec.av_packet_unref(pktPtr);
        if (writeRc < 0)
            throw new InvalidOperationException(
                $"av_interleaved_write_frame failed: AVERROR {writeRc}."
            );
    }

    /// <summary>
    /// Rescales a timestamp from the source time base to the destination time base
    /// using 128-bit integer arithmetic with symmetric round-half-away-from-zero.
    /// </summary>
    internal static long RescaleTimestamp(long ts, int srcNum, int srcDen, int dstNum, int dstDen) =>
        RemuxTimestampRebaser.RescaleTimestamp(ts, srcNum, srcDen, dstNum, dstDen, FFAvUtil.AvNoPtsValue);

    /// <inheritdoc/>
    public ValueTask CompleteAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_started || _completed)
            return ValueTask.CompletedTask;
        ct.ThrowIfCancellationRequested();

        Finalize(throwOnError: true);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Writes the trailer and closes the AVIO file. Shared by
    /// <see cref="CompleteAsync"/> (which surfaces errors) and
    /// <see cref="DisposeAsync"/> (best-effort finalization of an aborted clip).
    /// </summary>
    private void Finalize(bool throwOnError)
    {
        _completed = true;
        nint ctxPtr = _fmtCtx!.DangerousGetHandle();

        int trailerRc = FFAvFormat.av_write_trailer(ctxPtr);
        if (trailerRc < 0 && throwOnError)
            throw new InvalidOperationException($"av_write_trailer failed: AVERROR {trailerRc}.");

        // Close the AVIO file now and null pb so the handle's release path
        // doesn't double-close.
        var fmt = new AvOutputFormatContextAccessor(ctxPtr);
        if ((fmt.OutputFormatFlags & FFAvFormat.AvfmtNoFile) == 0)
        {
            nint pb = fmt.Pb;
            if (pb != nint.Zero)
            {
                FFAvFormat.avio_closep(ref pb);
                fmt.Pb = pb; // now nint.Zero
            }
        }

        LogCompleted(_logger, _path);
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        if (_disposed)
            return ValueTask.CompletedTask;
        _disposed = true;

        // Finalize an aborted clip best-effort so the file is at least a valid
        // (if short) MP4 rather than a headerless fragment.
        if (_started && !_completed)
        {
            try
            {
                Finalize(throwOnError: false);
            }
            catch
            {
                // Best-effort; teardown must not throw.
            }
        }

        _writePacket?.Dispose();
        _fmtCtx?.Dispose(); // closes AVIO (if still open) and frees the context
        return ValueTask.CompletedTask;
    }

    // ─────────────────────────────────────────────────────────────────
    // Logging (ADR-0010)
    // ─────────────────────────────────────────────────────────────────

    private static readonly Action<ILogger, string, int, int, Exception?> _logStarted =
        LoggerMessage.Define<string, int, int>(
            LogLevel.Debug,
            new EventId(1, nameof(LogStarted)),
            "MP4 muxer started: path={Path} streamTimeBase={TbNum}/{TbDen}"
        );

    private static readonly Action<ILogger, string, Exception?> _logCompleted =
        LoggerMessage.Define<string>(
            LogLevel.Debug,
            new EventId(2, nameof(LogCompleted)),
            "MP4 muxer completed: path={Path}"
        );

    private static void LogStarted(ILogger logger, string path, int tbNum, int tbDen) =>
        _logStarted(logger, path, tbNum, tbDen, null);

    private static void LogCompleted(ILogger logger, string path) =>
        _logCompleted(logger, path, null);
}

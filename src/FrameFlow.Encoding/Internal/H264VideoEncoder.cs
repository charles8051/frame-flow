// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers;
using System.Runtime.InteropServices;
using FrameFlow.Encoding.Core;
using FrameFlow.Media;
using FrameFlow.Media.Diagnostics;
using FrameFlow.Native.Interop;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Encoding.Internal;

/// <summary>
/// libavcodec-backed H.264 video encoder (ADR-0040). Accepts decoded BGRA32
/// <see cref="IVideoFrame"/>s, converts them to limited-range BT.709 YUV420P via
/// <c>sws_scale</c>, tags the stream as such, and produces <see cref="EncodedPacket"/>s
/// via the <c>avcodec_send_frame</c> / <c>avcodec_receive_packet</c> loop — the encode
/// mirror of <c>FrameFlow.Decoding.VideoDecoder</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Native ownership (ADR-0005).</b> Owns, for its lifetime: the
/// <c>AVCodecContext</c> (<see cref="CodecContextHandle"/>), one reusable
/// YUV420P source <c>AVFrame</c> (<see cref="FrameHandle"/>), one reusable
/// receive <c>AVPacket</c> (<see cref="PacketHandle"/>), and the BGRA→YUV420P
/// <c>SwsContext</c> (<see cref="SwsContextHandle"/>). All are released in
/// <see cref="Dispose"/>. No native pointer escapes this type; encoded payloads
/// cross the boundary as managed <see cref="EncodedPacket"/> byte copies.
/// </para>
/// <para>
/// <b>Lazy open.</b> The codec context opens on the first
/// <see cref="Encode"/>, taking geometry from
/// <see cref="H264EncoderOptions"/> when specified, otherwise from the first
/// frame (rounded down to even dimensions, which H.264 4:2:0 requires).
/// </para>
/// <para>
/// <b>Threading.</b> Not thread-safe; a single caller drives
/// <see cref="Encode"/> / <see cref="Flush"/> in sequence.
/// </para>
/// </remarks>
internal sealed class H264VideoEncoder : IVideoEncoder, INativeVideoEncoder, IEncodeCodec<EncodedPacket>
{
    private readonly H264EncoderOptions _options;

    /// <summary>
    /// What <see cref="Info"/> reports for the codec before <c>Open</c> has run and no
    /// name was pinned. Deliberately not a valid encoder name: the alternative is naming
    /// a candidate that may not be the one that resolves.
    /// </summary>
    /// <remarks>
    /// <see cref="EncoderInfo"/> is only meaningful after the first frame either way —
    /// the coded dimensions are 0 until <c>Open</c> infers them from that frame.
    /// </remarks>
    internal const string NotYetResolved = "(not yet resolved)";

    // The encoder Open actually found. Null until Open runs.
    private string? _resolvedEncoderName;
    private readonly ILogger _logger;

    private CodecContextHandle? _codecCtx;
    private FrameHandle? _frame;
    private PacketHandle? _packet;
    private SwsContextHandle? _sws;

    private int _codedWidth;
    private int _codedHeight;
    private int _sourceWidth;
    private int _sourceHeight;
    private long _nextPts;
    private long _nextOutputPts;
    private bool _opened;
    private bool _flushed;
    private bool _disposed;

    // The frame pointer the protocol's SendInput should hand to avcodec_send_frame:
    // the filled source frame for a normal encode, or nint.Zero for the flush. Set
    // immediately before EncodeDriver.Run cranks the (synchronous, single-input) machine.
    private nint _pendingSendFrame;

    internal H264VideoEncoder(H264EncoderOptions options, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _logger =
            loggerFactory?.CreateLogger<H264VideoEncoder>()
            ?? NullLogger<H264VideoEncoder>.Instance;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Meaningful after the first frame has been encoded. Before that the coded
    /// dimensions are 0 (they are inferred from that frame), and the codec name is the
    /// pinned <see cref="H264EncoderOptions.EncoderName"/> if there is one, otherwise
    /// <see cref="NotYetResolved"/> — resolution needs the loaded FFmpeg, which is not
    /// consulted until <c>Open</c>.
    /// </remarks>
    public EncoderInfo Info =>
        new(
            _resolvedEncoderName ?? _options.EncoderName ?? NotYetResolved,
            _codedWidth,
            _codedHeight,
            _options.FrameRateNumerator,
            _options.FrameRateDenominator
        );

    /// <inheritdoc/>
    public bool IsOpen => _opened;

    /// <inheritdoc/>
    CodecContextHandle INativeVideoEncoder.CodecContext =>
        _codecCtx ?? throw new InvalidOperationException("Encoder is not open.");

    /// <inheritdoc/>
    int INativeVideoEncoder.TimeBaseNumerator => _options.FrameRateDenominator;

    /// <inheritdoc/>
    int INativeVideoEncoder.TimeBaseDenominator => _options.FrameRateNumerator;

    /// <inheritdoc/>
    public IReadOnlyList<EncodedPacket> Encode(IVideoFrame frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(frame);
        if (_flushed)
            throw new InvalidOperationException("Cannot encode after Flush().");

        if (frame.Format != PixelFormat.Bgra32)
        {
            throw new NotSupportedException(
                $"H264VideoEncoder requires PixelFormat.Bgra32 frames, received {frame.Format}."
            );
        }

        CpuFrameData cpu =
            frame.AsCpu()
            ?? throw new NotSupportedException(
                $"H264VideoEncoder requires CPU-resident Bgra32 frames, received {frame.MemoryDomain}."
            );

        if (!_opened)
            Open(cpu.Width, cpu.Height);

        if (cpu.Width != _sourceWidth || cpu.Height != _sourceHeight)
        {
            throw new InvalidOperationException(
                $"Frame geometry changed mid-stream: encoder opened for "
                    + $"{_sourceWidth}x{_sourceHeight} but received {cpu.Width}x{cpu.Height}. "
                    + "Resize frames to a constant size before encoding."
            );
        }

        var output = new List<EncodedPacket>(1);
        FillSourceFrame(cpu);
        _pendingSendFrame = _frame!.DangerousGetHandle();
        EncodeDriver.Run(this, output);
        return output;
    }

    /// <inheritdoc/>
    public IReadOnlyList<EncodedPacket> Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_opened || _flushed)
            return [];

        _flushed = true;
        var output = new List<EncodedPacket>();
        // A null frame signals end-of-stream; the machine drains to AVERROR_EOF.
        _pendingSendFrame = nint.Zero;
        EncodeDriver.Run(this, output);
        return output;
    }

    // ─────────────────────────────────────────────────────────────────
    // Open
    // ─────────────────────────────────────────────────────────────────

    private void Open(int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
            throw new InvalidOperationException(
                $"Cannot open encoder for non-positive geometry {sourceWidth}x{sourceHeight}."
            );

        _sourceWidth = sourceWidth;
        _sourceHeight = sourceHeight;

        // Coded dimensions: explicit option override, else source. H.264 4:2:0
        // requires even dimensions — round down.
        int wanted = _options.Width > 0 ? _options.Width : sourceWidth;
        int wantedH = _options.Height > 0 ? _options.Height : sourceHeight;
        _codedWidth = wanted & ~1;
        _codedHeight = wantedH & ~1;
        if (_codedWidth <= 0 || _codedHeight <= 0)
            throw new InvalidOperationException(
                $"Coded dimensions {_codedWidth}x{_codedHeight} are invalid after even-rounding."
            );

        nint codec = ResolveEncoder(out var resolvedName);
        _resolvedEncoderName = resolvedName;

        nint ctxPtr = FFAvCodec.avcodec_alloc_context3(codec);
        if (ctxPtr == nint.Zero)
            throw new InvalidOperationException("avcodec_alloc_context3 failed (out of memory).");
        _codecCtx = new CodecContextHandle(ctxPtr);

        var writer = new AvCodecContextWriter(ctxPtr);
        writer.Width = _codedWidth;
        writer.Height = _codedHeight;
        writer.PixelFormat = FFSwScale.AvPixFmtYuv420P;
        writer.BitRate = _options.BitRate;
        writer.GopSize = _options.GopSize;
        writer.MaxBFrames = 0; // libopenh264 has no B-frame support.
        writer.ColorRange = 1; // AVCOL_RANGE_MPEG — matches swscale's limited-range YUV default.
        // BT.709, as the conversion below writes it. A stream that signals nothing decodes as
        // BT.709 too (#796), but a tag reaches players that guess otherwise.
        writer.ColorSpace = 1; // AVCOL_SPC_BT709
        writer.ColorPrimaries = 1; // AVCOL_PRI_BT709
        writer.ColorTransfer = 1; // AVCOL_TRC_BT709
        writer.SetTimeBase(_options.FrameRateDenominator, _options.FrameRateNumerator);
        writer.SetFrameRate(_options.FrameRateNumerator, _options.FrameRateDenominator);
        // MP4 requires global headers (SPS/PPS in extradata, not in-band).
        writer.AddFlags(FFAvCodec.AvCodecFlagGlobalHeader);

        int openRc = FFAvCodec.avcodec_open2(ctxPtr, codec, nint.Zero);
        if (openRc < 0)
            throw new InvalidOperationException(
                $"avcodec_open2 failed for '{_resolvedEncoderName}': {DescribeError(openRc)}"
            );

        // (resolver lives below Open; see ResolveEncoder)

        // Reusable YUV420P source frame, buffer-allocated to the coded geometry.
        nint framePtr = FFAvUtil.av_frame_alloc();
        if (framePtr == nint.Zero)
            throw new InvalidOperationException("av_frame_alloc failed (out of memory).");
        _frame = new FrameHandle(framePtr);
        var frameWriter = new AvFrameWriter(framePtr);
        frameWriter.Format = FFSwScale.AvPixFmtYuv420P;
        frameWriter.Width = _codedWidth;
        frameWriter.Height = _codedHeight;
        int bufRc = FFAvUtil.av_frame_get_buffer(framePtr, 0);
        if (bufRc < 0)
            throw new InvalidOperationException(
                $"av_frame_get_buffer failed: {DescribeError(bufRc)}"
            );

        // Reusable receive packet.
        nint pktPtr = FFAvCodec.av_packet_alloc();
        if (pktPtr == nint.Zero)
            throw new InvalidOperationException("av_packet_alloc failed (out of memory).");
        _packet = new PacketHandle(pktPtr);

        // BGRA32 → YUV420P conversion context (source geometry → coded geometry).
        nint swsPtr = FFSwScale.sws_getContext(
            _sourceWidth,
            _sourceHeight,
            FFSwScale.AvPixFmtBgra,
            _codedWidth,
            _codedHeight,
            FFSwScale.AvPixFmtYuv420P,
            FFSwScale.SwsBilinear,
            nint.Zero,
            nint.Zero,
            nint.Zero
        );
        if (swsPtr == nint.Zero)
            throw new InvalidOperationException("sws_getContext (BGRA→YUV420P) failed.");
        _sws = new SwsContextHandle(swsPtr);

        // BT.709 into limited range, in place of the BT.601 sws_getContext starts with. The
        // stream is tagged BT.709 below, and the decoder and the GPU presenters convert a tagged
        // frame with its tag, so a recording decodes as written at any size. The source table is
        // unused: the input is RGB.
        int csRc = FFSwScale.sws_setColorspaceDetails(
            swsPtr,
            FFSwScale.sws_getCoefficients(FFSwScale.SwsCsDefault),
            0,
            FFSwScale.sws_getCoefficients(FFSwScale.SwsCsItu709),
            0,
            0,
            1 << 16,
            1 << 16
        );
        if (csRc < 0)
            throw new InvalidOperationException(
                $"sws_setColorspaceDetails (BGRA→YUV420P, BT.709) failed: {DescribeError(csRc)}"
            );

        _opened = true;
        LogOpened(
            _logger,
            _resolvedEncoderName!,
            _codedWidth,
            _codedHeight,
            _options.FrameRateNumerator,
            _options.FrameRateDenominator
        );
    }

    // ─────────────────────────────────────────────────────────────────
    // Per-frame conversion + encode
    // ─────────────────────────────────────────────────────────────────

    private unsafe void FillSourceFrame(CpuFrameData cpu)
    {
        nint framePtr = _frame!.DangerousGetHandle();

        // The reusable frame may still be referenced by the encoder from the
        // previous send; copy-on-write if so before overwriting its pixels.
        int wrc = FFAvUtil.av_frame_make_writable(framePtr);
        if (wrc < 0)
            throw new InvalidOperationException(
                $"av_frame_make_writable failed: {DescribeError(wrc)}"
            );

        var frameWriter = new AvFrameWriter(framePtr);

        using MemoryHandle srcPin = cpu.PlaneY.Pin();

        byte** srcSlice = stackalloc byte*[4];
        srcSlice[0] = (byte*)srcPin.Pointer;
        srcSlice[1] = null;
        srcSlice[2] = null;
        srcSlice[3] = null;

        int* srcStrides = stackalloc int[4];
        srcStrides[0] = cpu.StrideY;
        srcStrides[1] = 0;
        srcStrides[2] = 0;
        srcStrides[3] = 0;

        // YUV420P destination: 3 planes from the encoder's source frame.
        byte** dstSlice = stackalloc byte*[4];
        dstSlice[0] = frameWriter.GetDataPointer(0);
        dstSlice[1] = frameWriter.GetDataPointer(1);
        dstSlice[2] = frameWriter.GetDataPointer(2);
        dstSlice[3] = null;

        int* dstStrides = stackalloc int[4];
        dstStrides[0] = frameWriter.GetLineSize(0);
        dstStrides[1] = frameWriter.GetLineSize(1);
        dstStrides[2] = frameWriter.GetLineSize(2);
        dstStrides[3] = 0;

        int rows = FFSwScale.sws_scale(
            _sws!.DangerousGetHandle(),
            srcSlice,
            srcStrides,
            0,
            _sourceHeight,
            dstSlice,
            dstStrides
        );
        if (rows <= 0)
            throw new InvalidOperationException("sws_scale (BGRA→YUV420P) produced no rows.");
        FrameCopyMetrics.Record(FrameCopySite.EncoderConvert);

        // Monotonic PTS in the encoder time base ({1/fps}): 0, 1, 2, …
        frameWriter.Pts = _nextPts++;
    }

    // ─────────────────────────────────────────────────────────────────
    // IEncodeCodec — the narrow effect surface EncodeDriver names (ADR-0055,
    // encode mirror). These are the only FFmpeg send/receive calls in the type;
    // all sequencing decisions come from the pure EncodeProtocol core.
    // ─────────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    CodecReturn IEncodeCodec<EncodedPacket>.TrySendFrame() =>
        EncodeDriver.Classify(
            FFAvCodec.avcodec_send_frame(_codecCtx!.DangerousGetHandle(), _pendingSendFrame)
        );

    /// <inheritdoc/>
    CodecReturn IEncodeCodec<EncodedPacket>.ReceivePacket() =>
        EncodeDriver.Classify(
            FFAvCodec.avcodec_receive_packet(
                _codecCtx!.DangerousGetHandle(),
                _packet!.DangerousGetHandle()
            )
        );

    /// <inheritdoc/>
    EncodedPacket? IEncodeCodec<EncodedPacket>.BuildPacket()
    {
        nint pktPtr = _packet!.DangerousGetHandle();
        EncodedPacket built = BuildPacket(pktPtr);
        FFAvCodec.av_packet_unref(pktPtr);
        return built;
    }

    private EncodedPacket BuildPacket(nint pktPtr)
    {
        var pkt = new AvEncodedPacketAccessor(pktPtr);
        byte[] data = pkt.CopyData();
        bool key = (pkt.Flags & FFmpegConstants.PktFlagKey) != 0;

        // libopenh264 does not reliably propagate the input frame's PTS to its
        // output packets (the muxer otherwise warns "Encoder did not produce
        // proper pts, making some up"). Since this encoder is constant-frame-
        // rate with no B-frames (output order == input order), fall back to a
        // monotonic per-output counter when the codec leaves PTS/DTS unset.
        // A B-frame-capable override encoder keeps its own (correct) values.
        long pts = pkt.Pts != FFAvUtil.AvNoPtsValue ? pkt.Pts : _nextOutputPts;
        long dts = pkt.Dts != FFAvUtil.AvNoPtsValue ? pkt.Dts : pts;
        long duration = pkt.Duration > 0 ? pkt.Duration : 1;
        _nextOutputPts = Math.Max(_nextOutputPts, pts) + 1;

        return new EncodedPacket(
            data,
            pts,
            dts,
            duration,
            _options.FrameRateDenominator,
            _options.FrameRateNumerator,
            key,
            streamIndex: 0
        );
    }

    /// <summary>
    /// Finds the encoder to open: the pinned <see cref="H264EncoderOptions.EncoderName"/>
    /// if one is set, otherwise the first of
    /// <see cref="H264EncoderOptions.DefaultEncoderPreference"/> the loaded FFmpeg carries.
    /// </summary>
    /// <param name="resolvedName">The name that matched.</param>
    /// <returns>A non-null <c>AVCodec*</c>.</returns>
    /// <exception cref="InvalidOperationException">
    /// Nothing matched. The message names every candidate tried, because "encoder not
    /// available" naming one name reads as a typo when it is actually a platform gap —
    /// which is how the macOS case went unnoticed.
    /// </exception>
    private nint ResolveEncoder(out string resolvedName)
    {
        // A pinned name is used as given. Substituting another encoder for one the caller
        // named would defeat the point of naming it.
        if (_options.EncoderName is { } pinned)
        {
            nint pinnedCodec = FFAvCodec.avcodec_find_encoder_by_name(pinned);
            if (pinnedCodec == nint.Zero)
                throw new InvalidOperationException(
                    $"H.264 encoder '{pinned}' is not available in the loaded FFmpeg build."
                );

            resolvedName = pinned;
            return pinnedCodec;
        }

        foreach (var candidate in H264EncoderOptions.DefaultEncoderPreference)
        {
            nint codec = FFAvCodec.avcodec_find_encoder_by_name(candidate);
            if (codec == nint.Zero)
                continue;

            resolvedName = candidate;
            return codec;
        }

        throw new InvalidOperationException(
            "No H.264 encoder is available in the loaded FFmpeg build. Tried "
                + string.Join(", ", H264EncoderOptions.DefaultEncoderPreference)
                + ". Set H264EncoderOptions.EncoderName to pin one this build carries."
        );
    }

    private static unsafe string DescribeError(int errnum)
    {
        const int bufSize = 256;
        byte* buf = stackalloc byte[bufSize];
        int rc = FFAvUtil.av_strerror(errnum, (nint)buf, bufSize);
        if (rc < 0)
            return $"AVERROR {errnum}";
        return Marshal.PtrToStringUTF8((nint)buf) ?? $"AVERROR {errnum}";
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _sws?.Dispose();
        _packet?.Dispose();
        _frame?.Dispose();
        _codecCtx?.Dispose();
    }

    // ─────────────────────────────────────────────────────────────────
    // Logging (ADR-0010)
    // ─────────────────────────────────────────────────────────────────

    private static readonly Action<ILogger, string, int, int, int, int, Exception?> _logOpened =
        LoggerMessage.Define<string, int, int, int, int>(
            LogLevel.Debug,
            new EventId(1, nameof(LogOpened)),
            "H.264 encoder opened: codec={Codec} {Width}x{Height} @ {FpsNum}/{FpsDen}"
        );

    private static void LogOpened(
        ILogger logger,
        string codec,
        int width,
        int height,
        int fpsNum,
        int fpsDen
    ) => _logOpened(logger, codec, width, height, fpsNum, fpsDen, null);
}

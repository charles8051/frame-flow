// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

namespace FrameFlow.Native.Interop;

/// <summary>
/// FFmpeg flag and constant values that are not struct offsets.
/// These are integer flag definitions from the FFmpeg public API.
/// </summary>
internal static class FFmpegConstants
{
    /// <summary>
    /// <c>AV_PKT_FLAG_KEY</c> — set in <c>AVPacket.flags</c> when the packet is a key frame.
    /// Defined in <c>libavcodec/packet.h</c>.
    /// </summary>
    internal const int PktFlagKey = 0x0001;

    /// <summary>
    /// <c>AV_DISPOSITION_ATTACHED_PIC</c> — set in <c>AVStream.disposition</c> when the stream is
    /// a picture attached to the file, such as cover art, whose one packet the demuxer returns
    /// after opening and after each seek. Defined in <c>libavformat/avformat.h</c>.
    /// </summary>
    internal const int DispositionAttachedPic = 0x0400;

    /// <summary>
    /// <c>AVFMTCTX_UNSEEKABLE</c> — set in <c>AVFormatContext.ctx_flags</c> when the demuxer knows
    /// that the stream cannot be sought. Defined in <c>libavformat/avformat.h</c>.
    /// </summary>
    internal const int FormatContextUnseekable = 0x0002;

    /// <summary>
    /// <c>AVIO_SEEKABLE_NORMAL</c> — set in <c>AVIOContext.seekable</c> when the byte stream can be
    /// sought by position, as a local file can. Defined in <c>libavformat/avio.h</c>.
    /// </summary>
    internal const int IoSeekableNormal = 0x0001;
}

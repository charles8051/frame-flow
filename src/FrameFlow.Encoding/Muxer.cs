// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding;
using FrameFlow.Encoding.Core;
using FrameFlow.Encoding.Internal;
using FrameFlow.Media;
using FrameFlow.Native;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Encoding;

/// <summary>
/// Factory entry points for container muxers (ADR-0040).
/// </summary>
public static class Muxer
{
    /// <summary>
    /// Creates an MP4 (MPEG-4 Part 14) muxer that writes to
    /// <paramref name="path"/>. The file is created/truncated when the muxer
    /// starts and is not a valid, seekable MP4 until
    /// <see cref="IMuxer.CompleteAsync"/> writes the trailer.
    /// </summary>
    /// <param name="path">Output file path.</param>
    /// <param name="loggerFactory">Optional logger factory for diagnostics (ADR-0010).</param>
    public static IMuxer Mp4(string path, ILoggerFactory? loggerFactory = null) =>
        new Mp4Muxer(path, loggerFactory);

    /// <summary>
    /// Losslessly remuxes (stream-copies) video and audio streams from <paramref name="sourcePath"/>
    /// into an MP4 file at <paramref name="destinationPath"/>, optionally trimmed to
    /// [<paramref name="start"/>, <paramref name="end"/>) starting at the first keyframe (for
    /// video) or packet (for audio-only) at or after <paramref name="start"/>.
    /// </summary>
    /// <remarks>
    /// Packet side data (such as <c>AV_PKT_DATA_SKIP_SAMPLES</c>) is not yet carried by
    /// <see cref="DemuxPacket"/> and is not preserved on remux.
    /// </remarks>
    public static Task<string> RemuxAsync(
        string sourcePath,
        string destinationPath,
        TimeSpan? start = null,
        TimeSpan? end = null,
        ILoggerFactory? loggerFactory = null,
        CancellationToken ct = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        return RemuxAsync(
            MediaSource.FromFile(sourcePath),
            destinationPath,
            start,
            end,
            loggerFactory,
            ct
        );
    }

    /// <summary>
    /// Losslessly remuxes (stream-copies) video and audio streams from <paramref name="source"/>
    /// into an MP4 file at <paramref name="destinationPath"/>, optionally trimmed to
    /// [<paramref name="start"/>, <paramref name="end"/>) starting at the first keyframe (for
    /// video) or packet (for audio-only) at or after <paramref name="start"/>.
    /// </summary>
    /// <remarks>
    /// Packet side data (such as <c>AV_PKT_DATA_SKIP_SAMPLES</c>) is not yet carried by
    /// <see cref="DemuxPacket"/> and is not preserved on remux.
    /// </remarks>
    public static async Task<string> RemuxAsync(
        IMediaSource source,
        string destinationPath,
        TimeSpan? start = null,
        TimeSpan? end = null,
        ILoggerFactory? loggerFactory = null,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (start is { } s && s < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(start), s, "Start must be non-negative.");
        if (end is { } e)
        {
            if (e <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(end), e, "End must be positive.");
            if (start is { } st && e <= st)
                throw new ArgumentOutOfRangeException(nameof(end), e, "End must be after start.");
        }

        var lf = loggerFactory ?? NullLoggerFactory.Instance;
        var bootstrapper = new FrameFlowBootstrapper(
            new FrameFlowNativeOptions { SkipHardwareProbe = true },
            lf
        );
        var boot = bootstrapper.Initialize();
        if (!boot.IsSuccess)
            throw new InvalidOperationException($"FFmpeg bootstrap failed: {boot.Message}");

        var factory = new DemuxSessionFactory(lf);
        await using var demux = await factory.OpenAsync(source, ct).ConfigureAwait(false);
        await using var muxer = Mp4(destinationPath, lf);

        var streamMap = new Dictionary<int, int>();
        var videoIndices = new HashSet<int>();
        foreach (var video in demux.MediaInfo.VideoStreams)
        {
            streamMap[video.StreamIndex] = muxer.AddStreamCopy(demux, video.StreamIndex);
            videoIndices.Add(video.StreamIndex);
        }
        foreach (var audio in demux.MediaInfo.AudioStreams)
            streamMap[audio.StreamIndex] = muxer.AddStreamCopy(demux, audio.StreamIndex);

        if (streamMap.Count == 0)
            throw new InvalidOperationException($"Source '{source.DisplayName}' has no video or audio streams to remux.");

        await muxer.StartAsync(ct).ConfigureAwait(false);
        if (start is { } seekTo && seekTo > TimeSpan.Zero)
            await demux.SeekAsync(seekTo, ct).ConfigureAwait(false);

        var hasVideo = videoIndices.Count > 0;
        var filterState = new TrimWindowState(Started: false, Origin: null);
        var streamPastEnd = new HashSet<int>();

        while (await demux.ReadPacketAsync(ct).ConfigureAwait(false) is { } packet)
        {
            if (!streamMap.TryGetValue(packet.StreamIndex, out var outIdx))
                continue;

            var hasTime = packet.HasPts || packet.HasDts;
            var pktTime = packet.HasPts ? packet.Pts : packet.Dts;
            var (nextState, action) = TrimWindowFilter.Decide(
                filterState,
                start,
                end,
                hasVideo,
                videoIndices.Contains(packet.StreamIndex),
                packet.IsKeyFrame,
                pktTime,
                hasTime
            );
            filterState = nextState;

            if (action == TrimWindowAction.PastEnd)
            {
                streamPastEnd.Add(packet.StreamIndex);
                if (streamPastEnd.Count >= streamMap.Count)
                    break;
                continue;
            }
            if (action == TrimWindowAction.Skip)
                continue;

            await muxer.WriteAsync(packet, outIdx, filterState.Origin, ct).ConfigureAwait(false);
        }

        await muxer.CompleteAsync(ct).ConfigureAwait(false);
        return destinationPath;
    }
}

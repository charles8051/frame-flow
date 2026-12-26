// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;

namespace FrameFlow.Player;

/// <summary>
/// Entry point for a <see cref="MediaPass"/>: one traversal of a source, at decode speed.
/// <code>
/// await using var sink = new HeadlessVideoSink();
/// await using var pass = await FrameFlowPass
///     .Create(path)
///     .WithVideoSink(sink)
///     .ConfigureVideo(chain =&gt; chain.Then(detect))
///     .BuildAsync();
///
/// await pass.RunToCompletionAsync(ct);
/// </code>
/// </summary>
/// <remarks>
/// <para>
/// <b>Which entry point.</b> A pass waits on no presentation time, so video through it runs as
/// fast as the sink accepts. That is what an analysis or inference run over a file wants, and it
/// is not what a viewer wants. Use <see cref="FrameFlowPlayer"/> when a human is watching: it
/// honours a clock and carries pause, resume, seek, repeat and the queue.
/// </para>
/// <para>
/// An audio sink paces itself by what its device consumes, so an audio-only pass plays at the
/// rate the device takes it. That is the device's doing, not the pass's.
/// </para>
/// <para>
/// <b>The source is named here.</b> A pass with no source has nothing to do, so it is an argument
/// rather than an option, and there is no chain that can reach <see cref="IPassBuilder.BuildAsync"/>
/// with nothing to open. One source, and no queue: the thing worth reusing across files is the
/// sink, and the caller owns that already.
/// </para>
/// <para>Nothing is opened here. The demuxer runs in <see cref="IPassBuilder.BuildAsync"/>.</para>
/// </remarks>
public static class FrameFlowPass
{
    /// <summary>Begins a pass over the media at <paramref name="path"/>.</summary>
    public static IPassBuilder Create(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new PassBuilder(MediaSource.FromFile(path));
    }

    /// <summary>Begins a pass over an arbitrary <see cref="IMediaSource"/>.</summary>
    public static IPassBuilder Create(IMediaSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new PassBuilder(source);
    }

    /// <summary>
    /// Extracts the first frame at or after <paramref name="timestamp"/> from the media at
    /// <paramref name="path"/>, or <see langword="null"/> if none exists.
    /// </summary>
    public static Task<CpuVideoFrame?> ExtractFrameAsync(
        string path,
        TimeSpan timestamp,
        FrameExtractionOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return FrameExtractor.ExtractFrameAsync(
            MediaSource.FromFile(path),
            timestamp,
            options,
            cancellationToken
        );
    }

    /// <summary>
    /// Extracts the first frame at or after <paramref name="timestamp"/> from
    /// <paramref name="source"/>, or <see langword="null"/> if none exists.
    /// </summary>
    public static Task<CpuVideoFrame?> ExtractFrameAsync(
        IMediaSource source,
        TimeSpan timestamp,
        FrameExtractionOptions? options = null,
        CancellationToken cancellationToken = default
    ) => FrameExtractor.ExtractFrameAsync(source, timestamp, options, cancellationToken);

    /// <summary>
    /// Extracts one frame at or after each requested timestamp from the media at
    /// <paramref name="path"/>, preserving caller order.
    /// </summary>
    public static Task<ExtractedFrames> ExtractThumbnailsAsync(
        string path,
        IReadOnlyList<TimeSpan> timestamps,
        FrameExtractionOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return FrameExtractor.ExtractThumbnailsAsync(
            MediaSource.FromFile(path),
            timestamps,
            options,
            cancellationToken
        );
    }

    /// <summary>
    /// Extracts one frame at or after each requested timestamp from <paramref name="source"/>,
    /// preserving caller order.
    /// </summary>
    /// <remarks>
    /// Nearby timestamps are batched into one pass; widely spaced timestamps open additional passes
    /// over <paramref name="source"/>, so multi-group requests require a reopenable, seekable source.
    /// </remarks>
    public static Task<ExtractedFrames> ExtractThumbnailsAsync(
        IMediaSource source,
        IReadOnlyList<TimeSpan> timestamps,
        FrameExtractionOptions? options = null,
        CancellationToken cancellationToken = default
    ) => FrameExtractor.ExtractThumbnailsAsync(source, timestamps, options, cancellationToken);
}

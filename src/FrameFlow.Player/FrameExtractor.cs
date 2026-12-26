// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Media.Diagnostics;
using FrameFlow.Player.Core;
using FrameFlow.Video;

namespace FrameFlow.Player;

/// <summary>
/// Imperative shell implementing one-shot frame and thumbnail extraction on top of
/// <see cref="FrameFlowPass"/>.
/// </summary>
internal static class FrameExtractor
{
    public static async Task<CpuVideoFrame?> ExtractFrameAsync(
        IMediaSource source,
        TimeSpan timestamp,
        FrameExtractionOptions? options,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(timestamp, TimeSpan.Zero);
        options?.Validate();

        using var batch = await ExtractThumbnailsAsync(
            source,
            [timestamp],
            options,
            cancellationToken
        ).ConfigureAwait(false);
        return batch.Count > 0 && batch[0] is { } frame ? (CpuVideoFrame)frame.AddRef() : null;
    }

    public static async Task<ExtractedFrames> ExtractThumbnailsAsync(
        IMediaSource source,
        IReadOnlyList<TimeSpan> timestamps,
        FrameExtractionOptions? options,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(timestamps);
        options?.Validate();

        var groups = FrameExtractionPlanner.PlanGroups(
            timestamps,
            source.IsSeekable ? FrameExtractionPlanner.DefaultGroupGap : TimeSpan.MaxValue
        );
        if (groups.Count == 0)
            return new ExtractedFrames([], []);

        var opts = options ?? new FrameExtractionOptions();
        var requestedCopy = new TimeSpan[timestamps.Count];
        for (var i = 0; i < timestamps.Count; i++)
            requestedCopy[i] = timestamps[i];

        var results = new CpuVideoFrame?[timestamps.Count];
        try
        {
            for (var groupIndex = 0; groupIndex < groups.Count; groupIndex++)
            {
                var group = groups[groupIndex];
                cancellationToken.ThrowIfCancellationRequested();
                using var earlyStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
#pragma warning disable CA2000 // Disposed by the await using block below.
                await using var sink = new FrameCaptureSink(group, opts, results, earlyStop);
#pragma warning restore CA2000

                var builder = FrameFlowPass
                    .Create(source)
                    .WithVideoSink(sink)
                    .WithRange(group.RangeStart, null)
                    .WithHardwareDecode(opts.HardwareDecode)
                    .WithColorMatrix(opts.ColorMatrix)
                    .WithDecoderThreads(opts.DecoderThreads)
                    .WithLogger(opts.LoggerFactory);

                if (opts.KeyframesOnly)
                    builder.WithDecodeDiscard(DecodeDiscardLevel.KeyframesOnly);

                await using var pass = await builder.BuildAsync(cancellationToken).ConfigureAwait(false);
                if (pass.Info.VideoStreams.Count == 0)
                {
                    if (groupIndex == 0)
                        return new ExtractedFrames(results, requestedCopy);
                    throw new InvalidOperationException(
                        $"Source '{source.DisplayName}' reported no video stream when reopening for timestamp group {groupIndex + 1}."
                    );
                }

                try
                {
                    await pass.RunToCompletionAsync(earlyStop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (
                    !cancellationToken.IsCancellationRequested && earlyStop.IsCancellationRequested
                )
                {
                    // All targets in this group were captured.
                }
            }

            return new ExtractedFrames(results, requestedCopy);
        }
        catch
        {
            for (var i = 0; i < results.Length; i++)
            {
                results[i]?.Dispose();
                results[i] = null;
            }
            throw;
        }
    }

    private sealed class FrameCaptureSink : IVideoSink
    {
        private readonly ExtractionGroup _group;
        private readonly FrameExtractionOptions _options;
        private readonly CpuVideoFrame?[] _results;
        private readonly CancellationTokenSource _earlyStop;
        private FrameCaptureState _state;
        private IVideoConverter? _converter;
        private (int Width, int Height, PixelFormat Format)? _converterKey;

        public FrameCaptureSink(
            ExtractionGroup group,
            FrameExtractionOptions options,
            CpuVideoFrame?[] results,
            CancellationTokenSource earlyStop
        )
        {
            _group = group;
            _options = options;
            _results = results;
            _earlyStop = earlyStop;
            _state = new FrameCaptureState(group.Targets, 0);
        }

        public FrameMemoryDomains AcceptedDomains => FrameMemoryDomains.Cpu;

        public int? MaxHeldFrames => _group.Targets.Count;

        public ValueTask PresentAsync(IVideoFrame frame, CancellationToken ct)
        {
            try
            {
                (_state, var start, var count, var allSatisfied) = _state.Advance(frame.Pts);
                if (count > 0)
                {
                    var captured = Materialize(frame);
                    _results[_group.Targets[start].OriginalIndex] = captured;
                    for (var i = 1; i < count; i++)
                        _results[_group.Targets[start + i].OriginalIndex] = (CpuVideoFrame)captured.AddRef();

                    if (allSatisfied)
                        _earlyStop.Cancel();
                }

                return ValueTask.CompletedTask;
            }
            finally
            {
                frame.Dispose();
            }
        }

        private CpuVideoFrame Materialize(IVideoFrame frame)
        {
            var (dstW, dstH) = FrameExtractionSizing.Resolve(
                frame.Width,
                frame.Height,
                _options.Width,
                _options.Height
            );
            var dstFormat = _options.Format ?? frame.Format;
            var needsConvert =
                dstW != frame.Width || dstH != frame.Height || dstFormat != frame.Format;

            if (!needsConvert && frame is CpuVideoFrame cpu)
                return (CpuVideoFrame)cpu.AddRef();

            var key = (dstW, dstH, dstFormat);
            if (_converter is null || _converterKey != key)
            {
                _converter?.Dispose();
                _converter = VideoConverter.Create(dstW, dstH, dstFormat);
                _converterKey = key;
            }

            return _converter.Process(frame);
        }

        public ValueTask OnFormatChangedAsync(VideoFormatInfo format, CancellationToken ct) =>
            ValueTask.CompletedTask;

        public VideoSinkDiagnosticsSnapshot GetDiagnostics() => VideoSinkDiagnosticsSnapshot.Empty;

        public ValueTask DisposeAsync()
        {
            _converter?.Dispose();
            _converter = null;
            _converterKey = null;
            return ValueTask.CompletedTask;
        }
    }
}

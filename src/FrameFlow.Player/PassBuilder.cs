// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Native;
using FrameFlow.Playback;
using FrameFlow.Playback.Core;
using FrameFlow.Player.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Player;

/// <summary>
/// Concrete <see cref="IPassBuilder"/>. Mutable fluent state, and a <see cref="BuildAsync"/> that
/// bootstraps FFmpeg, opens the demux session, constructs the decoders and hands ownership to a
/// <see cref="MediaPass"/>.
/// </summary>
/// <remarks>
/// <b>Why no DI container.</b> This builder constructs the demux session and decoders directly
/// rather than standing up a <c>ServiceProvider</c> to resolve them. It can, because a
/// <see cref="MediaPass"/> does not depend on <see cref="FrameFlow.Playback.IPlaybackController"/>
/// or on anything else registered through <see cref="FrameFlow.Media.IFrameFlowBuilder"/>.
/// Skipping the DI layer removes a per-build allocation tree.
/// </remarks>
internal sealed class PassBuilder : IPassBuilder
{
    private readonly IMediaSource _source;
    private IVideoSink? _videoSink;
    private IAudioSink? _audioSink;
    private Func<GraphChain<IVideoFrame>, GraphChain<IVideoFrame>>? _videoConfigurator;
    private Func<GraphChain<PcmAudioBuffer>, GraphChain<PcmAudioBuffer>>? _audioConfigurator;
    private readonly List<Action<GraphChain<IVideoFrame>>> _videoBranches = new();
    private readonly List<Action<GraphChain<PcmAudioBuffer>>> _audioBranches = new();
    private HardwareDecodeMode _hwMode = HardwareDecodeMode.Auto;
    // Null: derived from the video path (#294).
    private bool? _yieldHardwareFrames;
    private ILoggerFactory _loggerFactory = NullLoggerFactory.Instance;
    private VideoDecoderOptions? _videoDecoderOptions;
    private HardwareDevice? _hardwareDevice;
    private HardwareDecodeBackendKind[] _preferredBackends = [];
    private string[] _excludedCodecs = [];
    private int _decoderThreads;
    private ColorMatrix _colorMatrix;
    private DecodeDiscardLevel _discardLevel = DecodeDiscardLevel.None;
    private PassRange _range = PassRange.Whole;
    private AudioDecoderOptions? _audioDecoderOptions;
    private IPlaybackClock? _clock;

    internal PassBuilder(IMediaSource source) => _source = source;

    public IPassBuilder WithVideoSink(IVideoSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _videoSink = sink;
        return this;
    }

    public IPassBuilder WithAudioSink(IAudioSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _audioSink = sink;
        return this;
    }

    public IPassBuilder ConfigureVideo(
        Func<GraphChain<IVideoFrame>, GraphChain<IVideoFrame>> configure
    )
    {
        ArgumentNullException.ThrowIfNull(configure);
        _videoConfigurator = configure;
        return this;
    }

    public IPassBuilder WithVideoBranch(Action<GraphChain<IVideoFrame>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _videoBranches.Add(configure);
        return this;
    }

    public IPassBuilder ConfigureAudio(
        Func<GraphChain<PcmAudioBuffer>, GraphChain<PcmAudioBuffer>> configure
    )
    {
        ArgumentNullException.ThrowIfNull(configure);
        _audioConfigurator = configure;
        return this;
    }

    public IPassBuilder WithAudioBranch(Action<GraphChain<PcmAudioBuffer>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _audioBranches.Add(configure);
        return this;
    }

    public IPassBuilder WithHardwareDecode(HardwareDecodeMode mode)
    {
        _hwMode = mode;
        return this;
    }

    public IPassBuilder WithHardwareFrames(bool yieldHardwareFrames = true)
    {
        _yieldHardwareFrames = yieldHardwareFrames;
        return this;
    }

    public IPassBuilder WithHardwareDevice(HardwareDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        _hardwareDevice = device;
        return this;
    }

    public IPassBuilder WithPreferredBackends(params HardwareDecodeBackendKind[] backends)
    {
        ArgumentNullException.ThrowIfNull(backends);
        _preferredBackends = [.. backends];
        return this;
    }

    public IPassBuilder WithExcludedCodecs(params string[] codecs)
    {
        ArgumentNullException.ThrowIfNull(codecs);
        _excludedCodecs = [.. codecs];
        return this;
    }

    public IPassBuilder WithDecoderThreads(int threads)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(threads);
        _decoderThreads = threads;
        return this;
    }

    public IPassBuilder WithColorMatrix(ColorMatrix matrix)
    {
        if (!Enum.IsDefined(matrix))
            throw new ArgumentOutOfRangeException(nameof(matrix), matrix, "Undefined color matrix.");
        _colorMatrix = matrix;
        return this;
    }

    public IPassBuilder WithDecodeDiscard(DecodeDiscardLevel level)
    {
        if (!Enum.IsDefined(level))
            throw new ArgumentOutOfRangeException(nameof(level), level, "Not a DecodeDiscardLevel.");
        _discardLevel = level;
        return this;
    }

    public IPassBuilder WithRange(TimeSpan start, TimeSpan? end)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(start, TimeSpan.Zero);
        if (end is { } until && until <= start)
            throw new ArgumentOutOfRangeException(nameof(end), end, "The end of a range must be after its start.");
        _range = new PassRange(start, end);
        return this;
    }

    public IPassBuilder WithLogger(ILoggerFactory? loggerFactory)
    {
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        return this;
    }

    /// <summary>
    /// The decoder's options: the caller's, the borrowed device, a pool sized for
    /// <paramref name="budget"/> unless the caller sized it (#292), and the software decoder's
    /// thread count (#788) and matrix (#841).
    /// </summary>
    internal static VideoDecoderOptions DecoderOptions(
        VideoDecoderOptions? options,
        HardwareDevice? device,
        FrameBudget? budget,
        int decoderThreads,
        ColorMatrix colorMatrix = ColorMatrix.Auto
    ) =>
        new()
        {
            PacketQueueCapacity = options?.PacketQueueCapacity,
            HeldHardwareFrames = options is { HeldHardwareFrames: > 0 }
                ? options.HeldHardwareFrames
                : budget?.Frames ?? 0,
            Device = device ?? options?.Device,
            DeviceCache = options?.DeviceCache,
            DecoderThreads = decoderThreads != 0 ? decoderThreads : options?.DecoderThreads ?? 0,
            ColorMatrix = colorMatrix != ColorMatrix.Auto ? colorMatrix : options?.ColorMatrix ?? ColorMatrix.Auto,
        };

    /// <summary>
    /// Decoder options for <see cref="BuildAsync"/>. Internal: tests shrink the packet queues so a
    /// full queue shows up after a few packets.
    /// </summary>
    internal PassBuilder WithDecoderOptions(
        VideoDecoderOptions? video = null,
        AudioDecoderOptions? audio = null
    )
    {
        _videoDecoderOptions = video;
        _audioDecoderOptions = audio;
        return this;
    }

    /// <summary>
    /// The clock the built pass carries and never reads. Internal, because a consumer has nothing
    /// to supply: a pass waits on no presentation time. A test hands one that throws on every read
    /// and asserts the run completes, which is what makes that claim falsifiable.
    /// See <see cref="MediaPass.Clock"/>.
    /// </summary>
    internal PassBuilder WithClock(IPlaybackClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        return this;
    }

    /// <summary>
    /// Refuses a pass with nowhere to put what it decodes.
    /// </summary>
    /// <remarks>
    /// A run with no sink decodes the whole source and drops every frame, which is never what was
    /// meant. The check is here rather than in the type system because a video-only and an
    /// audio-only source each need a different one of the two sinks, and which streams a file
    /// carries is not known until it is opened. Refusing at the terminal at least gets the answer
    /// out before the demuxer opens anything.
    /// </remarks>
    private void RequireASink()
    {
        if (_videoSink is null && _audioSink is null && _videoBranches.Count == 0 && _audioBranches.Count == 0)
        {
            throw new InvalidOperationException(
                "No sinks attached. Call WithVideoSink and/or WithAudioSink before BuildAsync — a "
                    + "pass with no sink decodes the whole source and drops it. HeadlessVideoSink "
                    + "is the terminal for a run that presents nothing."
            );
        }
    }

    /// <summary>
    /// Refuses a configurator with no sink to terminate at.
    /// </summary>
    /// <remarks>
    /// A configurator transforms a stream on its way to a sink and returns the chain open; the
    /// builder wires the sink. Without one there is nothing to wire, and the configurator would
    /// run against a graph that presents nothing. A consumer that needs extra sinks wires them
    /// on <c>Branch</c> edges inside the configurator and returns its trunk open.
    /// </remarks>
    private void RequireSinkForEachConfigurator()
    {
        if (_videoConfigurator is not null && _videoSink is null && _videoBranches.Count == 0)
        {
            throw new InvalidOperationException(
                "ConfigureVideo was called without WithVideoSink. The configurator returns its "
                    + "chain open and the builder terminates it at the video sink, so there has "
                    + "to be one. Wire any extra sinks on Branch edges inside the configurator."
            );
        }

        if (_audioConfigurator is not null && _audioSink is null && _audioBranches.Count == 0)
        {
            throw new InvalidOperationException(
                "ConfigureAudio was called without WithAudioSink. The configurator returns its "
                    + "chain open and the builder terminates it at the audio sink, so there has "
                    + "to be one. Wire any extra sinks on Branch edges inside the configurator."
            );
        }
    }

    public async Task<MediaPass> BuildAsync(CancellationToken cancellationToken = default)
    {
        RequireASink();
        RequireSinkForEachConfigurator();

        var effectiveVideoSink = BranchComposition.ResolveVideoSink(_videoSink, _videoBranches.Count);
        var effectiveAudioSink = BranchComposition.ResolveAudioSink(_audioSink, _audioBranches.Count);
        var effectiveVideoConfigurator = BranchComposition.Compose(_videoBranches, _videoConfigurator);
        var effectiveAudioConfigurator = BranchComposition.Compose(_audioBranches, _audioConfigurator);

        // Claim the sinks before building anything else (ADR-0085, decision 6). The pass holds the
        // claims until it is disposed; a build that fails or is cancelled releases them here.
        var claims = SinkClaims.Take($"a pass over '{_source.DisplayName}'", effectiveVideoSink, effectiveAudioSink);
        MediaPass? pass = null;
        try
        {
            pass = await BuildClaimedAsync(
                claims,
                effectiveVideoSink,
                effectiveAudioSink,
                effectiveVideoConfigurator,
                effectiveAudioConfigurator,
                cancellationToken
            ).ConfigureAwait(false);
            return pass;
        }
        finally
        {
            if (pass is null)
                claims.Dispose();
        }
    }

    /// <summary>
    /// The body of <see cref="BuildAsync"/>, once the sinks are claimed: the pass it builds takes
    /// <paramref name="claims"/> over.
    /// </summary>
    private async Task<MediaPass> BuildClaimedAsync(
        IDisposable claims,
        IVideoSink? videoSink,
        IAudioSink? audioSink,
        Func<GraphChain<IVideoFrame>, GraphChain<IVideoFrame>>? videoConfigurator,
        Func<GraphChain<PcmAudioBuffer>, GraphChain<PcmAudioBuffer>>? audioConfigurator,
        CancellationToken cancellationToken
    )
    {
        // Bootstrap the FFmpeg native runtime — same eager call the
        // existing examples make manually. Idempotent across calls; a
        // shared bootstrapper would also work but constructing a fresh
        // one keeps the builder dependency-free.
        //
        // Skip the HW probe when the caller has explicitly disabled HW
        // decoding — the probe's "no device available" diagnostics are
        // wasted work in that case, and on some test hosts the
        // device-init dance is fragile.
        var nativeOptions = new FrameFlowNativeOptions
        {
            SkipHardwareProbe = _hwMode == HardwareDecodeMode.Disabled,
        };
        var bootstrapper = new FrameFlowBootstrapper(nativeOptions, _loggerFactory);
        var bootstrapResult = bootstrapper.Initialize();
        if (!bootstrapResult.IsSuccess)
        {
            throw new InvalidOperationException(
                $"FFmpeg bootstrap failed: {bootstrapResult.Message}"
            );
        }

        var demuxFactory = new DemuxSessionFactory(_loggerFactory);

        IDemuxSession? demux = null;
        VideoDecoder? videoDecoder = null;
        AudioDecoder? audioDecoder = null;

        try
        {
            demux = await demuxFactory.OpenAsync(_source, cancellationToken).ConfigureAwait(false);

            // DecodingPipeline owns the demux pump; it requires the
            // concrete DemuxSession (it reaches FormatContextPtr through
            // it). The demux factory always returns DemuxSession today.
            var concreteDemux =
                demux as DemuxSession
                ?? throw new InvalidOperationException(
                    $"DemuxSessionFactory returned unexpected type {demux.GetType().Name}; "
                        + $"DecodingPipeline requires {nameof(DemuxSession)}."
                );

            if (
                demux.MediaInfo.VideoStreams.Count == 0
                && demux.MediaInfo.AudioStreams.Count == 0
            )
            {
                throw new InvalidOperationException(
                    $"Source '{_source.DisplayName}' has neither a video nor audio stream."
                );
            }

            // ADR-0059: decode a stream only when a sink will drain it. The
            // demux pump feeds every decoder's bounded packet queue and waits
            // while any of them is full, and RunToCompletionAsync builds a
            // graph branch only for a stream that has a sink. A decoder with
            // no sink fills its queue, stops the pump, and freezes the stream
            // that is playing. A configurator alone is not a consumer here:
            // RunToCompletionAsync applies it only on a branch with a sink.
            //
            // A stream with no sink is discarded at the demuxer so its packets
            // are never read, and gets no decoder, so the few packets the probe
            // buffered before the discard have no queue to fill.
            //
            // DecoderFactories return interfaces, but the concrete types
            // are always VideoDecoder / AudioDecoder — DecodingPipeline
            // constructor requires the concrete types because it reaches
            // into their packet-queue surface that isn't on the public
            // interfaces.
            if (videoSink is not null)
            {
                // Whether the decoder keeps hardware frames on the GPU is decided on a copy of
                // the video path built before it opens, and a decoder that does sizes its pool
                // for what that path can hold (#294, ADR-0081, #292).
                var hardwareDisabled = _hwMode == HardwareDecodeMode.Disabled;
                var videoProbe = HardwareFrameChoice.NeedsProbe(_yieldHardwareFrames, hardwareDisabled)
                    ? MediaPass.VideoProbe(videoConfigurator, videoSink)
                    : null;
                var pathBudget = videoProbe?.Budget;
                var hardwareFrames = HardwareFrameChoice.Decide(
                    _yieldHardwareFrames,
                    hardwareDisabled,
                    _yieldHardwareFrames is null ? videoProbe?.UndeclaredGpuConsumer() : null,
                    pathBudget);

                var backendOrder = DecodeBackendOrder.Decide(
                    _preferredBackends,
                    videoSink.PreferredBackends,
                    hardwareFrames.Yield,
                    _hardwareDevice?.Backend);
                if (!hardwareDisabled && !backendOrder.IsDefault)
                {
                    _loggerFactory.CreateLogger<PassBuilder>().LogInformation(
                        "Hardware decode order: {Reason}.", backendOrder.Reason);
                }

                var videoBudget = hardwareFrames.Yield ? pathBudget : null;
                videoDecoder =
                    DecoderFactories.CreateVideo(
                        new HardwareDecodeOptions
                        {
                            Mode = _hwMode,
                            PreferredBackends = backendOrder.Preferred,
                            ExcludedCodecs = _excludedCodecs,
                        },
                        bootstrapResult.Capabilities,
                        _loggerFactory,
                        DecoderOptions(_videoDecoderOptions, _hardwareDevice, videoBudget, _decoderThreads, _colorMatrix)
                    )(demux) as VideoDecoder;

                // Which domain the frames are in depends on the backend the decoder bound: they
                // stay on the GPU only when the path takes that backend's frames (#566).
                if (videoDecoder?.BoundBackend is { } bound)
                {
                    hardwareFrames = HardwareFrameChoice.ForBackend(
                        hardwareFrames,
                        _yieldHardwareFrames,
                        bound,
                        hardwareFrames.Yield ? videoProbe?.RefusalOf(bound) : null);
                }

                if (!hardwareDisabled)
                {
                    _loggerFactory.CreateLogger<PassBuilder>().LogInformation(
                        "Hardware-decoded video frames {Where}: {Reason}.",
                        hardwareFrames.Yield ? "stay on the GPU" : "are downloaded to system memory",
                        hardwareFrames.Reason);
                }

                if (videoDecoder is not null)
                {
                    videoDecoder.YieldHardwareFrames = hardwareFrames.Yield;

                    // Left alone at None: the codec context's default is FFmpeg's, which also
                    // drops empty packets, and a pass that asked for nothing keeps it (#482).
                    if (_discardLevel != DecodeDiscardLevel.None)
                        videoDecoder.SetDiscardLevel(_discardLevel);

                    // A node that cannot take the frames' memory domain, and a path that holds
                    // without bound, are refused here, before anything runs, rather than when
                    // the run starts (#435, ADR-0081).
                    if (videoProbe?.MismatchFor(videoDecoder.EmittedDomains) is { } mismatch)
                        throw new InvalidOperationException(mismatch.Message);
                    if (videoBudget is not null)
                        videoDecoder.CheckFrameBudget(videoBudget);
                }
            }
            else
            {
                foreach (var stream in demux.MediaInfo.VideoStreams)
                    concreteDemux.DiscardStream(stream.StreamIndex);
            }

            // CreateAudio threads the logger factory so AudioDecoder
            // diagnostics aren't silently swallowed by NullLogger.Instance
            // (the asymmetry that hid the post-seek freeze bug fixed in d03e4b0).
            if (audioSink is not null)
            {
                audioDecoder =
                    DecoderFactories.CreateAudio(_loggerFactory, _audioDecoderOptions)(demux)
                    as AudioDecoder;
            }
            else
            {
                foreach (var stream in demux.MediaInfo.AudioStreams)
                    concreteDemux.DiscardStream(stream.StreamIndex);
            }

            // A range positions the source on the keyframe at or before its start, and the pump
            // stops reading at its end. The frames outside it are the pass's to drop (#483). With
            // the video streams discarded, the seek is the container's alone.
            if (_range.SeekTo is { } start)
                await demux.SeekAsync(start, cancellationToken).ConfigureAwait(false);

            var pipeline = new DecodingPipeline(
                concreteDemux,
                videoDecoder,
                audioDecoder,
                _loggerFactory.CreateLogger<DecodingPipeline>()
            )
            {
                ReadUntil = _range.End,
            };

            // Hand ownership to MediaPass; suppress outer dispose.
            var session = new MediaPass(
                demux,
                pipeline,
                videoDecoder,
                audioDecoder,
                videoSink,
                audioSink,
                videoConfigurator,
                audioConfigurator,
                _loggerFactory.CreateLogger<MediaPass>(),
                _clock,
                _range,
                claims
            );
            demux = null;
            videoDecoder = null;
            audioDecoder = null;
            return session;
        }
        catch (Exception openFailure)
        {
            List<Exception>? cleanupFailures = null;
            if (videoDecoder is not null)
            {
                try
                {
                    await videoDecoder.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    (cleanupFailures ??= []).Add(ex);
                }
            }
            if (audioDecoder is not null)
            {
                try
                {
                    await audioDecoder.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    (cleanupFailures ??= []).Add(ex);
                }
            }
            if (demux is not null)
            {
                try
                {
                    await demux.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    (cleanupFailures ??= []).Add(ex);
                }
            }
            if (cleanupFailures is not null)
            {
                cleanupFailures.Insert(0, openFailure);
                throw new AggregateException("Opening the pass failed, and so did freeing what it had opened.", cleanupFailures);
            }
            throw;
        }
    }
}

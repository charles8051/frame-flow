// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Decoding;
using FrameFlow.Native;
using FrameFlow.Playback;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using FrameFlow.Graph;

namespace FrameFlow.Player;

/// <summary>
/// Concrete <see cref="IPlayerBuilder"/>: mutable fluent state, and one terminal that hands it
/// all to <see cref="PlayerFactory.CreateAsync"/>.
/// </summary>
/// <remarks>
/// The unpaced sibling is <see cref="PassBuilder"/>, which builds a <see cref="MediaPass"/> and
/// does the demux and decoder construction itself. The two were one class until
/// ADR-0079 split them.
/// </remarks>
internal sealed class PlayerBuilder : IPlayerBuilder
{
    private IReadOnlyList<MediaClip> _clips = [];
    private IVideoSink? _videoSink;
    private IAudioSink? _audioSink;
    private Func<GraphChain<IVideoFrame>, GraphChain<IVideoFrame>>? _videoConfigurator;
    private Func<GraphChain<PcmAudioBuffer>, GraphChain<PcmAudioBuffer>>? _audioConfigurator;
    private readonly List<Action<GraphChain<IVideoFrame>>> _videoBranches = new();
    private readonly List<Action<GraphChain<PcmAudioBuffer>>> _audioBranches = new();
    private HardwareDecodeMode _hwMode = HardwareDecodeMode.Auto;
    private ILoggerFactory _loggerFactory = NullLoggerFactory.Instance;

    private RepeatMode _repeatMode = RepeatMode.Off;
    private IPlaybackClock? _clock;
    private LatenessRecoveryOptions? _latenessRecovery;
    private ReconnectOptions? _reconnectOptions;
    private TimeProvider? _timeProvider;
    // Null: derived from the video path (#294).
    private bool? _yieldHardwareFrames;
    private HardwareDevice? _hardwareDevice;
    private HardwareDecodeBackendKind[] _preferredBackends = [];
    private string[] _excludedCodecs = [];
    private int _decoderThreads;
    private ColorMatrix _colorMatrix;
    private long _pausedFrameCacheBytes = PlaybackController.DefaultPausedFrameCacheBytes;
    private bool _activateAudioSink = true;
    private bool _prepareNextItem;

    public IPlayerBuilder WithMedia(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _clips = [new MediaClip(MediaSource.FromFile(path))];
        return this;
    }

    public IPlayerBuilder WithMedia(IMediaSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _clips = [new MediaClip(source)];
        return this;
    }

    public IPlayerBuilder WithMedia(MediaClip clip)
    {
        if (clip.Source is null)
            throw new ArgumentException("The clip has no source.", nameof(clip));
        _clips = [clip];
        return this;
    }

    public IPlayerBuilder WithMedia(IEnumerable<IMediaSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _clips = [.. sources.Select(s => new MediaClip(s))];
        return this;
    }

    public IPlayerBuilder WithVideoSink(IVideoSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _videoSink = sink;
        return this;
    }

    public IPlayerBuilder WithAudioSink(IAudioSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _audioSink = sink;
        return this;
    }

    public IPlayerBuilder ConfigureVideo(
        Func<GraphChain<IVideoFrame>, GraphChain<IVideoFrame>> configure
    )
    {
        ArgumentNullException.ThrowIfNull(configure);
        _videoConfigurator = configure;
        return this;
    }

    public IPlayerBuilder WithVideoBranch(Action<GraphChain<IVideoFrame>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _videoBranches.Add(configure);
        return this;
    }

    public IPlayerBuilder ConfigureAudio(
        Func<GraphChain<PcmAudioBuffer>, GraphChain<PcmAudioBuffer>> configure
    )
    {
        ArgumentNullException.ThrowIfNull(configure);
        _audioConfigurator = configure;
        return this;
    }

    public IPlayerBuilder WithAudioBranch(Action<GraphChain<PcmAudioBuffer>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _audioBranches.Add(configure);
        return this;
    }

    public IPlayerBuilder WithHardwareDecode(HardwareDecodeMode mode)
    {
        _hwMode = mode;
        return this;
    }

    public IPlayerBuilder WithLogger(ILoggerFactory? loggerFactory)
    {
        // Null is a no-op rather than a throw so a conditional logging
        // step stays inside the chain instead of forcing the caller to
        // reassign the builder to a local.
        if (loggerFactory is not null)
        {
            _loggerFactory = loggerFactory;
        }
        return this;
    }

    public IPlayerBuilder WithRepeatMode(RepeatMode mode)
    {
        _repeatMode = mode;
        return this;
    }

    public IPlayerBuilder WithClock(IPlaybackClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        return this;
    }

    public IPlayerBuilder WithTimeProvider(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        return this;
    }

    public IPlayerBuilder WithLatenessRecovery(LatenessRecoveryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Validate here rather than leaving it to the session factory, so an inverted hysteresis
        // names the call that set it instead of surfacing from BuildPlayerAsync.
        options.Validate();
        _latenessRecovery = options;
        return this;
    }

    public IPlayerBuilder WithReconnectPolicy(ReconnectOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _reconnectOptions = options;
        return this;
    }

    public IPlayerBuilder WithHardwareFrames(bool yieldHardwareFrames = true)
    {
        _yieldHardwareFrames = yieldHardwareFrames;
        return this;
    }

    public IPlayerBuilder WithHardwareDevice(HardwareDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        _hardwareDevice = device;
        return this;
    }

    public IPlayerBuilder WithPreferredBackends(params HardwareDecodeBackendKind[] backends)
    {
        ArgumentNullException.ThrowIfNull(backends);
        _preferredBackends = [.. backends];
        return this;
    }

    public IPlayerBuilder WithExcludedCodecs(params string[] codecs)
    {
        ArgumentNullException.ThrowIfNull(codecs);
        _excludedCodecs = [.. codecs];
        return this;
    }

    public IPlayerBuilder WithDecoderThreads(int threads)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(threads);
        _decoderThreads = threads;
        return this;
    }

    public IPlayerBuilder WithColorMatrix(ColorMatrix matrix)
    {
        if (!Enum.IsDefined(matrix))
            throw new ArgumentOutOfRangeException(nameof(matrix), matrix, "Undefined color matrix.");
        _colorMatrix = matrix;
        return this;
    }

    public IPlayerBuilder WithPausedFrameCache(long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        _pausedFrameCacheBytes = maxBytes;
        return this;
    }

    public IPlayerBuilder WithNextItemPrepared(bool prepare = true)
    {
        _prepareNextItem = prepare;
        return this;
    }

    public IPlayerBuilder WithAudioActivation(bool activateAudioSink = true)
    {
        _activateAudioSink = activateAudioSink;
        return this;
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

    public async Task<IMediaPlayer> BuildPlayerAsync(
        CancellationToken cancellationToken = default
    )
    {
        RequireSinkForEachConfigurator();
        var videoSink = BranchComposition.ResolveVideoSink(_videoSink, _videoBranches.Count);
        var audioSink = BranchComposition.ResolveAudioSink(_audioSink, _audioBranches.Count);
        return await PlayerFactory.CreateAsync(
            initial: _clips,
            videoSink: videoSink,
            audioSink: audioSink,
            hardwareDecodeMode: _hwMode,
            yieldHardwareFrames: _yieldHardwareFrames,
            initialRepeatMode: _repeatMode,
            loggerFactory: _loggerFactory,
            activateAudioSink: _activateAudioSink,
            configureVideo: BranchComposition.Compose(_videoBranches, _videoConfigurator),
            configureAudio: BranchComposition.Compose(_audioBranches, _audioConfigurator),
            clock: _clock,
            latenessRecovery: _latenessRecovery,
            reconnectOptions: _reconnectOptions,
            timeProvider: _timeProvider,
            hardwareDevice: _hardwareDevice,
            preferredBackends: _preferredBackends,
            excludedCodecs: _excludedCodecs,
            decoderThreads: _decoderThreads,
            colorMatrix: _colorMatrix,
            pausedFrameCacheBytes: _pausedFrameCacheBytes,
            prepareNextItem: _prepareNextItem,
            cancellationToken: cancellationToken
        );
    }
}

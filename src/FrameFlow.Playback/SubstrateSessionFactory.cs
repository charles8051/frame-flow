// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Media;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Playback;

/// <summary>
/// Factory that creates <see cref="SubstrateSession"/> instances bound
/// to the configured <see cref="IVideoSink"/> / <see cref="IAudioSink"/>
/// and hardware-decode policy. Implements the controller-facing
/// <see cref="IPlaybackSessionFactory"/> contract, and creates the per-item
/// runtimes of a <see cref="PlaylistSession"/>.
/// </summary>
/// <remarks>
/// The factory captures the long-lived sinks + options + optional
/// consumer-side configurators at construction time and produces a
/// fresh session per controller load. The controller owns session
/// disposal. The factory owns one resource of its own: the hardware
/// device cache every session it creates borrows from, which lives as
/// long as the controller and is released by <see cref="Dispose"/>, after
/// the controller has disposed its session. The sinks it captured stay
/// the caller's.
/// </remarks>
internal sealed class SubstrateSessionFactory
    : IPlaybackSessionFactory,
        IPlaylistItemRuntimeFactory,
        IDisposable
{
    private readonly DecodeSettings _decode;
    private readonly ItemOpenSettings _openSettings;
    private readonly SubstrateMediaOpener _mediaOpener;
    private readonly IVideoSink? _videoSink;
    private readonly IAudioSink? _audioSink;
    private readonly ILoggerFactory _loggerFactory;

    // One per factory, because the factory owns the sink and the sink is what the
    // announcement is about. Every item it creates shares it (#287).
    private readonly VideoFormatAnnouncer _formatAnnouncer = new();

    // Beside it for the same reason: a run of failed calls is the sink's, not an item's (#703).
    private readonly VideoSinkFailures _sinkFailures = new();

    // The hardware devices every item this factory creates shares, one per backend, so an item
    // boundary does not create a device. None when the caller lends a device, which every item
    // borrows instead, or when hardware decode is disabled.
    private readonly HardwareDeviceCache? _deviceCache;

    /// <summary>
    /// The lateness-recovery tuning every session this factory creates carries, for the tests
    /// that check a caller's options reached here rather than being dropped on the way (#319).
    /// </summary>
    internal LatenessRecoveryOptions? LatenessRecovery => _openSettings.LatenessRecovery;

    /// <summary>The caller's backend order every session this factory creates carries (#532).</summary>
    internal IReadOnlyList<HardwareDecodeBackendKind> PreferredBackends => _decode.PreferredBackends;

    /// <summary>The caller's codec exclusions every session this factory creates carries.</summary>
    internal IReadOnlyList<string> ExcludedCodecs => _decode.ExcludedCodecs;

    /// <summary>The software decoders' thread count every item gets (#788).</summary>
    internal int DecoderThreads => _decode.DecoderThreads;

    /// <summary>The matrix choice every item's decoder gets (#841).</summary>
    internal ColorMatrix ColorMatrix => _decode.ColorMatrix;

    /// <summary>The most bytes of decoded frames each item keeps while it is paused (#56).</summary>
    internal long PausedFrameCacheBytes => _openSettings.PausedFrameCacheBytes;

    public SubstrateSessionFactory(
        IVideoSink? videoSink = null,
        IAudioSink? audioSink = null,
        HardwareDecodeMode hwMode = HardwareDecodeMode.Auto,
        FrameFlow.Media.HardwareDecodeCapabilities? hardwareDecodeCapabilities = null,
        ILoggerFactory? loggerFactory = null,
        Func<GraphChain<IVideoFrame>, GraphChain<IVideoFrame>>? videoConfigurator = null,
        Func<GraphChain<PcmAudioBuffer>, GraphChain<PcmAudioBuffer>>? audioConfigurator = null,
        bool? yieldHardwareFrames = null,
        LatenessRecoveryOptions? latenessRecovery = null,
        HardwareDevice? hardwareDevice = null,
        IReadOnlyList<HardwareDecodeBackendKind>? preferredBackends = null,
        IReadOnlyList<string>? excludedCodecs = null,
        int decoderThreads = 0,
        ColorMatrix colorMatrix = ColorMatrix.Auto,
        long pausedFrameCacheBytes = 0
    )
    {
        // Checked here rather than in the worker: this runs on the caller's thread,
        // inside PlaybackController.Create, so a contradictory pair fails next to the
        // line that wrote it instead of surfacing later as a playback fault.
        latenessRecovery?.Validate();
        _videoSink = videoSink;
        _audioSink = audioSink;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _decode = DecodeSettings.Normalize(
            hwMode: hwMode,
            hardwareCapabilities: hardwareDecodeCapabilities,
            yieldHardwareFrames: yieldHardwareFrames,
            hardwareDevice: hardwareDevice,
            preferredBackends: preferredBackends,
            excludedCodecs: excludedCodecs,
            decoderThreads: decoderThreads,
            colorMatrix: colorMatrix
        );
        _deviceCache = hardwareDevice is null && hwMode != HardwareDecodeMode.Disabled
            ? new HardwareDeviceCache(_loggerFactory.CreateLogger<HardwareDeviceCache>())
            : null;
        _openSettings = new ItemOpenSettings
        {
            Decode = _decode,
            VideoSink = _videoSink,
            AudioSink = _audioSink,
            PausedFrameCacheBytes = pausedFrameCacheBytes,
            DeviceCache = _deviceCache,
            VideoConfigurator = videoConfigurator,
            AudioConfigurator = audioConfigurator,
            LatenessRecovery = latenessRecovery,
            FormatAnnouncer = _formatAnnouncer,
            SinkFailures = _sinkFailures,
            LoggerFactory = _loggerFactory,
        };
        _mediaOpener = new SubstrateMediaOpener(_openSettings);
    }

    public IPlaybackSession CreateSession(IPlaybackClock clock, SessionCallbacks callbacks)
    {
        _sinkFailures.Reset();
        return Create(clock, callbacks);
    }

    /// <summary>
    /// Clears consecutive sink-failure counts on an explicit new session/reload while preserving
    /// report throttling (#839). Cross-item advances use <see cref="CreateItem"/> instead.
    /// </summary>
    internal void ResetSinkFailures() => _sinkFailures.Reset();

    public IPlaylistItemRuntime CreateItem(IPlaybackClock clock, SessionCallbacks callbacks) =>
        Create(clock, callbacks);

    public IPlaylistItemRuntime CreatePreparedItem(IPlaybackClock clock, SessionCallbacks callbacks) =>
        Create(clock, callbacks, detached: true);

    private SubstrateSession Create(IPlaybackClock clock, SessionCallbacks callbacks, bool detached = false)
    {
        ArgumentNullException.ThrowIfNull(clock);

        return new SubstrateSession(
            _videoSink,
            _audioSink,
            clock,
            callbacks,
            _mediaOpener,
            _loggerFactory
        )
        {
            LatenessRecovery = _openSettings.LatenessRecovery,
            DeviceCache = _deviceCache,
            Detached = detached,
        };
    }

    /// <summary>
    /// Releases the shared hardware devices. Decoders still open hold their own references, so
    /// this never pulls a device from under one.
    /// </summary>
    public void Dispose() => _deviceCache?.Dispose();
}

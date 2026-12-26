// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Media;
using Microsoft.Extensions.Logging;

namespace FrameFlow.Playback;

/// <summary>
/// Immutable decode configuration carried unchanged from session factories to the media opener (#832).
/// </summary>
internal sealed record DecodeSettings
{
    public static DecodeSettings Default { get; } = new();

    public HardwareDecodeMode HardwareMode { get; init; } = HardwareDecodeMode.Auto;

    // Null reaches the decoder, which resolves it to the process probe (#181).
    public HardwareDecodeCapabilities? HardwareCapabilities { get; init; }

    // Null: derived from the video path (#294).
    public bool? YieldHardwareFrames { get; init; }

    // Borrowed by the item's decoder; owned above the player, so it outlives the item.
    public HardwareDevice? HardwareDevice { get; init; }

    // The caller's order; empty defers to the sink's, then the platform's (#532).
    public IReadOnlyList<HardwareDecodeBackendKind> PreferredBackends { get; init; } = [];

    public IReadOnlyList<string> ExcludedCodecs { get; init; } = [];

    // The software decoder's thread count; 0 chooses from the processor count (#788).
    public int DecoderThreads { get; init; }

    // The matrix every frame converts with (#841).
    public ColorMatrix ColorMatrix { get; init; } = ColorMatrix.Auto;

    /// <summary>
    /// Builds a normalized settings value, copying caller-owned lists so later mutations do not
    /// affect subsequent item opens.
    /// </summary>
    public static DecodeSettings Normalize(
        HardwareDecodeMode hwMode = HardwareDecodeMode.Auto,
        HardwareDecodeCapabilities? hardwareCapabilities = null,
        bool? yieldHardwareFrames = null,
        HardwareDevice? hardwareDevice = null,
        IReadOnlyList<HardwareDecodeBackendKind>? preferredBackends = null,
        IReadOnlyList<string>? excludedCodecs = null,
        int decoderThreads = 0,
        ColorMatrix colorMatrix = ColorMatrix.Auto
    ) =>
        new()
        {
            HardwareMode = hwMode,
            HardwareCapabilities = hardwareCapabilities,
            YieldHardwareFrames = yieldHardwareFrames,
            HardwareDevice = hardwareDevice,
            PreferredBackends = preferredBackends is null ? [] : [.. preferredBackends],
            ExcludedCodecs = excludedCodecs is null ? [] : [.. excludedCodecs],
            DecoderThreads = decoderThreads,
            ColorMatrix = colorMatrix,
        };
}

/// <summary>
/// Long-lived sink, configurator, and decode settings shared across items opened by a factory (#832, #825).
/// </summary>
internal sealed record ItemOpenSettings
{
    public required DecodeSettings Decode { get; init; }

    public IVideoSink? VideoSink { get; init; }

    public IAudioSink? AudioSink { get; init; }

    public long PausedFrameCacheBytes { get; init; }

    public HardwareDeviceCache? DeviceCache { get; init; }

    public Func<GraphChain<IVideoFrame>, GraphChain<IVideoFrame>>? VideoConfigurator { get; init; }

    public Func<GraphChain<PcmAudioBuffer>, GraphChain<PcmAudioBuffer>>? AudioConfigurator { get; init; }

    public LatenessRecoveryOptions? LatenessRecovery { get; init; }

    public VideoFormatAnnouncer? FormatAnnouncer { get; init; }

    public VideoSinkFailures? SinkFailures { get; init; }

    public required ILoggerFactory LoggerFactory { get; init; }
}

/// <summary>
/// Opens an item's <see cref="SubstrateMedia"/> using the immutable <see cref="ItemOpenSettings"/>
/// constructed once by its factory (#832, #825).
/// </summary>
internal sealed class SubstrateMediaOpener(ItemOpenSettings settings) : IItemMediaOpener
{
    public ItemOpenSettings Settings { get; } = settings;

    public async ValueTask<IItemMedia> OpenAsync(
        IMediaSource source,
        ItemOpenContext context,
        CancellationToken cancellationToken
    ) => await SubstrateMedia.OpenAsync(source, Settings, context, cancellationToken).ConfigureAwait(false);
}

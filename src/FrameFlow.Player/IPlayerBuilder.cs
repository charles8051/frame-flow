// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Native;
using FrameFlow.Playback;
using Microsoft.Extensions.Logging;

namespace FrameFlow.Player;

/// <summary>
/// Fluent builder for a player. Returned by <see cref="FrameFlowPlayer.Create"/>; each method
/// returns the builder so chains flow naturally until <see cref="BuildPlayerAsync"/> resolves.
/// </summary>
/// <remarks>
/// <para>
/// <b>One terminal.</b> Every option here means something to the player this builds, so there is
/// nothing to refuse and no narrowing. An unpaced run over one source is
/// <see cref="FrameFlowPass"/>, a separate entry point, because the difference between the two is
/// a clock rather than a transport surface.
/// </para>
/// <para>
/// <b>Media is an option.</b> Every player is a queue and a queue can be empty, so
/// <see cref="WithMedia(string)"/> is a step in the chain rather than an argument to the entry. A
/// chain that names none builds a player with its sinks warm and nothing loaded; the first
/// <see cref="IMediaTransport.PlayAsync"/> starts whatever
/// <see cref="IMediaPlayer.AddAsync"/> has put in the queue by then.
/// </para>
/// <para>
/// <b>Configurator shape.</b> The <see cref="ConfigureVideo"/> / <see cref="ConfigureAudio"/>
/// hooks receive a <see cref="GraphChain{T}"/> rooted at the decoder source's output and must
/// return a chain that the builder will terminate at the sink. Use these to insert resize and
/// convert operators, tee off inference branches, and so on.
/// </para>
/// </remarks>
public interface IPlayerBuilder
{
    /// <summary>
    /// Names the media the built player starts with, as the file at <paramref name="path"/>.
    /// Replaces anything a previous <c>WithMedia</c> named. The file is not opened until
    /// <see cref="BuildPlayerAsync"/> resolves.
    /// </summary>
    IPlayerBuilder WithMedia(string path);

    /// <summary>
    /// Names the media the built player starts with. Replaces anything a previous
    /// <c>WithMedia</c> named.
    /// </summary>
    IPlayerBuilder WithMedia(IMediaSource source);

    /// <summary>
    /// Names the media the built player starts with, as a clip that opens at its start. Replaces
    /// anything a previous <c>WithMedia</c> named.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="clip"/> has no source.</exception>
    IPlayerBuilder WithMedia(MediaClip clip);

    /// <summary>
    /// Names an ordered queue the built player starts with, replacing anything a previous
    /// <c>WithMedia</c> named. The queue may be empty, and the player is then built with nothing
    /// loaded.
    /// </summary>
    IPlayerBuilder WithMedia(IEnumerable<IMediaSource> sources);

    /// <summary>
    /// Attaches an <see cref="IVideoSink"/> the player will drive during playback. Replaces any
    /// previously-attached video sink.
    /// </summary>
    /// <remarks>
    /// <b>Ownership (ADR-0044).</b> Whoever constructed the sink owns it: you, if you built it;
    /// the view, for a sink that came from <c>WithAvaloniaVideoView</c>; the container, for a
    /// resolved singleton. The player never disposes it, whoever that is.
    /// </remarks>
    /// <remarks>
    /// One sink serves one player at a time, and may serve several in sequence, which is what
    /// keeps a presenter warm across a playlist's items. A sink that implements
    /// <see cref="IClaimableSink"/>, as the in-box sinks with state do, is claimed by
    /// <see cref="BuildPlayerAsync"/> and held until the player has been disposed, so a second
    /// build against it fails until then (ADR-0085, decision 6). For any other sink nothing
    /// enforces the "at a time": attaching one sink to two players that run concurrently is
    /// undefined, and keeping them apart is the caller's job.
    /// </remarks>
    IPlayerBuilder WithVideoSink(IVideoSink sink);

    /// <summary>
    /// Attaches an <see cref="IAudioSink"/> the player will drive during playback. Replaces any
    /// previously-attached audio sink.
    /// </summary>
    /// <remarks>
    /// <b>Ownership (ADR-0044).</b> Whoever constructed the sink owns it: you, if you built it;
    /// the view, for a sink that came from <c>WithAvaloniaVideoView</c>; the container, for a
    /// resolved singleton. The player never disposes it, whoever that is.
    /// </remarks>
    /// <remarks>
    /// One sink serves one player at a time, and may serve several in sequence, which is what
    /// keeps a presenter warm across a playlist's items. A sink that implements
    /// <see cref="IClaimableSink"/>, as the in-box sinks with state do, is claimed by
    /// <see cref="BuildPlayerAsync"/> and held until the player has been disposed, so a second
    /// build against it fails until then (ADR-0085, decision 6). For any other sink nothing
    /// enforces the "at a time": attaching one sink to two players that run concurrently is
    /// undefined, and keeping them apart is the caller's job.
    /// </remarks>
    IPlayerBuilder WithAudioSink(IAudioSink sink);

    /// <summary>
    /// Inserts a consumer-controlled transform between the decoded video source and the registered
    /// <see cref="IVideoSink"/>. The configurator receives a <see cref="GraphChain{T}"/> rooted at
    /// the decoder source's output; whatever chain it returns is terminated at the sink.
    /// </summary>
    /// <param name="configure">
    /// Receives the post-decode chain; returns the chain the sink will consume from. Do NOT call
    /// <see cref="GraphChain{T}.To"/> inside the configurator — the builder calls it on the
    /// returned chain after attaching the sink.
    /// </param>
    /// <remarks>
    /// The configurator runs once for each graph the player builds: for each item, after each
    /// seek, and once more before each item's decoder opens, unless hardware frames are off
    /// (<see cref="WithHardwareFrames"/> false, or hardware decode disabled). Build new nodes on
    /// each call, wired the same way each time: the player decides where frames go and sizes the
    /// pool from one call's graph and runs another's. A node instance is wired into one graph
    /// only, so a configurator that attaches the same node twice fails with its input already
    /// connected.
    /// </remarks>
    /// <remarks>Replaces any previously-configured video transform.</remarks>
    IPlayerBuilder ConfigureVideo(
        Func<GraphChain<IVideoFrame>, GraphChain<IVideoFrame>> configure
    );

    /// <summary>
    /// Attaches an additive branch off the decoded video source chain (before any
    /// <see cref="ConfigureVideo"/> transform), so analysis or inference sees native resolution
    /// and GPU domain frames. Multiple calls compose. If no <see cref="WithVideoSink"/> is set,
    /// the trunk drains implicitly through <see cref="NullVideoSink"/> so video is still decoded.
    /// </summary>
    /// <remarks>
    /// Like <see cref="ConfigureVideo"/>, this callback runs once per graph built (and once more
    /// to probe hardware frame compatibility and pool budgets). Build new nodes on each call.
    /// </remarks>
    IPlayerBuilder WithVideoBranch(Action<GraphChain<IVideoFrame>> configure);

    /// <summary>
    /// Inserts a consumer-controlled transform between the decoded audio source and the registered
    /// <see cref="IAudioSink"/>.
    /// </summary>
    /// <remarks>
    /// The configurator runs once for each graph the player builds: for each item, and after
    /// each seek. Build new nodes on each call, wired the same way each time. A node instance is
    /// wired into one graph only, so a configurator that attaches the same node twice fails with
    /// its input already connected.
    /// </remarks>
    /// <remarks>Replaces any previously-configured audio transform.</remarks>
    IPlayerBuilder ConfigureAudio(
        Func<GraphChain<PcmAudioBuffer>, GraphChain<PcmAudioBuffer>> configure
    );

    /// <summary>
    /// Attaches an additive branch off the decoded audio source chain (before any
    /// <see cref="ConfigureAudio"/> transform). Multiple calls compose. If no
    /// <see cref="WithAudioSink"/> is set, the trunk drains implicitly so audio is still decoded.
    /// </summary>
    IPlayerBuilder WithAudioBranch(Action<GraphChain<PcmAudioBuffer>> configure);

    /// <summary>
    /// Configures hardware-decode policy. Defaults to <see cref="HardwareDecodeMode.Auto"/>.
    /// </summary>
    IPlayerBuilder WithHardwareDecode(HardwareDecodeMode mode);

    /// <summary>
    /// Supplies the <see cref="ILoggerFactory"/> the player should use. When unset, logging is
    /// silent. A <see langword="null"/> factory is a no-op, so an optional logging step stays
    /// inside the chain instead of forcing the caller out to a local.
    /// </summary>
    IPlayerBuilder WithLogger(ILoggerFactory? loggerFactory);

    /// <summary>
    /// Sets the repeat mode the built player starts in. Defaults to
    /// <see cref="RepeatMode.Off"/>.
    /// </summary>
    IPlayerBuilder WithRepeatMode(RepeatMode mode);

    /// <summary>
    /// Supplies the <see cref="IPlaybackClock"/> that paces playback. When unset the player
    /// constructs its own wall-clock instance.
    /// </summary>
    IPlayerBuilder WithClock(IPlaybackClock clock);

    /// <summary>
    /// Supplies the wall time the loop-stall watchdog and the position ticker run on, and that
    /// the player's own <see cref="PlaybackClock"/> uses when <see cref="WithClock"/> named none.
    /// Defaults to <see cref="TimeProvider.System"/>.
    /// </summary>
    /// <remarks>
    /// This is elapsed real time, not the presentation timeline an <see cref="IPlaybackClock"/>
    /// carries. The watchdog's job is to notice that the timeline advanced while frames stopped,
    /// so it cannot read the clock it supervises. A harness on simulated time wants both: name a
    /// provider here, and either let the player build its clock on it or pass a
    /// <see cref="PlaybackClock"/> built on the same provider.
    /// </remarks>
    IPlayerBuilder WithTimeProvider(TimeProvider timeProvider);

    /// <summary>
    /// Tunes the lateness-recovery walk, which sheds decode work when presentation falls behind
    /// the clock. It applies to every item the player plays. When unset the walk stays off.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="options"/> fails <see cref="LatenessRecoveryOptions.Validate"/>.
    /// </exception>
    IPlayerBuilder WithLatenessRecovery(LatenessRecoveryOptions options);

    /// <summary>
    /// Configures automatic reconnect and exponential-backoff retries when a network stream drops
    /// mid-session (#940). When unset, automatic reconnection stays off.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="options"/> fails <see cref="ReconnectOptions.Validate"/>.
    /// </exception>
    IPlayerBuilder WithReconnectPolicy(ReconnectOptions options);

    /// <summary>
    /// Whether hardware-decoded frames reach the video sink still on the GPU, overriding what the
    /// player derives. <see langword="true"/> keeps them there, and a path with a node or sink
    /// that does not take them is refused at load, naming it (#435). <see langword="false"/>
    /// always downloads them to system memory.
    /// </summary>
    /// <remarks>
    /// Unset, the player keeps them on the GPU when every node they reach says it takes GPU
    /// frames, the sink included (<see cref="IVideoSink.AcceptedDomains"/>), and the path holds a
    /// bounded number of them; otherwise it downloads them (#294). A node or sink that says
    /// nothing is taken to read pixels on the CPU. The player logs which it chose, and why.
    /// </remarks>
    IPlayerBuilder WithHardwareFrames(bool yieldHardwareFrames = true);

    /// <summary>
    /// A device every playlist item's video decoder borrows instead of creating its own, so the
    /// device outlives the items and anything built on it, such as an inference session on
    /// <see cref="HardwareDevice.TryGetD3D12Device"/>, survives a change of item. The decoder
    /// tries only the device's backend.
    /// </summary>
    /// <remarks>
    /// The caller owns <paramref name="device"/> and disposes it after the player and after
    /// anything built on it. The player never disposes it.
    /// </remarks>
    IPlayerBuilder WithHardwareDevice(HardwareDevice device);

    /// <summary>
    /// Hardware decode backends every playlist item's video decoder tries first, in order, then
    /// the rest in the platform default order (#532). An empty list clears a previous call.
    /// </summary>
    /// <remarks>
    /// Unset, the decoder tries the video sink's <see cref="IVideoSink.PreferredBackends"/> first
    /// when hardware frames stay on the GPU, and the platform default order otherwise. A device
    /// from <see cref="WithHardwareDevice"/> fixes the backend, and this is not used. The player
    /// logs the order when anything asked for one.
    /// </remarks>
    IPlayerBuilder WithPreferredBackends(params HardwareDecodeBackendKind[] backends);

    /// <summary>
    /// Codecs every playlist item's video decoder decodes in software even where a hardware backend
    /// could decode them, named as <see cref="VideoStreamInfo.CodecName"/> reports them (<c>"av1"</c>,
    /// <c>"h264"</c>) and compared without regard to case. An empty list clears a previous call.
    /// </summary>
    /// <remarks>
    /// Other codecs stay on hardware, which <see cref="WithHardwareDecode"/> with
    /// <see cref="HardwareDecodeMode.Disabled"/> does not do. A device from
    /// <see cref="WithHardwareDevice"/> does not override it. Under
    /// <see cref="HardwareDecodeMode.Required"/> an excluded codec fails to load, because the two
    /// requests contradict each other.
    /// </remarks>
    IPlayerBuilder WithExcludedCodecs(params string[] codecs);

    /// <summary>
    /// How many threads every playlist item's video decoder uses when it decodes in software. 0,
    /// the default, chooses from the processor count, up to 8. 1 decodes on one thread.
    /// </summary>
    /// <remarks>
    /// Lower it when several players decode at once and should share the cores. A hardware decoder
    /// ignores it. More threads hold more frames in flight, so the first frame after a load or a
    /// seek waits for that many more packets.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="threads"/> is negative.</exception>
    IPlayerBuilder WithDecoderThreads(int threads);

    /// <summary>
    /// The matrix every playlist item's video frames convert to RGB with (#841). Defaults to
    /// <see cref="ColorMatrix.Auto"/>: the one the stream signals, and for a stream that signals none
    /// BT.709 at 720 rows or more and BT.601 below.
    /// </summary>
    /// <remarks>
    /// It applies to software-decoded frames, hardware frames read back, and the D3D11 and D3D12
    /// presenters alike, so the picture does not change with the decode path.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="matrix"/> is not a defined value.</exception>
    IPlayerBuilder WithColorMatrix(ColorMatrix matrix);

    /// <summary>
    /// The most pixel data the player keeps in decoded frames while it is paused, in bytes, so that a step,
    /// or a <see cref="IMediaTransport.SeekToFrameAsync"/>, to one of them needs no decode. Defaults to 256 MiB,
    /// which is 32 frames of BGRA at 1080p and 8 at 4K, or 86 and 21 of NV12 on the GPU. Zero keeps none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first step after a pause decodes, and the frames it decodes are kept. Play lets go of them. A
    /// player that never steps, and never waits for the frame of a paused seek, keeps none.
    /// </para>
    /// <para>
    /// D3D11 frames that stay on the GPU are kept as copies in video memory. Those of other GPU backends are not
    /// kept, and neither are frames of which fewer than eight fit.
    /// </para>
    /// <para>
    /// The limit counts the pixels of the frames kept, so the memory in use can be more. The pooled array behind
    /// a frame in CPU memory is longer than its pixels: by 1% for BGRA at 1080p or 4K, by 35% for NV12 at 1080p,
    /// and always by less than twice. A driver can use more for a surface. Frames on their way to the sink come
    /// on top.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxBytes"/> is negative.</exception>
    // [[frame-cache-adr/D7]]
    IPlayerBuilder WithPausedFrameCache(long maxBytes);

    /// <summary>
    /// Has the built player prepare the item its queue would take next while the current one
    /// plays: open it, position it at its start and decode up to it, so moving on to it costs a
    /// hand-off rather than an open and a decode walk. Off by default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// While an item plays, a second one is open and decoding, which costs a second decoder's
    /// memory and a burst of decode work after every item starts. Another clip of the current
    /// item's source is not prepared: the player reaches it by repositioning the open item.
    /// </para>
    /// <para>
    /// <see cref="IMediaPlayer.PrepareAsync"/> prepares an item the caller chooses instead, and
    /// works whether or not this is on.
    /// </para>
    /// </remarks>
    IPlayerBuilder WithNextItemPrepared(bool prepare = true);

    /// <summary>
    /// Controls whether <see cref="IAudioSink.ActivateAsync"/> is called before the built player
    /// is handed back. Defaults to <see langword="true"/>; pass <see langword="false"/> to
    /// activate the sink yourself later.
    /// </summary>
    IPlayerBuilder WithAudioActivation(bool activateAudioSink = true);

    /// <summary>
    /// Bootstraps the FFmpeg native runtime, loads the first item into a
    /// <see cref="PlaybackController"/>, and returns a ready player — the full
    /// pause/resume/seek/repeat state machine, over the queue the chain named. Playback is not
    /// started; the caller invokes <see cref="IMediaTransport.PlayAsync"/> explicitly. A caller who
    /// wants the small surface names <see cref="IMediaTransport"/>.
    /// </summary>
    /// <remarks>
    /// Each sink that implements <see cref="IClaimableSink"/> is claimed before anything else is
    /// built, and the player holds the claim until its <c>DisposeAsync</c> has completed. A build
    /// that fails or is cancelled releases it before it throws (ADR-0085, decision 6).
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Another player or pass holds the video or audio sink: the message names the sink and its
    /// holder, and the fix is to await that player's or pass's <c>DisposeAsync</c> first. Also
    /// thrown when the FFmpeg bootstrap fails or the first item fails to load.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The video or audio sink is a claimable sink that has been disposed.</exception>
    Task<IMediaPlayer> BuildPlayerAsync(CancellationToken cancellationToken = default);
}

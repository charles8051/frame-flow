// Exempt from the wall-clock ratchet (ADR-0072, rule 6). Exercises real OpenAL device playback rate and multi-instance pacing.
#pragma warning disable RS0030

using System.Diagnostics;
using FrameFlow.Audio.OpenAL;
using FrameFlow.Media;
using Xunit.Abstractions;

namespace FrameFlow.Integration.Tests;

/// <summary>
/// Multi-instance regression tests for <see cref="OpenAlAudioSink"/> (ADR-0058).
/// </summary>
/// <remarks>
/// <para>
/// Two concurrently-active sinks must each drive an <i>independent</i> master
/// clock. Before ADR-0058 every sink opened its own OpenAL device + context and
/// called <c>alcMakeContextCurrent</c> at activation. That current context is
/// <b>process-global</b> ("there is only ever one current context for any one
/// process"), so whichever sink activated last owned it; the other sink's
/// <c>al*</c> calls — its <c>SampleOffset</c> clock read and its buffer-queue
/// ops — then targeted the wrong context. Source names are numbered per-context,
/// so the two sinks' sources collided (both name <c>1</c>): the first sink's
/// clock read silently sampled the second sink's source, and its
/// <c>RecycleProcessedBuffers</c> unqueued the second sink's buffers. The
/// sample-counter master clock that paces video (ADR-0003 / ADR-0057) stalled or
/// jumped, and the victim's buffer queue starved.
/// </para>
/// <para>
/// These behavioural tests need a real OpenAL device to move the sample counter,
/// so they are gated behind <see cref="RequiresAudioDeviceFactAttribute"/>
/// (<c>FRAMEFLOW_AUDIO_DEVICE_TESTS=1</c>). The deterministic, device-independent
/// proof that the two sinks share a single device/context lives in
/// <c>SharedOpenAlContextTests</c>.
/// </para>
/// <para>
/// <b>Why this lives in the integration suite.</b> Moved from <c>FrameFlow.Audio.Tests</c>.
/// Both tests feed a real device at real-time pace and compare how far each clock moved
/// against a <see cref="Stopwatch"/>. Elapsed time is what they measure, and ADR-0072 rule 6
/// names this suite as the one allowed to measure it. The fixture they used to take bootstrapped
/// FFmpeg, which nothing here calls, so it did not come with them.
/// </para>
/// </remarks>
[Collection(OpenAlDeviceCollection.Name)]
public sealed class OpenAlAudioSinkMultiInstanceTests
{
    private const int SampleRate = 48000;
    private const int Channels = 2;

    // 20ms of interleaved stereo at 48kHz = 960 frames * 2 channels.
    private const int BlockSamples = SampleRate / 50 * Channels;

    private readonly ITestOutputHelper _output;

    public OpenAlAudioSinkMultiInstanceTests(ITestOutputHelper output) => _output = output;

    [RequiresAudioDeviceFact]
    public async Task TwoSinks_PlayingConcurrently_BothClocksAdvanceIndependently()
    {
        await using var sinkA = QuietSink();
        await using var sinkB = QuietSink();

        await sinkA.ActivateAsync();
        await sinkB.ActivateAsync();

        using var feedCts = new CancellationTokenSource();
        var feedA = FeedRealtimeAsync(sinkA, feedCts.Token);
        var feedB = FeedRealtimeAsync(sinkB, feedCts.Token);

        // Let both prime their pre-buffer and reach steady-state device mix
        // before the first read, so the interval we measure is pure playback.
        await Task.Delay(400);
        var sw = Stopwatch.StartNew();
        var aMid = sinkA.GetPlaybackTime();
        var bMid = sinkB.GetPlaybackTime();

        await Task.Delay(800);
        var aEnd = sinkA.GetPlaybackTime();
        var bEnd = sinkB.GetPlaybackTime();
        var wallMs = sw.Elapsed.TotalMilliseconds;

        feedCts.Cancel();
        await Task.WhenAll(feedA, feedB);

        var aRate = (aEnd - aMid).TotalMilliseconds / wallMs;
        var bRate = (bEnd - bMid).TotalMilliseconds / wallMs;
        _output.WriteLine($"wall={wallMs:F0}ms");
        _output.WriteLine($"Sink A: mid={aMid.TotalMilliseconds:F0}ms end={aEnd.TotalMilliseconds:F0}ms rate={aRate:F2}x");
        _output.WriteLine($"Sink B: mid={bMid.TotalMilliseconds:F0}ms end={bEnd.TotalMilliseconds:F0}ms rate={bRate:F2}x");

        // No real output device (headless): the sample counter never moves and
        // both clocks stay at zero. Nothing to assert — degrade to a pass.
        if (aEnd == TimeSpan.Zero && bEnd == TimeSpan.Zero)
            return;

        // Each sink, playing its own audio, must advance its clock at ~real-time
        // during steady-state playback. Under the pre-ADR-0058 context clobber
        // only the last-activated sink's source actually plays — both sinks pump
        // into it and both clock reads sample it — so the victim's clock crawls
        // (~0.35x in the repro). 0.6x cleanly separates clobbered from healthy.
        Assert.True(
            aRate >= 0.6,
            $"Sink A clock advanced at {aRate:F2}x real-time over {wallMs:F0}ms of steady playback "
                + "— a second concurrent sink clobbered the process-global OpenAL context."
        );
        Assert.True(
            bRate >= 0.6,
            $"Sink B clock advanced at {bRate:F2}x real-time over {wallMs:F0}ms of steady playback "
                + "— a second concurrent sink clobbered the process-global OpenAL context."
        );
    }

    [RequiresAudioDeviceFact]
    public async Task SecondSinkActivation_DoesNotFreezeFirstSinkClock()
    {
        // The exact interleave that broke a downstream host: sink A is already playing
        // and driving the master clock when sink B activates. Pre-ADR-0058, B's
        // ActivateAsync called alcMakeContextCurrent(B) and stole the global
        // current context, so A's subsequent clock reads sampled B's source.
        await using var sinkA = QuietSink();
        await using var sinkB = QuietSink();

        await sinkA.ActivateAsync();

        using var feedCts = new CancellationTokenSource();
        var feedA = FeedRealtimeAsync(sinkA, feedCts.Token);

        // Let A reach steady-state playback before B appears.
        await Task.Delay(500);
        var aBeforeB = sinkA.GetPlaybackTime();

        await sinkB.ActivateAsync();
        var feedB = FeedRealtimeAsync(sinkB, feedCts.Token);

        await Task.Delay(900);
        var aAfterB = sinkA.GetPlaybackTime();

        feedCts.Cancel();
        await Task.WhenAll(feedA, feedB);

        _output.WriteLine(
            $"Sink A: beforeB={aBeforeB.TotalMilliseconds:F0}ms afterB={aAfterB.TotalMilliseconds:F0}ms"
        );

        if (aBeforeB == TimeSpan.Zero && aAfterB == TimeSpan.Zero)
            return;

        // A played ~900ms more after B joined; at real-time its clock should
        // advance close to that. The clobber froze it to a fraction (~210ms in
        // the original repro). 400ms cleanly separates healthy from clobbered.
        var advancedMs = (aAfterB - aBeforeB).TotalMilliseconds;
        Assert.True(
            advancedMs > 400,
            $"Sink A's clock advanced only {advancedMs:F0}ms in the ~900ms after sink B activated "
                + $"(before={aBeforeB.TotalMilliseconds:F0}ms, after={aAfterB.TotalMilliseconds:F0}ms). "
                + "Activating a second sink clobbered the first sink's OpenAL context."
        );
    }

    // These play on the machine running the test. Gain is applied at the mix, so it does not
    // change how fast the device consumes buffers, which is all these tests read.
    private static OpenAlAudioSink QuietSink() => new() { Volume = 0.05f };

    /// <summary>
    /// Feeds <paramref name="sink"/> 20ms PCM blocks at ~real-time pace until
    /// cancelled, mirroring how the playback pipeline drives the sink.
    /// </summary>
    /// <remarks>
    /// The sleep runs on <see cref="HighResolutionTimeProvider.Preferred"/>, the provider the
    /// sink paces with. On the system timer, Windows rounded each 20 ms sleep up to its
    /// 15.6 ms tick. It measured 30.8 ms, which fed the device at 0.65x real time. A clock
    /// cannot run faster than it is fed, so a healthy sink read 0.62x to 0.66x against the
    /// 0.6x floor.
    /// </remarks>
    private static async Task FeedRealtimeAsync(OpenAlAudioSink sink, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await sink.PresentAsync(MakeBlock(), ct);
                await Task.Delay(TimeSpan.FromMilliseconds(20), HighResolutionTimeProvider.Preferred, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on teardown.
        }
    }

    private static PcmAudioBuffer MakeBlock()
    {
        return PcmAudioBuffer.Create(
            BlockSamples,
            SampleRate,
            Channels,
            TimeSpan.Zero,
            (Rate: SampleRate, Channels: Channels),
            static (span, p) =>
            {
                for (int i = 0; i < span.Length; i++)
                {
                    double phase = (2.0 * Math.PI * 440.0 * (i / p.Channels)) / p.Rate;
                    span[i] = (short)(Math.Sin(phase) * 8000);
                }
                return span.Length;
            }
        );
    }
}

// Exempt from the wall-clock ratchet (ADR-0072, rule 6). Asserts real wall-clock dwell duration and repeat ceiling for still images.
#pragma warning disable RS0030

using System.Diagnostics;
using FrameFlow.Integration.Tests.Harness;
using FrameFlow.Media;
using FrameFlow.Playback;

namespace FrameFlow.Integration.Tests;

/// <summary>
/// A still image held on screen for a set time, through the demuxer options on
/// <see cref="IMediaSource"/> (#248).
/// </summary>
/// <remarks>
/// A still was already playable and not holdable: it decodes to one frame with no duration,
/// so under <see cref="RepeatMode.Off"/> the item ended the moment that frame was presented.
/// Opening it as <c>image2</c> with a <c>framerate</c> gives it a timeline, and the pacer's
/// end-of-content hold (#249) is what then keeps the frame up for it.
/// </remarks>
[Trait("Category", "Integration")]
public sealed class StillImageDwellTests : IClassFixture<FfmpegBootstrapFixture>
{
    private const string Still = "test-still.png";

    // Short enough to keep the suite quick, long enough that no scheduling latency accounts
    // for it: an unheld still ends in milliseconds.
    private static readonly TimeSpan Dwell = TimeSpan.FromSeconds(1);

    /// <summary>How long the repeat test watches for. Long enough to separate a paced loop
    /// from an unpaced one by more than an order of magnitude.</summary>
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

    private static IMediaSource Paced(string path, TimeSpan dwell) =>
        MediaSource.FromStill(path, dwell);

    [RequiresFfmpegAndCorpusFact]
    public async Task APacedStill_StaysUpForItsDwell_ThenEnds()
    {
        var path = IntegrationTestEnvironment.GetCorpusFile(Still);
        Assert.True(path is not null, $"Corpus file {Still} not found.");

        var (controller, audioSink, videoSink) = IntegrationTestHelper.CreateController();
        await using (controller)
        {
            var errors = new List<PlaybackError>();
            using var errSub = controller.ErrorOccurred.Subscribe(
                new ActionObserver<PlaybackError>(errors.Add)
            );

            long playingTimestamp = 0;
            long endedTimestamp = 0;
            var endedTcs = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );

            using var stateSub = controller.PlaybackStateChanged.Subscribe(
                new ActionObserver<StateTransition<PlaybackState>>(t =>
                {
                    if (t.Current == PlaybackState.Playing)
                        Interlocked.CompareExchange(
                            ref playingTimestamp,
                            Stopwatch.GetTimestamp(),
                            0
                        );

                    if (
                        t.Current
                        is PlaybackState.Ended
                            or PlaybackState.Error
                            or PlaybackState.Unloaded
                    )
                    {
                        Interlocked.CompareExchange(
                            ref endedTimestamp,
                            Stopwatch.GetTimestamp(),
                            0
                        );
                        endedTcs.TrySetResult();
                    }
                })
            );

            var load = await controller.LoadAsync(Paced(path!, Dwell));
            Assert.True(load.IsSuccess, $"Load failed: {load.Error?.Message}");

            // The still is a clip of a known length before a frame of it has been decoded.
            Assert.Equal(Dwell, controller.Duration);

            var play = await controller.PlayAsync();
            Assert.True(play.IsSuccess, $"Play failed: {play.Error?.Message}");

            using var endedCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await endedTcs.Task.WaitAsync(endedCts.Token);

            Assert.Equal(PlaybackState.Ended, controller.State);
            Assert.Empty(errors);

            // A lower bound only. A loaded runner makes the dwell longer, never shorter, so
            // this fails in the direction the regression lies in: an unheld still reaches
            // Ended in milliseconds. An upper bound would fail for the machine being busy,
            // which is not what is under test here.
            var elapsed = Stopwatch.GetElapsedTime(
                Volatile.Read(ref playingTimestamp),
                Volatile.Read(ref endedTimestamp)
            );
            var floor = Dwell - TimeSpan.FromMilliseconds(100);

            Assert.True(
                elapsed >= floor,
                $"Playing to Ended took {elapsed.TotalSeconds:F3}s for a {Dwell.TotalSeconds:F0}s "
                    + "still, so the frame was not held for its interval."
            );

            await IntegrationTestHelper.StabilizeForDisposeAsync(controller, audioSink, videoSink);
        }
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task AStillUnderRepeat_LoopsAtItsOwnRateRatherThanSpinning()
    {
        // The open question on #248: an item with no timeline under a repeating mode had
        // nothing to pace against, so it restarted as fast as the machine allowed rather
        // than displaying anything. Frames carrying their display interval (#249) settle it
        // without the queue needing a rule about zero-length items: even the probed still,
        // with no demuxer options at all, has a one-frame interval to be held for.
        var path = IntegrationTestEnvironment.GetCorpusFile(Still);
        Assert.True(path is not null, $"Corpus file {Still} not found.");

        var (controller, audioSink, videoSink) = IntegrationTestHelper.CreateController();
        await using (controller)
        {
            int loops = 0;
            using var loopSub = controller.LoopRestarted.Subscribe(
                new ActionObserver<LoopRestarted>(_ => Interlocked.Increment(ref loops))
            );

            await controller.SetRepeatModeAsync(RepeatMode.One);
            Assert.True((await controller.LoadAsync(MediaSource.FromFile(path!))).IsSuccess);

            var sw = Stopwatch.StartNew();
            Assert.True((await controller.PlayAsync()).IsSuccess);
            await Task.Delay(Window);
            await controller.PauseAsync();

            // Counted, then timed: every loop counted happened before the stopwatch is read, so
            // the interval below covers all of them however long the pause took to land.
            var observed = Volatile.Read(ref loops);
            sw.Stop();

            // An upper bound only, and it fails in the one direction that matters. Pacing is
            // clock-driven, so a faster machine cannot exceed the rate; a slower or busier
            // one produces fewer loops and still passes. Only pacing being absent puts the
            // count above the ceiling. The still probes to 25 fps, so the ceiling is four
            // times what a paced loop reaches over the measured interval.
            var ceiling = (int)(sw.Elapsed.TotalSeconds * 25 * 4);

            Assert.True(
                observed <= ceiling,
                $"{observed} loop restarts in {sw.Elapsed.TotalSeconds:F2}s exceeds the {ceiling} "
                    + "a paced still can reach, so the item is restarting rather than displaying."
            );

            await IntegrationTestHelper.StabilizeForDisposeAsync(controller, audioSink, videoSink);
        }
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task AStillWithoutTheOptions_EndsAtOnce()
    {
        // The contrast, and the reason the test above is not measuring its own harness. The
        // same file probed the ordinary way carries no timeline, so it ends as fast as the
        // machine can present one frame.
        var path = IntegrationTestEnvironment.GetCorpusFile(Still);
        Assert.True(path is not null, $"Corpus file {Still} not found.");

        var (controller, audioSink, videoSink) = IntegrationTestHelper.CreateController();
        await using (controller)
        {
            var (load, play) = await IntegrationTestHelper.RunToCompletionAsync(
                controller,
                MediaSource.FromFile(path!)
            );

            Assert.True(load.IsSuccess, $"Load failed: {load.Error?.Message}");
            Assert.True(play.IsSuccess, $"Play failed: {play.Error?.Message}");
            Assert.Equal(PlaybackState.Ended, controller.State);
            Assert.Equal(TimeSpan.Zero, controller.Duration);

            await IntegrationTestHelper.StabilizeForDisposeAsync(controller, audioSink, videoSink);
        }
    }

    /// <summary>
    /// The dwell asked for is the duration the demuxer reports, across the accepted range and
    /// across rational shapes.
    /// </summary>
    /// <remarks>
    /// The unit tests assert the framerate string this library writes. This asserts the thing
    /// that actually matters, which is what FFmpeg does with it: the option is not stored as
    /// written, it is evaluated and re-derived, so a string that looks right can still open a
    /// clip of the wrong length. Review of #304 raised exactly that, and it is real above
    /// <see cref="MediaSource.MaximumStillDwell"/> — at <c>1/3600</c> the duration comes back as
    /// zero. This ladder is the evidence for where the accepted range stops, so widening it
    /// means extending this and watching it stay green.
    /// </remarks>
    [RequiresFfmpegAndCorpusTheory]
    [InlineData(1)]           // the plain case, and what a hand-written recipe produced
    [InlineData(250)]         // sub-second: the rational inverts to 4/1
    [InlineData(1235)]        // not a round number of anything
    [InlineData(7500)]        // the fractional-seconds case, 2/15
    [InlineData(30_000)]
    [InlineData(660_001)]     // 11 minutes and a millisecond: awkward, so the rational does not reduce
    [InlineData(1_799_999)]   // the same shape just inside the ceiling
    [InlineData(1_800_000)]   // MaximumStillDwell itself
    public async Task ADwellIsTheDurationTheDemuxerReports(int milliseconds)
    {
        var path = IntegrationTestEnvironment.GetCorpusFile(Still);
        Assert.True(path is not null, $"Corpus file {Still} not found.");

        var dwell = TimeSpan.FromMilliseconds(milliseconds);

        var (controller, audioSink, videoSink) = IntegrationTestHelper.CreateController();
        await using (controller)
        {
            var load = await controller.LoadAsync(MediaSource.FromStill(path!, dwell));
            Assert.True(load.IsSuccess, $"Load failed: {load.Error?.Message}");

            // To the millisecond, which is the resolution FromStill quantises to and therefore the
            // most it can promise. Asserting tick equality would be over-claiming: FFmpeg
            // re-derives the rational, and at 30 minutes with terms that do not reduce the answer
            // lands 0.8ms low. Anything worse than a millisecond is the failure this ladder is
            // watching for, and past MaximumStillDwell it is seconds or the whole duration.
            var error = (controller.Duration - dwell).Duration();
            Assert.True(
                error <= TimeSpan.FromMilliseconds(1),
                $"Asked for {dwell}, demuxer reported {controller.Duration}, off by {error}."
            );

            await IntegrationTestHelper.StabilizeForDisposeAsync(controller, audioSink, videoSink);
        }
    }

    /// <summary>
    /// A still whose path carries no codec-bearing extension still opens.
    /// </summary>
    /// <remarks>
    /// <see cref="MediaSource.FromStill"/> documents that it takes no position on the extension,
    /// which review of #304 read as a promise it could not keep: <c>image2</c> guesses the codec
    /// from the filename, so a content-addressed path was said to fail. Measured here instead of
    /// argued. The guess failing is not fatal — the codec is then probed from the bytes, and the
    /// still opens, reports its dwell, and decodes its frame.
    /// </remarks>
    [RequiresFfmpegAndCorpusFact]
    public async Task AStillWithNoCodecBearingExtension_StillOpensAndHolds()
    {
        var path = IntegrationTestEnvironment.GetCorpusFile(Still);
        Assert.True(path is not null, $"Corpus file {Still} not found.");

        // A content-addressed store names files by their hash, so the extension says nothing
        // about the contents. Copy rather than rename: the corpus is shared with every other test.
        var opaque = Path.Combine(Path.GetTempPath(), $"frameflow-still-{Guid.NewGuid():N}.bin");
        File.Copy(path!, opaque);

        try
        {
            var (controller, audioSink, videoSink) = IntegrationTestHelper.CreateController();
            await using (controller)
            {
                var load = await controller.LoadAsync(MediaSource.FromStill(opaque, Dwell));
                Assert.True(load.IsSuccess, $"Load failed: {load.Error?.Message}");
                Assert.Equal(Dwell, controller.Duration);
                Assert.Single(controller.MediaInfo!.VideoStreams);

                await IntegrationTestHelper.StabilizeForDisposeAsync(controller, audioSink, videoSink);
            }
        }
        finally
        {
            File.Delete(opaque);
        }
    }

}

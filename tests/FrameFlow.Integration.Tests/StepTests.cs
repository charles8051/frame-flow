using System.Security.Cryptography;
using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Integration.Tests.Harness;
using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Diagnostics;
using FrameFlow.Player;

namespace FrameFlow.Integration.Tests;

/// <summary>
/// <see cref="IMediaTransport.StepAsync"/> over real files: a step shows the file's next frame, or the one
/// before (<c>docs/feature-specs/frame-step/spec.md</c>, requirements 4, 5, 9 and 10).
/// </summary>
/// <remarks>
/// The witness for which frame is the right one is a pass over the same file with the same decoder, so no
/// frame rate is assumed. A test waits on a step's own completion, on the item's end, or on a sink being
/// handed something. The bound only stops a failing run.
/// </remarks>
[Trait("Category", "Integration")]
public sealed class StepTests : IClassFixture<FfmpegBootstrapFixture>
{
    private const string HowToGenerate = "Run: dotnet run scripts/generate-test-corpus.cs";

    /// <summary>3 s at 24 fps, no audio.</summary>
    private const string Plain = "test-video-h264-yuv420p.mp4";

    /// <summary>3 s at 24 fps with two B-frames between reference frames, and a keyframe every 2 s.</summary>
    private const string BFrames = "test-video-mpeg2-bframes.mp4";

    /// <summary>24 fps for a second, then 8 fps, with a keyframe every 12 frames.</summary>
    private const string VariableRate = "test-video-h264-vfr.mp4";

    /// <summary>3 s at 24 fps whose container timestamps start at 1.4 s, with a keyframe a second.</summary>
    private const string StartOffset = "test-video-h264-start-offset.ts";

    /// <summary>3 s at 30 fps with audio.</summary>
    private const string AudioAndVideo = "test-av-h264-aac.mp4";

    /// <summary>One second of video under three of audio.</summary>
    private const string AudioTail = "test-av-audio-tail.mp4";

    /// <summary>A frame every 5 s under 20 s of audio.</summary>
    private const string SparseVideo = "test-av-sparse-video.mp4";

    private const string CoverImage = "test-audio-cover.m4a";

    private const string AudioOnly = "test-audio-aac.m4a";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static readonly FrameLanding NoFrame = new(FrameLandingOutcome.NoFrame, TimeSpan.Zero, TimelineId.None);

    public StepTests(FfmpegBootstrapFixture fixture) => _ = fixture;

    // ── Which frame ─────────────────────────────────────────────────────────

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, VariableRate, StartOffset, AudioAndVideo, AudioTail, SparseVideo)]
    [InlineData(Plain)]
    [InlineData(BFrames)]
    [InlineData(VariableRate)]
    [InlineData(StartOffset)]
    [InlineData(AudioAndVideo)]
    [InlineData(AudioTail)]
    [InlineData(SparseVideo)]
    public async Task ForwardFromTheFirstFrame_ShowsEveryFrameOnce_AndThenThereIsNone(string file)
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(file);
        var (video, audio) = (new TimelineRecordingVideoSink(), new TimelineRecordingAudioSink());
        await using (var player = await BuildAsync(file, video, audio))
        {
            var first = await SeekAsync(player, frames[0]);
            Assert.Equal(frames[0], first.PresentationTime);

            foreach (var expected in frames.Skip(1))
            {
                // One run, so one timeline, however many frames it shows.
                Assert.Equal(first with { PresentationTime = expected }, await StepAsync(player, StepDirection.Forward));
                Assert.Equal(expected, player.Position);
            }

            Assert.Equal(NoFrame, await StepAsync(player, StepDirection.Forward));
            Assert.Equal(frames[^1], player.Position);
            Assert.Equal(PlaybackState.Paused, player.State);
        }

        Assert.Equal(frames, video.Recorder.Items.Select(static i => i.Pts));
        Assert.Empty(audio.Recorder.Items);
    }

    // Each of the files but the first has keyframes inside it, which this steps back across.
    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, VariableRate, StartOffset, AudioTail, SparseVideo)]
    [InlineData(Plain)]
    [InlineData(BFrames)]
    [InlineData(VariableRate)]
    [InlineData(StartOffset)]
    [InlineData(AudioTail)]
    [InlineData(SparseVideo)]
    public async Task BackwardFromTheLastFrame_ShowsEveryFrameOnce_AndThenThereIsNone(string file)
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(file);
        var (video, audio) = (new TimelineRecordingVideoSink(), new TimelineRecordingAudioSink());
        await using (var player = await BuildAsync(file, video, audio))
        {
            Assert.Equal(frames[^1], (await SeekAsync(player, frames[^1])).PresentationTime);

            foreach (var expected in frames.SkipLast(1).Reverse())
            {
                var landing = await StepAsync(player, StepDirection.Backward);
                Assert.Equal(new FrameLanding(FrameLandingOutcome.Shown, expected, landing.Timeline), landing);
                Assert.Equal(new Stamped(expected, landing.Timeline), video.Recorder.Items[^1]);
                Assert.Equal(expected, player.Position);
            }

            Assert.Equal(NoFrame, await StepAsync(player, StepDirection.Backward));
            Assert.Equal(frames[0], player.Position);
        }

        Assert.Equal(frames.AsEnumerable().Reverse(), video.Recorder.Items.Select(static i => i.Pts));
        Assert.Empty(audio.Recorder.Items);
    }

    [RequiresCorpusFilesTheory(HowToGenerate, BFrames, VariableRate, StartOffset)]
    [InlineData(BFrames, 47)] // the next frame is a keyframe
    [InlineData(BFrames, 20)]
    [InlineData(VariableRate, 23)] // the interval changes here
    [InlineData(StartOffset, 23)]
    public async Task ForwardAndThenBackward_ReturnsToTheSameFrame(string file, int from)
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(file);
        var video = new TimelineRecordingVideoSink();
        await using var player = await BuildAsync(file, video, new TimelineRecordingAudioSink());
        await SeekAsync(player, frames[from]);

        foreach (
            var (direction, expected) in new[]
            {
                (StepDirection.Forward, from + 1),
                (StepDirection.Backward, from),
                (StepDirection.Forward, from + 1),
                (StepDirection.Forward, from + 2),
                (StepDirection.Backward, from + 1),
            }
        )
        {
            Assert.Equal(frames[expected], (await StepAsync(player, direction)).PresentationTime);
        }
    }

    [RequiresCorpusFilesTheory(HowToGenerate, BFrames, VariableRate, AudioAndVideo)]
    [InlineData(BFrames)]
    [InlineData(VariableRate)]
    [InlineData(AudioAndVideo)]
    public async Task AfterAPauseOfAPlayingItem_AStepCountsFromTheFrameOnScreen(string file)
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(file);
        var video = new TimelineRecordingVideoSink();
        await using var player = await BuildAsync(file, video, new TimelineRecordingAudioSink());
        Assert.True((await player.PlayAsync()).IsSuccess);
        await video.Recorder.WhenDelivered(i => i.Pts >= frames[5]).WaitAsync(Bound);
        Assert.True((await player.PauseAsync()).IsSuccess);

        var forward = await StepAsync(player, StepDirection.Forward);

        // The frame before the step's is the one the pause left, also one the sink was taking then.
        var shown = frames.IndexOf(video.Recorder.Items[^2].Pts);
        Assert.Equal(frames[shown + 1], forward.PresentationTime);
        Assert.Equal(frames[shown], (await StepAsync(player, StepDirection.Backward)).PresentationTime);
        Assert.Equal(frames[shown - 1], (await StepAsync(player, StepDirection.Backward)).PresentationTime);
    }

    // ── Over kept frames ────────────────────────────────────────────────────

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, VariableRate, StartOffset, AudioAndVideo, AudioTail, SparseVideo)]
    [InlineData(Plain)]
    [InlineData(BFrames)]
    [InlineData(VariableRate)]
    [InlineData(StartOffset)]
    [InlineData(AudioAndVideo)]
    [InlineData(AudioTail)]
    [InlineData(SparseVideo)]
    public async Task WithFramesKept_EveryStepShowsThePicture_ItShowsWithNoneKept(string file)
    {
        await AssertStepsShowTheSame(file, device: null);
    }

    [RequiresHardwareDecodeBackendFact(HardwareDecodeBackendKind.D3D11Va, Plain)]
    public async Task WithD3D11FramesKept_EveryStepShowsThePicture_ItShowsWithNoneKept()
    {
        using var device = HardwareDevice.Create(HardwareDecodeBackendKind.D3D11Va);
        foreach (var file in (string[])[Plain, VariableRate, StartOffset, AudioAndVideo])
            await AssertStepsShowTheSame(file, device);
    }

    private static async Task AssertStepsShowTheSame(string file, HardwareDevice? device)
    {
        // Back over a second, forth and back again, and out past where it began. The keyframes of these files are
        // half a second to two seconds apart, so this leaves what is kept and comes back into it.
        StepDirection[] steps =
        [
            .. Enumerable.Repeat(StepDirection.Backward, 24),
            .. Enumerable.Repeat(StepDirection.Forward, 12),
            .. Enumerable.Repeat(StepDirection.Backward, 6),
            .. Enumerable.Repeat(StepDirection.Forward, 24),
        ];
        var from = (await PausedSeekFrameTests.FramesOfAsync(file))[^2];

        var (decoded, none) = await PicturesAsync(file, from, StepAll, cacheBytes: 0, device);
        var (kept, cache) = await PicturesAsync(file, from, StepAll, PlaybackController.DefaultPausedFrameCacheBytes, device);

        Assert.Equal(decoded, kept);
        Assert.Equal((0, 0L), (none.Frames, none.Hits));
        Assert.True(cache.Hits > steps.Length / 2, cache.ToString());
        Assert.InRange(cache.Bytes, 1, PlaybackController.DefaultPausedFrameCacheBytes);

        // Room for ten frames, so that they run out on the way.
        var limit = cache.Bytes / cache.Frames * 10;
        var (keptFew, few) = await PicturesAsync(file, from, StepAll, limit, device);
        Assert.Equal(decoded, keptFew);
        Assert.InRange(few.Bytes, 1, limit);
        Assert.True(few.Hits > 0, few.ToString());

        async Task StepAll(IMediaPlayer player)
        {
            foreach (var direction in steps)
                await StepAsync(player, direction);
        }
    }

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, VariableRate, StartOffset, AudioAndVideo, AudioTail, SparseVideo)]
    [InlineData(Plain)]
    [InlineData(BFrames)]
    [InlineData(VariableRate)]
    [InlineData(StartOffset)]
    [InlineData(AudioAndVideo)]
    [InlineData(AudioTail)]
    [InlineData(SparseVideo)]
    public async Task WithFramesKept_ADragShowsThePictures_ItShowsWithNoneKept(string file)
    {
        await AssertADragShowsTheSame(file, device: null);
    }

    [RequiresHardwareDecodeBackendFact(HardwareDecodeBackendKind.D3D11Va, Plain)]
    public async Task WithD3D11FramesKept_ADragShowsThePictures_ItShowsWithNoneKept()
    {
        using var device = HardwareDevice.Create(HardwareDecodeBackendKind.D3D11Va);
        foreach (var file in (string[])[Plain, AudioAndVideo])
            await AssertADragShowsTheSame(file, device);
    }

    private static async Task AssertADragShowsTheSame(string file, HardwareDevice? device)
    {
        // Back over the whole file a few frames at a time, between two of them and on one in turn, then forward
        // again, and a step each way from where it ends. The first target lies past the last frame.
        var frames = await PausedSeekFrameTests.FramesOfAsync(file);
        var stride = Math.Max(1, frames.Count / 24);
        var back = Enumerable
            .Range(0, (frames.Count - 1) / stride)
            .Select(i => frames.Count - 1 - i * stride)
            .Select((frame, i) => i % 2 == 0 ? frames[frame] : Midway(frames[frame - 1], frames[frame]))
            .ToArray();
        TimeSpan[] targets = [frames[^1] + TimeSpan.FromMilliseconds(5), .. back, .. back.Reverse().Take(back.Length / 2)];

        var (decoded, none) = await PicturesAsync(file, frames[^1], DragAsync, cacheBytes: 0, device);
        var (kept, cache) = await PicturesAsync(file, frames[^1], DragAsync, PlaybackController.DefaultPausedFrameCacheBytes, device);

        Assert.Equal(targets.Length + 3, decoded.Count);
        Assert.Equal(decoded, kept);
        Assert.Equal((0, 0L), (none.Frames, none.Hits));
        Assert.True(cache.Hits > targets.Length / 4, cache.ToString());

        async Task DragAsync(IMediaPlayer player)
        {
            foreach (var target in targets)
            {
                Assert.Equal(FrameLandingOutcome.Shown, (await SeekAsync(player, target)).Outcome);
                Assert.Equal(target, player.Position);
            }
            await StepAsync(player, StepDirection.Forward);
            await StepAsync(player, StepDirection.Backward);
        }
    }

    [RequiresCorpusFilesTheory(HowToGenerate, BFrames, AudioAndVideo)]
    [InlineData(BFrames)]
    [InlineData(AudioAndVideo)]
    public async Task APlayAfterASeekToAKeptFrame_GoesOnFromItsTarget_AndKeepsNoFrames(string file)
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(file);
        var (video, audio) = (new TimelineRecordingVideoSink(), new TimelineRecordingAudioSink());
        await using var player = await BuildAsync(file, video, audio);

        // Played first, so that the sound has been on.
        Assert.True((await player.PlayAsync()).IsSuccess);
        await video.Recorder.WhenDelivered(static _ => true).WaitAsync(Bound);
        Assert.True((await player.PauseAsync()).IsSuccess);
        await SeekAsync(player, frames[30]);
        var target = Midway(frames[27], frames[28]);
        Assert.Equal(frames[27], (await SeekAsync(player, target)).PresentationTime);
        Assert.Equal(1, CacheOf(player).Hits);
        Assert.Equal(target, player.Position);
        var (shown, heard) = (video.Recorder.Count, audio.Recorder.Count);

        Assert.True((await player.PlayAsync()).IsSuccess);
        await video.Recorder.WhenDelivered(i => i.Pts >= frames[35], shown).WaitAsync(Bound);

        AssertPlaysOnFrom(target, frames, video.Recorder.Items.Skip(shown));
        Assert.Equal((0, 0L), (CacheOf(player).Frames, CacheOf(player).Bytes));
        if (file == AudioAndVideo)
            Assert.InRange(
                audio.Recorder.Items[heard].Pts,
                target - TimeSpan.FromMilliseconds(1),
                target + TimeSpan.FromMilliseconds(1)
            );
    }

    [RequiresCorpusFilesTheory(HowToGenerate, BFrames, AudioAndVideo)]
    [InlineData(BFrames)]
    [InlineData(AudioAndVideo)]
    public async Task APlayAfterAStepToAKeptFrame_GoesOnFromIt_AndKeepsNoFrames(string file)
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(file);
        var (video, audio) = (new TimelineRecordingVideoSink(), new TimelineRecordingAudioSink());
        await using var player = await BuildAsync(file, video, audio);
        await SeekAsync(player, frames[30]);
        await StepAsync(player, StepDirection.Backward);
        await StepAsync(player, StepDirection.Backward);
        Assert.Equal(frames[29], (await StepAsync(player, StepDirection.Forward)).PresentationTime);
        Assert.True(CacheOf(player).Hits > 0, CacheOf(player).ToString());
        var shown = video.Recorder.Count;

        Assert.True((await player.PlayAsync()).IsSuccess);
        await video.Recorder.WhenDelivered(i => i.Pts >= frames[35], shown).WaitAsync(Bound);

        AssertPlaysOnFrom(frames[29], frames, video.Recorder.Items.Skip(shown));
        Assert.Equal((0, 0L), (CacheOf(player).Frames, CacheOf(player).Bytes));
        if (file == AudioAndVideo)
            Assert.InRange(
                audio.Recorder.Items[0].Pts,
                frames[29] - TimeSpan.FromMilliseconds(1),
                frames[29] + TimeSpan.FromMilliseconds(1)
            );
    }

    // ── In a clip ───────────────────────────────────────────────────────────

    [RequiresCorpusFileFact(BFrames, HowToGenerate)]
    public async Task InAClip_AStepStopsAtItsEdges()
    {
        // The start and the end are both between two frames.
        var frames = await PausedSeekFrameTests.FramesOfAsync(BFrames);
        var start = Midway(frames[29], frames[30]);
        var end = Midway(frames[33], frames[34]);
        var video = new TimelineRecordingVideoSink();
        await using var player = await BuildAsync(BFrames, video, new TimelineRecordingAudioSink(), start, end);
        Assert.Equal(frames[30], (await SeekAsync(player, start)).PresentationTime);

        Assert.Equal(NoFrame, await StepAsync(player, StepDirection.Backward));
        for (var i = 31; i <= 33; i++)
            Assert.Equal(frames[i], (await StepAsync(player, StepDirection.Forward)).PresentationTime);
        Assert.Equal(NoFrame, await StepAsync(player, StepDirection.Forward));
        Assert.Equal(frames[33], player.Position);

        // A step that found nothing leaves the next one where it was.
        Assert.Equal(frames[32], (await StepAsync(player, StepDirection.Backward)).PresentationTime);
        Assert.Equal([30, 31, 32, 33, 32], video.Recorder.Items.Select(i => frames.IndexOf(i.Pts)));
    }

    // ── From the end ────────────────────────────────────────────────────────

    [RequiresCorpusFilesTheory(HowToGenerate, BFrames, AudioAndVideo, AudioTail)]
    [InlineData(BFrames)]
    [InlineData(AudioAndVideo)]
    [InlineData(AudioTail)] // the sound went on for two seconds after the last frame
    public async Task FromEnded_AStepBackward_ShowsTheFrameBeforeTheLast(string file)
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(file);
        var video = new TimelineRecordingVideoSink();

        // The recording sink takes the sound at once and has none to play out, so the item would end with
        // its last frame.
        var time = new DrivenTime();
        await using var player =
            file == AudioTail
                ? await BuildAsync(file, video, new PlaysOutAudioSink(time), clock: new PlaybackClock(time))
                : await BuildAsync(file, video, new TimelineRecordingAudioSink());
        Assert.True((await player.PlayAsync()).IsSuccess);
        Assert.True((await player.WaitForEndAsync().WaitAsync(Bound)).IsSuccess);

        // The last frame is never dropped as late, since none comes after it.
        Assert.Equal(frames[^1], video.Recorder.Items[^1].Pts);
        if (file == AudioTail)
            Assert.True(player.Position > frames[^1] + TimeSpan.FromSeconds(1), player.Position.ToString());

        // There is no frame after the last, and asking changes nothing.
        Assert.Equal(NoFrame, await StepAsync(player, StepDirection.Forward));
        Assert.Equal(PlaybackState.Ended, player.State);

        var landing = await StepAsync(player, StepDirection.Backward);
        Assert.Equal(new FrameLanding(FrameLandingOutcome.Shown, frames[^2], landing.Timeline), landing);
        Assert.Equal(new Stamped(frames[^2], landing.Timeline), video.Recorder.Items[^1]);
        Assert.Equal(frames[^2], player.Position);
        Assert.Equal(PlaybackState.Paused, player.State);

        Assert.Equal(frames[^1], (await StepAsync(player, StepDirection.Forward)).PresentationTime);
        Assert.Equal(PlaybackState.Paused, player.State); // the end of the file is not the item's
    }

    // ── Play after a step ───────────────────────────────────────────────────

    [RequiresCorpusFileFact(AudioAndVideo, HowToGenerate)]
    public async Task APlayAfterAStep_StartsTheSoundAtTheFrameShown()
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(AudioAndVideo);
        var (video, audio) = (new TimelineRecordingVideoSink(), new TimelineRecordingAudioSink());
        await using var player = await BuildAsync(AudioAndVideo, video, audio);
        await SeekAsync(player, frames[28]);
        await StepAsync(player, StepDirection.Forward);
        var at = (await StepAsync(player, StepDirection.Forward)).PresentationTime;
        Assert.Equal(frames[30], at);
        Assert.Empty(audio.Recorder.Items); // no sound while it steps
        var shown = video.Recorder.Count;

        Assert.True((await player.PlayAsync()).IsSuccess);
        await audio.Recorder.WhenDelivered(static _ => true).WaitAsync(Bound);
        await video.Recorder.WhenDelivered(i => i.Pts >= frames[35], shown).WaitAsync(Bound);

        // A block is cut to the sample the run starts at.
        Assert.InRange(audio.Recorder.Items[0].Pts, at - TimeSpan.FromMilliseconds(1), at + TimeSpan.FromMilliseconds(1));
        AssertPlaysOnFrom(at, frames, video.Recorder.Items.Skip(shown));
    }

    [RequiresCorpusFileFact(BFrames, HowToGenerate)]
    public async Task APlayAfterAStep_WithNoSound_GoesOnWithTheNextFrame()
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(BFrames);
        var video = new TimelineRecordingVideoSink();
        await using var player = await BuildAsync(BFrames, video, new TimelineRecordingAudioSink());

        // The first play of an item always starts a run of its own, so this one has played.
        Assert.True((await player.PlayAsync()).IsSuccess);
        await video.Recorder.WhenDelivered(static _ => true).WaitAsync(Bound);
        Assert.True((await player.PauseAsync()).IsSuccess);
        await SeekAsync(player, frames[29]);
        await StepAsync(player, StepDirection.Forward);
        var shown = video.Recorder.Count;

        Assert.True((await player.PlayAsync()).IsSuccess);
        await video.Recorder.WhenDelivered(i => i.Pts >= frames[35], shown).WaitAsync(Bound);

        // The run goes on, so the frame on screen does not come again.
        AssertPlaysOnFrom(frames[31], frames, video.Recorder.Items.Skip(shown));
    }

    // ── A load, before any step ─────────────────────────────────────────────

    // The decoder gives its first frame after packets that lie behind 5 s of audio, which the load holds.
    [RequiresCorpusFileFact(SparseVideo, HowToGenerate)]
    public async Task AFileWhoseHeldAudioKeepsItsFirstFrameBack_Loads_AndPlaysBothFromTheirStart()
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(SparseVideo);
        var (video, audio) = (new TimelineRecordingVideoSink(), new TimelineRecordingAudioSink());
        await using var player = await BuildAsync(SparseVideo, video, audio).WaitAsync(Bound);
        Assert.Empty(video.Recorder.Items);
        Assert.Empty(audio.Recorder.Items);

        Assert.True((await player.PlayAsync().WaitAsync(Bound)).IsSuccess);
        await audio.Recorder.WhenDelivered(static _ => true).WaitAsync(Bound);
        await video.Recorder.WhenDelivered(static _ => true).WaitAsync(Bound);

        Assert.InRange(audio.Recorder.Items[0].Pts, TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
        Assert.Equal(frames[0], video.Recorder.Items[0].Pts);
        Assert.Equal(audio.Recorder.Items[0].Timeline, video.Recorder.Items[0].Timeline);
    }

    // ── What cannot be stepped ──────────────────────────────────────────────

    [RequiresCorpusFilesTheory(HowToGenerate, CoverImage, AudioOnly)]
    [InlineData(CoverImage)]
    [InlineData(AudioOnly)]
    public async Task WithNoMovingVideo_AStepIsRefused_AndPlayStillWorks(string file)
    {
        var (video, audio) = (new TimelineRecordingVideoSink(), new TimelineRecordingAudioSink());
        await using var player = await BuildAsync(file, video, audio);

        foreach (var direction in Enum.GetValues<StepDirection>())
        {
            var step = await player.StepAsync(direction).WaitAsync(Bound);
            Assert.Equal(ErrorCategory.InvalidOperation, step.Error?.Category);
        }
        Assert.Empty(video.Recorder.Items);
        Assert.Equal(PlaybackState.Paused, player.State);

        Assert.True((await player.PlayAsync()).IsSuccess);
        await audio.Recorder.WhenDelivered(static _ => true).WaitAsync(Bound);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>Every frame is one of the file's, at or past <paramref name="from"/>, in order.</summary>
    private static void AssertPlaysOnFrom(TimeSpan from, List<TimeSpan> frames, IEnumerable<Stamped> played)
    {
        var previous = TimeSpan.MinValue;
        foreach (var (pts, _) in played)
        {
            Assert.Contains(pts, frames);
            Assert.True(pts >= from, $"a frame at {pts} was played from {from}");
            Assert.True(pts > previous, $"a frame at {pts} was played after one at {previous}");
            previous = pts;
        }
    }

    /// <summary>The time and a hash of the pixels of each frame shown, and what was kept at the end.</summary>
    private static async Task<(List<(TimeSpan Time, string Pixels)> Shown, PausedFrameCacheSnapshot Cache)> PicturesAsync(
        string file,
        TimeSpan from,
        Func<IMediaPlayer, Task> requests,
        long cacheBytes,
        HardwareDevice? device
    )
    {
        var sink = new HashingVideoSink(onGpu: device is not null);
        var builder = FrameFlowPlayer
            .Create()
            .WithMedia(IntegrationTestEnvironment.GetCorpusFile(file)!)
            .WithVideoSink(sink)
            .WithAudioSink(new TimelineRecordingAudioSink())
            .WithHardwareDecode(device is null ? HardwareDecodeMode.Disabled : HardwareDecodeMode.Required)
            .WithPausedFrameCache(cacheBytes);
        if (device is not null)
            builder = builder.WithHardwareDevice(device);
        await using var player = await builder.BuildPlayerAsync();
        await SeekAsync(player, from);
        await requests(player);
        return (sink.Shown, CacheOf(player));
    }

    private static PausedFrameCacheSnapshot CacheOf(IMediaPlayer player) =>
        player.GetDiagnostics().Pipeline.PausedFrameCache;

    private static TimeSpan Midway(TimeSpan a, TimeSpan b) => a + (b - a) / 2;

    private static async Task<FrameLanding> SeekAsync(IMediaPlayer player, TimeSpan target) =>
        (await player.SeekToFrameAsync(target).WaitAsync(Bound)).Value;

    private static async Task<FrameLanding> StepAsync(IMediaPlayer player, StepDirection direction) =>
        (await player.StepAsync(direction).WaitAsync(Bound)).Value;

    private static Task<IMediaPlayer> BuildAsync(
        string file,
        IVideoSink video,
        IAudioSink audio,
        TimeSpan start = default,
        TimeSpan? end = null,
        IPlaybackClock? clock = null
    ) =>
        FrameFlowPlayer
            .Create()
            .WithClock(clock ?? new PlaybackClock())
            .WithMedia(new MediaClip(MediaSource.FromFile(IntegrationTestEnvironment.GetCorpusFile(file)!), start, end))
            .WithVideoSink(video)
            .WithAudioSink(audio)
            .WithHardwareDecode(HardwareDecodeMode.Disabled)
            .BuildPlayerAsync();

    /// <summary>
    /// Hashes the pixels of each frame. A frame is recorded before the step that shows it completes, and no two are
    /// shown at once.
    /// </summary>
    /// <param name="onGpu">Whether it takes D3D11 frames, and nothing else, and reads them back itself.</param>
    private sealed class HashingVideoSink(bool onGpu) : IVideoSink
    {
        public FrameMemoryDomains AcceptedDomains => onGpu ? FrameMemoryDomains.Any : FrameMemoryDomains.Cpu;

        // One that does not say gets frames that were read back, where the decoder's pool is fixed.
        public int? MaxHeldFrames => 0;

        public List<(TimeSpan Time, string Pixels)> Shown { get; } = [];

        public ValueTask PresentAsync(IVideoFrame frame, CancellationToken ct)
        {
            using (frame)
            {
                if (onGpu != frame is GpuVideoFrame { Backend: HardwareDecodeBackendKind.D3D11Va })
                    throw new InvalidOperationException($"a {frame.GetType().Name}, with onGpu {onGpu}");
                using var readBack = (frame as GpuVideoFrame)?.ReadbackToCpuBgra32();
                var pixels = (readBack ?? frame).AsCpu() ?? throw new InvalidOperationException("not in CPU memory");
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                hash.AppendData(pixels.PlaneY.Span);
                hash.AppendData(pixels.PlaneU.Span);
                hash.AppendData(pixels.PlaneV.Span);
                Shown.Add((frame.Pts, Convert.ToHexString(hash.GetHashAndReset())));
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask OnFormatChangedAsync(VideoFormatInfo format, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Time that stands still until a test moves it on.</summary>
    private sealed class DrivenTime : TimeProvider
    {
        private long _ticks;

        public void MoveTo(TimeSpan elapsed) => Interlocked.Exchange(ref _ticks, elapsed.Ticks);

        public override DateTimeOffset GetUtcNow() =>
            DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(Interlocked.Read(ref _ticks));
    }

    /// <summary>
    /// Holds all the sound it is given, as a device with a large buffer would, and plays it out when it is
    /// drained: <paramref name="time"/> then stands where the sound ends.
    /// </summary>
    private sealed class PlaysOutAudioSink(DrivenTime time) : IAudioSink
    {
        private long _endTicks;

        public ValueTask PresentAsync(IAudioBuffer buffer, CancellationToken ct)
        {
            using var block = (PcmAudioBuffer)buffer;
            var length = TimeSpan.FromSeconds((double)block.FrameCount / block.SampleRate);
            Interlocked.Exchange(ref _endTicks, (block.PresentationTime + length).Ticks);
            return ValueTask.CompletedTask;
        }

        public ValueTask DrainAsync(CancellationToken cancellationToken = default)
        {
            time.MoveTo(TimeSpan.FromTicks(Interlocked.Read(ref _endTicks)));
            return ValueTask.CompletedTask;
        }

        public ValueTask ActivateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DeactivateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

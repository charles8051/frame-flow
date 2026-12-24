using FrameFlow.Graph;
using FrameFlow.Integration.Tests.Harness;
using FrameFlow.Media;
using FrameFlow.Playback;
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

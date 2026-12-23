using FrameFlow.Graph;
using FrameFlow.Integration.Tests.Harness;
using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Player;

namespace FrameFlow.Integration.Tests;

/// <summary>
/// <see cref="IMediaTransport.SeekToFrameAsync"/> over real files: what it completes with is the frame
/// the sink was handed (<c>docs/feature-specs/frame-step/spec.md</c>, requirement 6).
/// </summary>
/// <remarks>
/// The call's own completion is the only wait on a seek. Its bound only stops a failing run.
/// <c>PausedSeekFrameTests</c> covers which frame a paused seek picks.
/// </remarks>
[Trait("Category", "Integration")]
public sealed class SeekToFrameTests : IClassFixture<FfmpegBootstrapFixture>
{
    private const string HowToGenerate = "Run: dotnet run scripts/generate-test-corpus.cs";

    /// <summary>3 s at 24 fps, no audio.</summary>
    private const string Plain = "test-video-h264-yuv420p.mp4";

    /// <summary>3 s at 24 fps with two B-frames between reference frames.</summary>
    private const string BFrames = "test-video-mpeg2-bframes.mp4";

    /// <summary>3 s at 30 fps with audio.</summary>
    private const string AudioAndVideo = "test-av-h264-aac.mp4";

    /// <summary>One second of video under three of audio.</summary>
    private const string AudioTail = "test-av-audio-tail.mp4";

    private const string CoverImage = "test-audio-cover.m4a";

    private const string AudioOnly = "test-audio-aac.m4a";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    public SeekToFrameTests(FfmpegBootstrapFixture fixture) => _ = fixture;

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, AudioAndVideo)]
    [InlineData(Plain)]
    [InlineData(BFrames)]
    [InlineData(AudioAndVideo)]
    public async Task WhilePaused_ItCompletesWithTheFrameTheSinkWasHanded(string file)
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(file);
        var target = frames[30] + (frames[31] - frames[30]) / 2;
        var video = new TimelineRecordingVideoSink();
        await using var player = await BuildAsync(file, video);

        var landing = await SeekAsync(player, target);

        Assert.Equal(new FrameLanding(FrameLandingOutcome.Shown, frames[30], landing.Timeline), landing);
        Assert.Equal([new Stamped(frames[30], landing.Timeline)], video.Recorder.Items);
        Assert.Equal(PlaybackState.Paused, player.State);
        Assert.Equal(target, player.Position);

        // Past the last frame it is the last frame.
        landing = await SeekAsync(player, frames[^1] + TimeSpan.FromMilliseconds(5));
        Assert.Equal(new FrameLanding(FrameLandingOutcome.Shown, frames[^1], landing.Timeline), landing);
        Assert.Equal(new Stamped(frames[^1], landing.Timeline), video.Recorder.Items[^1]);
    }

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, AudioAndVideo)]
    [InlineData(Plain)]
    [InlineData(BFrames)]
    [InlineData(AudioAndVideo)]
    public async Task WhilePlaying_ItCompletesWithTheFirstFrameOfTheNewRun(string file)
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(file);
        var target = frames[30] + (frames[31] - frames[30]) / 2;
        var video = new TimelineRecordingVideoSink();
        await using var player = await BuildAsync(file, video);
        Assert.True((await player.PlayAsync()).IsSuccess);
        await video.Recorder.WhenDelivered(static _ => true).WaitAsync(Bound);

        var landing = await SeekAsync(player, target);

        Assert.Equal(FrameLandingOutcome.Shown, landing.Outcome);
        Assert.NotEqual(TimelineId.None, landing.Timeline);
        Assert.Contains(landing.PresentationTime, frames);
        Assert.True(landing.PresentationTime >= target, $"a frame at {landing.PresentationTime} answered a seek to {target}");
        Assert.Equal(
            new Stamped(landing.PresentationTime, landing.Timeline),
            video.Recorder.Items.First(item => item.Timeline == landing.Timeline)
        );
    }

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, AudioTail, CoverImage, AudioOnly)]
    [InlineData(Plain, 2.999)] // after its last frame
    [InlineData(AudioTail, 1.5)] // the sound goes on
    [InlineData(CoverImage, 0.5)]
    [InlineData(AudioOnly, 0.5)]
    public async Task WhilePlaying_WhereThereIsNoFrame_ItSaysSo(string file, double seconds)
    {
        var video = new TimelineRecordingVideoSink();
        await using var player = await BuildAsync(file, video);

        // Sought before the play has shown anything, so that no end of the item comes first.
        Assert.True((await player.PlayAsync()).IsSuccess);
        var landing = await SeekAsync(player, TimeSpan.FromSeconds(seconds));

        Assert.Equal(new FrameLanding(FrameLandingOutcome.NoFrame, TimeSpan.Zero, TimelineId.None), landing);
    }

    [RequiresCorpusFilesTheory(HowToGenerate, CoverImage, AudioOnly)]
    [InlineData(CoverImage)]
    [InlineData(AudioOnly)]
    public async Task WhilePaused_WithNoMovingVideo_TheSeekIsCarriedOut_AndThereIsNoFrame(string file)
    {
        var video = new TimelineRecordingVideoSink();
        await using var player = await BuildAsync(file, video);
        var target = TimeSpan.FromSeconds(0.5);

        Assert.Equal(FrameLandingOutcome.NoFrame, (await SeekAsync(player, target)).Outcome);
        Assert.Equal(target, player.Position);
        Assert.Empty(video.Recorder.Items);
    }

    [RequiresCorpusFilesTheory(HowToGenerate, BFrames)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManyAtOnce_EachCompleteOnce_AndTheLastWithItsOwnFrame(bool playing)
    {
        var frames = await PausedSeekFrameTests.FramesOfAsync(BFrames);
        var video = new TimelineRecordingVideoSink();
        await using var player = await BuildAsync(BFrames, video);
        if (playing)
            Assert.True((await player.PlayAsync()).IsSuccess);

        var calls = new[] { 60, 12, 47, 3, 33 }.Select(i => player.SeekToFrameAsync(frames[i])).ToArray();
        var landings = (await Task.WhenAll(calls).WaitAsync(Bound)).Select(static r => r.Value).ToArray();

        // One that was not shown before the next took its place is superseded.
        Assert.All(
            landings.SkipLast(1),
            l => Assert.True(l.Outcome is FrameLandingOutcome.Shown or FrameLandingOutcome.Superseded, l.ToString())
        );
        Assert.Equal(FrameLandingOutcome.Shown, landings[^1].Outcome);
        Assert.Contains(new Stamped(landings[^1].PresentationTime, landings[^1].Timeline), video.Recorder.Items);
        if (playing)
            Assert.True(landings[^1].PresentationTime >= frames[33], landings[^1].ToString());
        else
            Assert.Equal(frames[33], landings[^1].PresentationTime);
    }

    private static async Task<FrameLanding> SeekAsync(IMediaPlayer player, TimeSpan target) =>
        (await player.SeekToFrameAsync(target).WaitAsync(Bound)).Value;

    private static Task<IMediaPlayer> BuildAsync(string file, IVideoSink video) =>
        FrameFlowPlayer
            .Create()
            .WithMedia(MediaSource.FromFile(IntegrationTestEnvironment.GetCorpusFile(file)!))
            .WithVideoSink(video)
            .WithAudioSink(new TimelineRecordingAudioSink())
            .WithHardwareDecode(HardwareDecodeMode.Disabled)
            .BuildPlayerAsync();
}

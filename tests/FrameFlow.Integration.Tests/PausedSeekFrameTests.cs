using FrameFlow.Integration.Tests.Harness;
using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Core;
using FrameFlow.Player;

namespace FrameFlow.Integration.Tests;

/// <summary>
/// A seek on a paused item shows the frame at its target and leaves the item paused (#544,
/// <c>docs/feature-specs/frame-step/spec.md</c>, requirements 1 to 4), over real files.
/// </summary>
/// <remarks>
/// <para>
/// The witness for which frame is the right one is a pass over the same file with the same decoder,
/// so no frame rate is assumed. Each seek is waited for on its landing, the one answer the session
/// gives it, or on the sink receiving a frame. The bound only stops a failing run.
/// </para>
/// <para>
/// What must not happen, a second frame, a frame from before the target or any sound, is read after
/// the session is disposed, when nothing more can arrive.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
public sealed class PausedSeekFrameTests : IClassFixture<FfmpegBootstrapFixture>
{
    private const string HowToGenerate = "Run: dotnet run scripts/generate-test-corpus.cs";

    /// <summary>3 s at 24 fps, no audio, no B-frames.</summary>
    private const string Plain = "test-video-h264-yuv420p.mp4";

    /// <summary>3 s at 24 fps with two B-frames between reference frames.</summary>
    private const string BFrames = "test-video-mpeg2-bframes.mp4";

    /// <summary>24 fps for a second, then 8 fps.</summary>
    private const string VariableRate = "test-video-h264-vfr.mp4";

    /// <summary>3 s at 24 fps whose container timestamps start at 1.4 s, and which has no index.</summary>
    private const string StartOffset = "test-video-h264-start-offset.ts";

    /// <summary>One second of video under three of audio.</summary>
    private const string AudioTail = "test-av-audio-tail.mp4";

    /// <summary>A frame every 5 s under 20 s of audio.</summary>
    private const string SparseVideo = "test-av-sparse-video.mp4";

    /// <summary>12 s at 30 fps with audio, and a keyframe every 10 s.</summary>
    private const string LongGop = "test-av-long-gop.mp4";

    /// <summary>3 s at 30 fps with audio.</summary>
    private const string AudioAndVideo = "test-av-h264-aac.mp4";

    private const string CoverImage = "test-audio-cover.m4a";

    private const string AudioOnly = "test-audio-aac.m4a";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    public PausedSeekFrameTests(FfmpegBootstrapFixture fixture) => _ = fixture;

    // ── Which frame ─────────────────────────────────────────────────────────

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, VariableRate, StartOffset)]
    [InlineData(Plain)]
    [InlineData(BFrames)]
    [InlineData(VariableRate)]
    [InlineData(StartOffset)]
    public async Task ATargetBetweenTwoFrames_ShowsTheOneBeforeIt(string file)
    {
        var frames = await FramesOfAsync(file);

        // In the first part of the file and in the second: the variable-rate one changes its rate,
        // and both are inside a group of pictures.
        foreach (var i in new[] { 17, 32 })
            await AssertShowsAsync(file, target: Midway(frames[i], frames[i + 1]), expected: frames[i]);
    }

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, VariableRate, StartOffset)]
    [InlineData(Plain)]
    [InlineData(BFrames)]
    [InlineData(VariableRate)]
    [InlineData(StartOffset)]
    public async Task ATargetExactlyOnAFrame_ShowsThatFrame(string file)
    {
        var frames = await FramesOfAsync(file);

        // Three in a row, so that with two B-frames between references at least one is a B-frame.
        foreach (var i in new[] { 0, 25, 26, 27 })
            await AssertShowsAsync(file, target: frames[i], expected: frames[i]);
    }

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, VariableRate, StartOffset)]
    [InlineData(Plain)]
    [InlineData(BFrames)]
    [InlineData(VariableRate)]
    [InlineData(StartOffset)]
    public async Task ATargetPastTheLastFrame_ShowsTheLastFrame(string file)
    {
        var frames = await FramesOfAsync(file);

        await AssertShowsAsync(file, target: frames[^1] + TimeSpan.FromMilliseconds(5), expected: frames[^1]);
    }

    [RequiresCorpusFileFact(AudioTail, HowToGenerate)]
    public async Task ATargetInTheAudiosTail_ShowsTheLastFrame_AndLeavesThePositionOnTheTarget()
    {
        var frames = await FramesOfAsync(AudioTail);
        var target = TimeSpan.FromSeconds(2.5);
        Assert.True(frames[^1] < target, $"{AudioTail} has a frame at {frames[^1]}");

        await AssertShowsAsync(AudioTail, target, expected: frames[^1]);
    }

    [RequiresCorpusFileFact(SparseVideo, HowToGenerate)]
    public async Task ATargetShortOfTheNextSparseFrame_ShowsTheOneBefore()
    {
        // However close the target is to the next frame, the picture waits for more packets than the
        // audio queue leaves room for: that frame settles the choice, and a decoder on several
        // threads gives a frame out as many packets late. With a frame every 5 s that is the rest of
        // the file. So the audio has to be dropped for the frame to land.
        var frames = await FramesOfAsync(SparseVideo);

        await AssertShowsAsync(SparseVideo, target: frames[2] - TimeSpan.FromMilliseconds(500), expected: frames[1]);
    }

    // ── In a clip ───────────────────────────────────────────────────────────

    [RequiresCorpusFileFact(Plain, HowToGenerate)]
    public async Task InAClip_ASeekShowsOnlyTheClipsFrames()
    {
        // The start and the end are both between two frames.
        var frames = await FramesOfAsync(Plain);
        var start = Midway(frames[29], frames[30]);
        var end = Midway(frames[47], frames[48]);

        // Inside it.
        await AssertShowsAsync(Plain, Midway(frames[40], frames[41]), expected: frames[40], start, end);
        // At its start: the frame that covers it is before the clip, so the clip's first is shown.
        await AssertShowsAsync(Plain, start, expected: frames[30], start, end);
        // Between its last frame and its end.
        await AssertShowsAsync(Plain, end - TimeSpan.FromMilliseconds(1), expected: frames[47], start, end);
    }

    // ── Nothing to show ─────────────────────────────────────────────────────

    [RequiresCorpusFilesTheory(HowToGenerate, CoverImage, AudioOnly)]
    [InlineData(CoverImage)]
    [InlineData(AudioOnly)]
    public async Task WithNoMovingVideo_ASeekHolds_AndAnswersThatThereIsNoFrame(string file)
    {
        var target = TimeSpan.FromSeconds(1);
        var rig = await Rig.OpenAsync(file);
        await using (rig)
        {
            var landing = await rig.SeekAsync(target);

            Assert.Equal(StillFrameLandingKind.None, landing.Kind);
            Assert.Equal(target, rig.Clock.Position);
        }

        Assert.Empty(rig.Video.PresentedPts);
        rig.AssertSilentAndUnfaulted();
    }

    [RequiresCorpusFileFact(AudioAndVideo, HowToGenerate)]
    public async Task WithNoVideoSink_ASeekHolds_AndAnswersThatThereIsNoFrame()
    {
        var target = TimeSpan.FromSeconds(1);
        var rig = await Rig.OpenAsync(AudioAndVideo, withVideoSink: false);
        await using (rig)
        {
            var landing = await rig.SeekAsync(target);

            Assert.Equal(StillFrameLandingKind.None, landing.Kind);
            Assert.Equal(target, rig.Clock.Position);
        }

        rig.AssertSilentAndUnfaulted();
    }

    // ── And then play ───────────────────────────────────────────────────────

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, VariableRate, StartOffset, AudioAndVideo)]
    [InlineData(Plain)]
    [InlineData(BFrames)]
    [InlineData(VariableRate)]
    [InlineData(StartOffset)]
    [InlineData(AudioAndVideo)]
    public async Task BeforeTheFirstPlay_ASeekShowsItsFrame_AndPlayRunsOnFromTheTarget(string file)
    {
        var frames = await FramesOfAsync(file);
        var target = Midway(frames[20], frames[21]);
        var video = new PtsRecordingVideoSink();
        var player = await BuildAsync(file, video);
        await using (player)
        {
            Assert.True((await player.SeekAsync(target)).IsSuccess);
            Assert.Equal(frames[20], await video.WhenPresented(static _ => true).WaitAsync(Bound));
            Assert.Equal(target, player.Position);
            Assert.Equal(PlaybackState.Paused, player.State);

            Assert.True((await player.PlayAsync()).IsSuccess);
            await video.WhenPresented(pts => pts >= frames[24]).WaitAsync(Bound);
        }

        AssertPlaysOnFrom(target, frames, video.PresentedPts.Skip(1));
    }

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, AudioAndVideo)]
    [InlineData(Plain)]
    [InlineData(AudioAndVideo)]
    public async Task AfterAPause_ASeekShowsItsFrame_AndPlayRunsOnFromTheTarget(string file)
    {
        var frames = await FramesOfAsync(file);
        var target = Midway(frames[50], frames[51]);
        var video = new PtsRecordingVideoSink();
        int shown;
        var player = await BuildAsync(file, video);
        await using (player)
        {
            Assert.True((await player.PlayAsync()).IsSuccess);
            await video.WhenPresented(pts => pts >= frames[3]).WaitAsync(Bound);
            Assert.True((await player.PauseAsync()).IsSuccess);

            // A frame already on its way to the sink may still arrive after the pause, so the wait is
            // for the frame of the seek and not for the next one. Playback was nowhere near it.
            Assert.True((await player.SeekAsync(target)).IsSuccess);
            await video.WhenPresented(pts => pts == frames[50]).WaitAsync(Bound);
            shown = video.Count;
            Assert.Equal(target, player.Position);
            Assert.Equal(PlaybackState.Paused, player.State);

            Assert.True((await player.PlayAsync()).IsSuccess);
            await video.WhenPresented(pts => pts >= frames[54]).WaitAsync(Bound);
        }

        Assert.Equal(frames[50], video.PresentedPts[shown - 1]);
        AssertPlaysOnFrom(target, frames, video.PresentedPts.Skip(shown));
    }

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, VariableRate, AudioAndVideo, SparseVideo, LongGop)]
    [InlineData(Plain, 50, true)]
    [InlineData(BFrames, 50, true)]
    [InlineData(VariableRate, 30, true)]
    [InlineData(AudioAndVideo, 50, true)]
    // More sound past the target than the pump can queue while the video decoder walks to it.
    [InlineData(LongGop, 135, true)]
    // Its audio was dropped for the frame to land, so the play starts a run from the target.
    [InlineData(SparseVideo, 1, false)]
    public Task APlayAfterThePausedSeeksFrame_ShowsTheFramesAfterIt_AndNoneTwice(string file, int shown, bool goesOn) =>
        PlaysOnAfterTheSeeksFrameAsync(file, shown, goesOn, hasPlayed: true);

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, VariableRate, AudioAndVideo, SparseVideo, LongGop)]
    [InlineData(Plain, 50, true)]
    [InlineData(BFrames, 50, true)]
    [InlineData(VariableRate, 30, true)]
    [InlineData(AudioAndVideo, 50, true)]
    [InlineData(LongGop, 135, true)]
    [InlineData(SparseVideo, 1, false)]
    public Task AFirstPlayAfterThePausedSeeksFrame_ShowsTheFramesAfterIt_AndNoneTwice(string file, int shown, bool goesOn) =>
        PlaysOnAfterTheSeeksFrameAsync(file, shown, goesOn, hasPlayed: false);

    private static async Task PlaysOnAfterTheSeeksFrameAsync(string file, int shown, bool goesOn, bool hasPlayed)
    {
        var frames = await FramesOfAsync(file);
        var target = Midway(frames[shown], frames[shown + 1]);
        var audio = new TimelineRecordingAudioSink();
        var rig = await Rig.OpenAsync(file, audio: audio);
        int before;
        await using (rig)
        {
            if (hasPlayed)
                await rig.PlayUntilFirstFrameThenPauseAsync();
            Assert.Equal(StillFrameLanding.Shown(frames[shown]), await rig.SeekAsync(target));
            before = rig.Video.Count;
            var heard = audio.Recorder.Count;
            var run = rig.Session.RunNumber;

            await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
            Assert.Equal(goesOn, rig.Session.RunNumber == run);
            await rig.Video.WhenPresented(static _ => true, before).WaitAsync(Bound);

            // The sound starts at the target, whichever run it comes from.
            if (file is AudioAndVideo or LongGop or SparseVideo)
            {
                await audio.Recorder.WhenDelivered(static _ => true, heard).WaitAsync(Bound);
                Assert.InRange(
                    audio.Recorder.Items[heard].Pts,
                    target - TimeSpan.FromMilliseconds(1),
                    target + TimeSpan.FromMilliseconds(1)
                );
            }
        }

        Assert.Equal(frames[shown], rig.Video.PresentedPts[before - 1]);
        AssertPlaysOnFrom(target, frames, rig.Video.PresentedPts.Skip(before));
        rig.AssertUnfaulted();
    }

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, AudioAndVideo)]
    [InlineData(Plain, 3, true)]
    [InlineData(Plain, 3, false)]
    [InlineData(AudioAndVideo, 3, true)]
    [InlineData(AudioAndVideo, 3, false)]
    // Past the last frame, where the still run has nothing left to play.
    [InlineData(Plain, 0, true)]
    [InlineData(Plain, 0, false)]
    public async Task APlayAfterAPausedSeekNearTheEnd_EndsTheItemOnce(string file, int framesLeft, bool hasPlayed)
    {
        var frames = await FramesOfAsync(file);
        var shown = frames[^(framesLeft + 1)];
        var rig = await Rig.OpenAsync(file);
        await using (rig)
        {
            if (hasPlayed)
                await rig.PlayUntilFirstFrameThenPauseAsync();
            Assert.Equal(StillFrameLanding.Shown(shown), await rig.SeekAsync(shown + TimeSpan.FromMilliseconds(5)));
            Assert.Equal(0, rig.Ends);

            await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
            await rig.WhenEnded.WaitAsync(Bound);
            Assert.Equal(frames[^1], rig.Video.PresentedPts[^1]);
        }

        Assert.Equal(1, rig.Ends);
        rig.AssertUnfaulted();
    }

    [RequiresCorpusFileFact(Plain, HowToGenerate)]
    public async Task APausedSeekPastTheLastFrame_LeavesTheItemPaused_AndPlayEndsIt()
    {
        // The still run reaches the end of the source, which is not the end of the item.
        var frames = await FramesOfAsync(Plain);
        var target = frames[^1] + TimeSpan.FromMilliseconds(5);
        var video = new PtsRecordingVideoSink();
        var states = new List<PlaybackState>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = await BuildAsync(Plain, video);
        await using (player)
        {
            using var subscription = player.StateChanged.Subscribe(
                new ActionObserver<PlaybackState>(state =>
                {
                    lock (states)
                        states.Add(state);
                    if (state == PlaybackState.Ended)
                        ended.TrySetResult();
                })
            );

            Assert.True((await player.SeekAsync(target)).IsSuccess);
            Assert.Equal(frames[^1], await video.WhenPresented(static _ => true).WaitAsync(Bound));

            Assert.True((await player.PlayAsync()).IsSuccess);
            await ended.Task.WaitAsync(Bound);
        }

        // Ended came once, after Playing, and so from the play.
        lock (states)
        {
            Assert.Single(states, PlaybackState.Ended);
            Assert.True(states.IndexOf(PlaybackState.Playing) < states.IndexOf(PlaybackState.Ended), string.Join(", ", states));
        }
    }

    [RequiresCorpusFileFact(BFrames, HowToGenerate)]
    public async Task ManySeeksWhilePaused_EachGetOneAnswer_AndTheLastIsShown()
    {
        // A scrub: each target is sent as soon as the seek before it has completed, whether or not
        // its frame has landed.
        var frames = await FramesOfAsync(BFrames);
        int[] order = [60, 12, 47, 3, 33];
        var rig = await Rig.OpenAsync(BFrames);
        await using (rig)
        {
            foreach (var i in order)
                await rig.Session.SeekAsync(frames[i]).AsTask().WaitAsync(Bound);

            var landings = await rig.WhenLanded(order.Length).WaitAsync(Bound);

            Assert.All(
                landings.SkipLast(1),
                l => Assert.True(l.Kind is StillFrameLandingKind.Shown or StillFrameLandingKind.Superseded, l.ToString())
            );
            Assert.Equal(StillFrameLanding.Shown(frames[order[^1]]), landings[^1]);
            Assert.Equal(frames[order[^1]], rig.Video.PresentedPts[^1]);
        }

        Assert.Equal(order.Length, rig.Landings.Count);
        rig.AssertSilentAndUnfaulted();
    }

    // ── A pause before the first frame ──────────────────────────────────────

    [RequiresCorpusFilesTheory(HowToGenerate, Plain, BFrames, AudioAndVideo)]
    [InlineData(Plain)]
    [InlineData(BFrames)]
    [InlineData(AudioAndVideo)]
    public async Task APauseRightAfterAPlayingSeek_LeavesAFrameOfTheTargetOnScreen_AndPlayGoesOn(string file)
    {
        // Whether the run's own frame came first is not known here. Either way there is one.
        var frames = await FramesOfAsync(file);
        var target = Midway(frames[49], frames[50]);
        var rig = await Rig.OpenAsync(file);
        await using (rig)
        {
            await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
            await rig.Video.WhenPresented(static _ => true).WaitAsync(Bound);
            await rig.Session.SeekAsync(target).AsTask().WaitAsync(Bound);
            await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);

            // The covering frame, or one the run showed.
            await rig.Video.WhenPresented(pts => pts >= frames[49]).WaitAsync(Bound);
            Assert.True(rig.Clock.IsPaused);

            await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
            await rig.Video.WhenPresented(pts => pts >= frames[55]).WaitAsync(Bound);
        }
        Assert.Empty(rig.Landings); // no paused seek asked for a frame
        rig.AssertUnfaulted();
    }

    [RequiresCorpusFilesTheory(HowToGenerate, SparseVideo, AudioTail)]
    [InlineData(SparseVideo, 6.0)] // the next frame is at 10 s
    [InlineData(AudioTail, 1.5)] // the last frame has ended
    public async Task APauseWhereTheVideoHasAGap_ShowsTheFrameThere_AndNeitherPositionNorSoundGoesBack(
        string file,
        double target
    )
    {
        var frames = await FramesOfAsync(file);
        var from = TimeSpan.FromSeconds(target);
        var clock = new PlaybackClock();
        var audio = new ClockedAudioSink(clock);
        var rig = await Rig.OpenAsync(file, clock: clock, audio: audio);
        TimeSpan paused;
        int blocks;
        await using (rig)
        {
            await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);

            // The sound, not a frame: the sink holds the audio from here, so on the sparse file the pump
            // never reads the packets a decoder on several threads needs before its first frame.
            await audio.WhenPresented(static _ => true).WaitAsync(Bound);
            await rig.Session.SeekAsync(from).AsTask().WaitAsync(Bound);
            var shown = rig.Video.Count;
            await audio.WhenPresented(at => at >= from).WaitAsync(Bound); // the sound at the target is out

            await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);
            paused = clock.Position;
            blocks = audio.Presented.Count;
            Assert.True(paused >= from, $"the position went back to {paused}");
            Assert.Equal(
                frames.Last(at => at <= paused),
                await rig.Video.WhenPresented(static _ => true, shown).WaitAsync(Bound)
            );
            Assert.Equal(paused, clock.Position);
            Assert.Equal(blocks, audio.Presented.Count);

            audio.Release();
            await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
            await audio.WhenPresented(static _ => true, blocks).WaitAsync(Bound);
        }

        // A block is cut to the sample the run starts at.
        Assert.All(
            audio.Presented.Skip(blocks),
            at => Assert.True(at >= paused - TimeSpan.FromMilliseconds(1), $"the sound at {at} came again after {paused}")
        );
        rig.AssertUnfaulted();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Opens the file, seeks to <paramref name="target"/> before any play, and asserts that the frame
    /// at <paramref name="expected"/> and no other is shown, with the clock on the target.
    /// </summary>
    private static async Task AssertShowsAsync(
        string file,
        TimeSpan target,
        TimeSpan expected,
        TimeSpan start = default,
        TimeSpan? end = null
    )
    {
        var rig = await Rig.OpenAsync(file, start: start, end: end);
        await using (rig)
        {
            var landing = await rig.SeekAsync(target);

            Assert.Equal(StillFrameLanding.Shown(expected), landing);
            Assert.Equal(target, rig.Clock.Position);
        }

        Assert.Equal([expected], rig.Video.PresentedPts);
        Assert.Single(rig.Landings);
        Assert.Equal(0, rig.Ends); // the still run's own is held
        rig.AssertSilentAndUnfaulted();
    }

    /// <summary>
    /// Every frame played is one of the file's, at or past <paramref name="target"/>, in order.
    /// </summary>
    private static void AssertPlaysOnFrom(TimeSpan target, List<TimeSpan> frames, IEnumerable<TimeSpan> played)
    {
        var previous = TimeSpan.MinValue;
        foreach (var pts in played)
        {
            Assert.Contains(pts, frames);
            Assert.True(pts >= target, $"a frame at {pts} was played from {target}");
            Assert.True(pts > previous, $"a frame at {pts} was played after one at {previous}");
            previous = pts;
        }
    }

    private static TimeSpan Midway(TimeSpan a, TimeSpan b) => a + (b - a) / 2;

    /// <summary>The time of every frame of the file, as a pass over it delivers them.</summary>
    internal static async Task<List<TimeSpan>> FramesOfAsync(string file)
    {
        var sink = new PtsRecordingVideoSink();
        await using var pass = await FrameFlowPass
            .Create(PathOf(file))
            .WithVideoSink(sink)
            .WithHardwareDecode(HardwareDecodeMode.Disabled)
            .BuildAsync();
        using var bound = new CancellationTokenSource(Bound);
        await pass.RunToCompletionAsync(bound.Token);
        return [.. sink.PresentedPts];
    }

    private static Task<IMediaPlayer> BuildAsync(string file, IVideoSink video) =>
        FrameFlowPlayer
            .Create()
            .WithMedia(MediaSource.FromFile(PathOf(file)))
            .WithVideoSink(video)
            .WithAudioSink(new HarnessAudioSink())
            .WithHardwareDecode(HardwareDecodeMode.Disabled)
            .BuildPlayerAsync();

    private static string PathOf(string file) => IntegrationTestEnvironment.GetCorpusFile(file)!;

    /// <summary>One item's session, opened and not played, with its landings recorded.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly Lock _gate = new();
        private readonly List<StillFrameLanding> _landings = [];
        private readonly List<Exception> _faults = [];
        private readonly List<(int Count, TaskCompletionSource<IReadOnlyList<StillFrameLanding>> Signal)> _waiters = [];
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _ends;

        private Rig(bool withVideoSink, PlaybackClock? clock, IAudioSink? audio)
        {
            Clock = clock ?? new();
            Session = new SubstrateSession(
                withVideoSink ? Video : null,
                audio ?? Audio,
                Clock,
                new SessionCallbacks(
                    OnEndOfStream: () =>
                    {
                        Interlocked.Increment(ref _ends);
                        _ended.TrySetResult();
                    },
                    OnWorkerFaulted: Fault,
                    OnBufferReady: static () => { },
                    OnBufferUnderrun: static () => { },
                    OnRecoverableError: error => Fault(error.Inner ?? new InvalidOperationException(error.Message)),
                    OnCurrentItemChanged: static _ => { },
                    OnLoopRestarted: static (_, _, _) => { },
                    OnItemFailed: static (_, _, _) => { },
                    OnStillFrameLanded: (_, landing, _) => Land(landing)
                ),
                HardwareDecodeMode.Disabled
            );
        }

        public PlaybackClock Clock { get; }

        public PtsRecordingVideoSink Video { get; } = new();

        /// <summary>The audio sink, unless the test gave its own.</summary>
        public HarnessAudioSink Audio { get; } = new();

        public SubstrateSession Session { get; }

        /// <summary>How many times the session has raised its end of stream.</summary>
        public int Ends => Volatile.Read(ref _ends);

        public Task WhenEnded => _ended.Task;

        public IReadOnlyList<StillFrameLanding> Landings
        {
            get
            {
                lock (_gate)
                    return [.. _landings];
            }
        }

        public static async Task<Rig> OpenAsync(
            string file,
            bool withVideoSink = true,
            TimeSpan start = default,
            TimeSpan? end = null,
            PlaybackClock? clock = null,
            IAudioSink? audio = null
        )
        {
            var rig = new Rig(withVideoSink, clock, audio);
            await rig.Session
                .InitializeAsync(new MediaClip(MediaSource.FromFile(PathOf(file)), start, end), CancellationToken.None)
                .AsTask()
                .WaitAsync(Bound);
            return rig;
        }

        public async Task PlayUntilFirstFrameThenPauseAsync()
        {
            await Session.PlayAsync().AsTask().WaitAsync(Bound);
            await Video.WhenPresented(static _ => true).WaitAsync(Bound);
            await Session.PauseAsync().AsTask().WaitAsync(Bound);
        }

        /// <summary>Seeks, and returns the answer to it.</summary>
        public async Task<StillFrameLanding> SeekAsync(TimeSpan target)
        {
            var next = Landings.Count + 1;
            await Session.SeekAsync(target).AsTask().WaitAsync(Bound);
            return (await WhenLanded(next).WaitAsync(Bound))[^1];
        }

        /// <summary>Completes with the landings once there are <paramref name="count"/> of them.</summary>
        public Task<IReadOnlyList<StillFrameLanding>> WhenLanded(int count)
        {
            var signal = new TaskCompletionSource<IReadOnlyList<StillFrameLanding>>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            lock (_gate)
            {
                if (_landings.Count >= count)
                    signal.TrySetResult([.. _landings]);
                else
                    _waiters.Add((count, signal));
            }
            return signal.Task;
        }

        /// <summary>Nothing reached the audio sink and nothing failed, over the session's whole life.</summary>
        public void AssertSilentAndUnfaulted()
        {
            Assert.Equal(0, Audio.BlockCount);
            AssertUnfaulted();
        }

        public void AssertUnfaulted()
        {
            lock (_gate)
                Assert.Empty(_faults);
        }

        public ValueTask DisposeAsync() => Session.DisposeAsync();

        private void Land(StillFrameLanding landing)
        {
            lock (_gate)
            {
                _landings.Add(landing);
                foreach (var (count, signal) in _waiters)
                {
                    if (_landings.Count >= count)
                        signal.TrySetResult([.. _landings]);
                }
            }
        }

        private void Fault(Exception error)
        {
            lock (_gate)
                _faults.Add(error);
        }
    }

    /// <summary>
    /// An audio sink that masters the item's clock, as a device does, and reads as the position clock
    /// does. It takes a block and keeps the next one waiting, as a device whose buffer is full, until
    /// it is released: the run is then still going however fast the file decodes.
    /// </summary>
    private sealed class ClockedAudioSink(PlaybackClock clock) : IAudioSink, IClockSource
    {
        private readonly Lock _gate = new();
        private readonly List<TimeSpan> _presented = [];
        private readonly List<(Func<TimeSpan, bool> Match, int Skip, TaskCompletionSource Signal)> _waiters = [];
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _never = new();

        public IReadOnlyList<TimeSpan> Presented
        {
            get
            {
                lock (_gate)
                    return [.. _presented];
            }
        }

        public TimeSpan Latest => clock.Position;

        public void Release() => _released.TrySetResult();

        /// <summary>Completes once a block <paramref name="match"/> accepts is out, past the first <paramref name="skip"/>.</summary>
        public Task WhenPresented(Func<TimeSpan, bool> match, int skip = 0)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_presented.Skip(skip).Any(match))
                    signal.TrySetResult();
                else
                    _waiters.Add((match, skip, signal));
            }
            return signal.Task;
        }

        public async ValueTask PresentAsync(IAudioBuffer buffer, CancellationToken ct = default)
        {
            using var block = (PcmAudioBuffer)buffer;
            lock (_gate)
            {
                _presented.Add(block.PresentationTime);
                foreach (var (match, skip, signal) in _waiters)
                {
                    if (_presented.Count > skip && match(block.PresentationTime))
                        signal.TrySetResult();
                }
            }
            await _released.Task.WaitAsync(ct);
        }

        // A frame that is not due waits until the pacer cancels: no test needs one the clock lets through.
        public ValueTask WaitUntilAsync(TimeSpan target, CancellationToken cancellationToken = default) =>
            Latest >= target ? ValueTask.CompletedTask : new(_never.Task.WaitAsync(cancellationToken));

        public ValueTask ActivateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DeactivateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

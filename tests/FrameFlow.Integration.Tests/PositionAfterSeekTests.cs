using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Integration.Tests.Harness;
using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Player;

namespace FrameFlow.Integration.Tests;

/// <summary>
/// <see cref="IMediaTransport.Position"/> over a real file whose audio masters the clock (#903): from a play
/// it waits for the first sound, and then it is where the sound is.
/// </summary>
/// <remarks>
/// The time both clocks read moves only when the test moves it. The target is past the last frame, so no
/// later frame can move the position while the sound stands still.
/// </remarks>
[Trait("Category", "Integration")]
public sealed class PositionAfterSeekTests : IClassFixture<FfmpegBootstrapFixture>
{
    private const string HowToGenerate = "Run: dotnet run scripts/generate-test-corpus.cs";

    /// <summary>One second of video under three of audio.</summary>
    private const string AudioTail = "test-av-audio-tail.mp4";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Target = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan Walk = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan Heard = TimeSpan.FromMilliseconds(20);

    public PositionAfterSeekTests(FfmpegBootstrapFixture fixture) => _ = fixture;

    [RequiresCorpusFilesTheory(HowToGenerate, AudioTail)]
    [InlineData(AudioTail)]
    public async Task APlayAfterASeek_PutsThePositionWhereTheSoundIs(string file)
    {
        var time = new DrivenTime();
        var sound = new SilentUntilHeardAudioSink();
        await using var player = await FrameFlowPlayer
            .Create()
            .WithClock(new PlaybackClock(time))
            .WithMedia(MediaSource.FromFile(IntegrationTestEnvironment.GetCorpusFile(file)!))
            .WithVideoSink(new TimelineRecordingVideoSink())
            .WithAudioSink(sound)
            .WithHardwareDecode(HardwareDecodeMode.Disabled)
            .BuildPlayerAsync();
        await player.SeekToFrameAsync(Target).WaitAsync(Bound);
        await player.PlayAsync().WaitAsync(Bound);
        await sound.WhenGiven.WaitAsync(Bound);

        time.Advance(Walk);
        Assert.Equal(Target, player.Position);

        sound.Hear(Heard);
        Assert.Equal(Target + Heard, player.Position);

        // The sound falls behind, and the play after a pause finds it again.
        time.Advance(Walk);
        await player.PauseAsync().WaitAsync(Bound);
        Assert.Equal(Target + Heard + Walk, player.Position);
        await player.PlayAsync().WaitAsync(Bound);
        sound.Hear(Heard);
        Assert.Equal(sound.Latest, player.Position);
    }

    /// <summary>Time that stands still until the test moves it on.</summary>
    private sealed class DrivenTime : TimeProvider
    {
        private long _ticks;

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);

        public override DateTimeOffset GetUtcNow() =>
            DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(Interlocked.Read(ref _ticks));
    }

    /// <summary>Takes one block and plays none of it: its clock stands where it was seated until the test moves it.</summary>
    private sealed class SilentUntilHeardAudioSink : IAudioSink, IClockSource, ISeekableClock
    {
        private readonly TaskCompletionSource _given = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _never = new();
        private long _latest;

        public Task WhenGiven => _given.Task;

        public TimeSpan Latest => TimeSpan.FromTicks(Interlocked.Read(ref _latest));

        public void Hear(TimeSpan sound) => Interlocked.Add(ref _latest, sound.Ticks);

        public void SeekBaseline(TimeSpan position) => Interlocked.Exchange(ref _latest, position.Ticks);

        public async ValueTask PresentAsync(IAudioBuffer buffer, CancellationToken ct)
        {
            using (buffer)
            {
                _given.TrySetResult();
                await _never.Task.WaitAsync(ct);
            }
        }

        public ValueTask WaitUntilAsync(TimeSpan target, CancellationToken cancellationToken = default) =>
            Latest >= target ? ValueTask.CompletedTask : new ValueTask(_never.Task.WaitAsync(cancellationToken));

        public ValueTask ActivateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DeactivateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Diagnostics;
using FrameFlow.Player;

namespace FrameFlow.Avalonia.Tests;

/// <summary>
/// The seek bar under a real pointer and keyboard, headless: a drag's targets wait for their frames, and
/// where it ends, a click and a key do not (<c>docs/feature-specs/frame-step/adr.md</c>, decision 6).
/// </summary>
/// <remarks>
/// The bar is 800 wide over 100 seconds, so a target is near an eighth of the pointer's position. The
/// tests read the targets and do not compute them.
/// </remarks>
public sealed class FrameFlowSeekBarDragTests
{
    [AvaloniaFact]
    public void ADrag_SendsEachTargetWhenTheFrameBeforeHasLanded_AndTheReleaseSendsTheLastAtOnce()
    {
        using var scene = new Scene();

        scene.Press(400); // a click so far
        var clicked = Assert.Single(scene.Transport.Seeks);

        scene.Move(500);
        var first = Assert.Single(scene.Transport.FrameSeeks);
        Assert.True(first.Target > clicked);
        scene.Move(550);
        scene.Move(600);
        Assert.Single(scene.Transport.FrameSeeks); // its frame has not landed

        first.Land();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, scene.Transport.FrameSeeks.Count);
        var latest = scene.Transport.FrameSeeks[1];
        Assert.Equal(scene.Target, latest.Target);

        scene.Move(650);
        scene.Release(650); // while the frame at 600 is outstanding, and it never lands

        Assert.True(latest.Token.IsCancellationRequested);
        Assert.Equal([clicked, scene.Target], scene.Transport.Seeks);
        Assert.Equal(2, scene.Transport.FrameSeeks.Count);

        // The thumb follows the player again.
        scene.Transport.Position = TimeSpan.FromSeconds(7);
        scene.Bar.RefreshFromTransport();
        Assert.Equal(7, scene.Bar.Value);
    }

    [AvaloniaFact]
    public void TheThumb_StaysUnderThePointer_WhileADragRests()
    {
        using var scene = new Scene();
        scene.Press(400);
        scene.Move(500);
        scene.Transport.FrameSeeks[0].Land();
        Dispatcher.UIThread.RunJobs();
        var held = scene.Bar.Value;

        scene.Transport.Position = TimeSpan.FromSeconds(99);
        scene.Bar.RefreshFromTransport();
        Assert.Equal(held, scene.Bar.Value);

        scene.Release(500);
        scene.Transport.Position = TimeSpan.FromSeconds(99);
        scene.Bar.RefreshFromTransport();
        Assert.Equal(99, scene.Bar.Value);
    }

    [AvaloniaFact]
    public void AClickAndAKey_DoNotWaitForAFrame()
    {
        using var scene = new Scene();

        scene.Press(400);
        scene.Release(400);
        var clicked = scene.Target;
        scene.Bar.Focus();
        scene.Window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);

        Assert.Equal([clicked, scene.Target], scene.Transport.Seeks);
        Assert.Empty(scene.Transport.FrameSeeks);
    }

    [AvaloniaFact]
    public void ADragCutShortByLeavingTheTree_SendsNothingMore_AndTheNextClickIsAClick()
    {
        using var scene = new Scene();
        scene.Press(400);
        scene.Move(500);

        scene.Window.Content = null;
        scene.Release(500); // over nothing, so the bar never hears of it
        Dispatcher.UIThread.RunJobs();
        Assert.Single(scene.Transport.Seeks);

        scene.Window.Content = scene.Bar;
        Dispatcher.UIThread.RunJobs();
        scene.Transport.Position = TimeSpan.FromSeconds(99);
        scene.Bar.RefreshFromTransport();
        Assert.Equal(99, scene.Bar.Value); // the drag does not hold the thumb

        scene.Press(200);
        scene.Release(200);

        Assert.Equal(2, scene.Transport.Seeks.Count);
        Assert.Equal(scene.Target, scene.Transport.Seeks[1]);
        Assert.Single(scene.Transport.FrameSeeks);
    }

    private sealed class Scene : IDisposable
    {
        public Scene()
        {
            Bar = new FrameFlowSeekBar { Transport = Transport };
            Window = new Window { Width = 800, Height = 200 };
            Window.Styles.Add(new FluentTheme());
            Window.Content = Bar;
            Window.Show();
            Dispatcher.UIThread.RunJobs();
        }

        public FakeTransport Transport { get; } = new();

        public FrameFlowSeekBar Bar { get; }

        public Window Window { get; }

        /// <summary>Where the thumb is.</summary>
        public TimeSpan Target => TimeSpan.FromSeconds(Bar.Value);

        public void Press(double x) => Window.MouseDown(new Point(x, 100), MouseButton.Left);

        public void Move(double x) => Window.MouseMove(new Point(x, 100));

        public void Release(double x) => Window.MouseUp(new Point(x, 100), MouseButton.Left);

        public void Dispose() => Window.Close();
    }

    /// <summary>A seek to a frame that lands when the test says, whatever its token does.</summary>
    private sealed record FrameSeek(TimeSpan Target, CancellationToken Token)
    {
        private readonly TaskCompletionSource<Result<FrameLanding>> _landed = new();

        public Task<Result<FrameLanding>> Landed => _landed.Task;

        public void Land() =>
            _landed.SetResult(Result<FrameLanding>.Ok(new(FrameLandingOutcome.Shown, Target, default)));
    }

    /// <summary>
    /// Accepts every seek at once and moves to its target, as a player does. The bar reads the position on a
    /// timer of its own whenever no drag holds the thumb, so one left behind could move the thumb mid-test.
    /// </summary>
    private sealed class FakeTransport : IMediaTransport
    {
        private static readonly Task<Result> Done = Task.FromResult(Result.Ok());

        public List<TimeSpan> Seeks { get; } = [];

        public List<FrameSeek> FrameSeeks { get; } = [];

        public TimeSpan Position { get; set; }

        public TimeSpan Duration => TimeSpan.FromSeconds(100);
        public BufferedRange? BufferedRange => null;

        public Task<Result> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
        {
            Seeks.Add(position);
            Position = position;
            return Done;
        }

        public Task<Result<FrameLanding>> SeekToFrameAsync(TimeSpan position, CancellationToken cancellationToken = default)
        {
            var seek = new FrameSeek(position, cancellationToken);
            FrameSeeks.Add(seek);
            Position = position;
            return seek.Landed;
        }

        public Task<Result<FrameLanding>> StepAsync(StepDirection direction, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<FrameLanding>.Ok(default));

        public PlaybackState State => PlaybackState.Paused;
        public RepeatMode RepeatMode => RepeatMode.Off;
        public MediaInfo? MediaInfo => null;
        public bool SupportsVolumeControl => false;
        public float Volume { get; set; } = 1.0f;
        public bool Muted { get; set; }
        public IObservable<float> VolumeChanged => throw new NotSupportedException();
        public IObservable<bool> MutedChanged => throw new NotSupportedException();
        public LoopRange? LoopRange => null;
        public IObservable<LoopRange?> LoopRangeChanged => throw new NotSupportedException();
        public Task<Result> SetLoopRangeAsync(TimeSpan? start, TimeSpan? end, CancellationToken cancellationToken = default) => Task.FromResult(Result.Ok());
        public IObservable<StateTransition<RepeatMode>> RepeatModeChanged => throw new NotSupportedException();
        public IObservable<PlaybackState> StateChanged => throw new NotSupportedException();
        public IObservable<TimeSpan> PositionTick => throw new NotSupportedException();
        public IObservable<LoopRestarted> LoopRestarted => throw new NotSupportedException();
        public IObservable<LoopStalled> LoopStalled => throw new NotSupportedException();
        public IObservable<PlaybackError> ErrorOccurred => throw new NotSupportedException();

        public Task<Result> PlayAsync(CancellationToken cancellationToken = default) => Done;

        public Task<Result> PauseAsync(CancellationToken cancellationToken = default) => Done;

        public Task<Result> SetRepeatModeAsync(RepeatMode mode, CancellationToken cancellationToken = default) => Done;

        public PlaybackDiagnosticsSnapshot GetDiagnostics() => PlaybackDiagnosticsSnapshot.Empty;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

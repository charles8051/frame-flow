// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding.Diagnostics;
using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Diagnostics;

namespace FrameFlow.Player.Tests;

public sealed class NetworkStreamErgonomicsTests
{
    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private readonly List<(int Count, TaskCompletionSource Signal)> _waits = [];
        private int _armed;
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _now;
        }

        public Task Armed(int count)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_armed >= count)
                    tcs.TrySetResult();
                else
                    _waits.Add((count, tcs));
            }
            return tcs.Task;
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = new ManualTimer(this, callback, state, _now + dueTime);
            List<TaskCompletionSource> ready = [];
            lock (_gate)
            {
                _timers.Add(timer);
                _armed++;
                for (int i = _waits.Count - 1; i >= 0; i--)
                {
                    if (_armed >= _waits[i].Count)
                    {
                        ready.Add(_waits[i].Signal);
                        _waits.RemoveAt(i);
                    }
                }
            }
            foreach (var tcs in ready)
                tcs.TrySetResult();
            if (dueTime == TimeSpan.Zero)
                callback(state);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            List<ManualTimer> due = [];
            lock (_gate)
            {
                _now += by;
                for (int i = _timers.Count - 1; i >= 0; i--)
                {
                    if (_timers[i].FireAt <= _now)
                    {
                        due.Add(_timers[i]);
                        _timers.RemoveAt(i);
                    }
                }
            }

            foreach (var timer in due)
                timer.Fire();
        }

        private sealed class ManualTimer(
            ManualTimeProvider owner,
            TimerCallback callback,
            object? state,
            DateTimeOffset fireAt
        ) : ITimer
        {
            public DateTimeOffset FireAt { get; private set; } = fireAt;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                    FireAt = owner._now + dueTime;
                return true;
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (owner._gate)
                    owner._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class Subject<T> : IObservable<T>, IDisposable
    {
        private readonly List<IObserver<T>> _observers = [];

        public IDisposable Subscribe(IObserver<T> observer)
        {
            _observers.Add(observer);
            return new Sub(() => _observers.Remove(observer));
        }

        public void OnNext(T value)
        {
            foreach (var o in _observers.ToArray())
                o.OnNext(value);
        }

        public void Dispose()
        {
            foreach (var o in _observers.ToArray())
                o.OnCompleted();
            _observers.Clear();
        }

        private sealed class Sub(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }

    private sealed class FakeController : IPlaybackController
    {
        public PlaybackDiagnosticsSnapshot Snapshot { get; set; } = PlaybackDiagnosticsSnapshot.Empty;
        public Subject<PlaybackError> Errors { get; } = new();
        public List<IMediaSource> Loads { get; } = [];
        public int Plays { get; private set; }
        public PlaybackState State => PlaybackState.Playing;
        public SeekState SeekingState => SeekState.NotSeeking;
        public RepeatMode RepeatMode => RepeatMode.Off;
        public bool IsActivelyPresenting => true;
        public TimeSpan Position => Snapshot.Position;
        public TimeSpan Duration => Snapshot.Duration;
        public MediaInfo? MediaInfo => Snapshot.MediaInfo;
        public IObservable<StateTransition<PlaybackState>> PlaybackStateChanged { get; } = new Subject<StateTransition<PlaybackState>>();
        public IObservable<StateTransition<SeekState>> SeekStateChanged { get; } = new Subject<StateTransition<SeekState>>();
        public IObservable<StateTransition<RepeatMode>> RepeatModeChanged { get; } = new Subject<StateTransition<RepeatMode>>();
        public IObservable<LoopRestarted> LoopRestarted { get; } = new Subject<LoopRestarted>();
        public IObservable<PlaylistItemFailed> ItemFailed { get; } = new Subject<PlaylistItemFailed>();
        public IObservable<PlaylistItemLooped> ItemLooped { get; } = new Subject<PlaylistItemLooped>();
        public IObservable<PlaylistItemStalled> ItemStalled { get; } = new Subject<PlaylistItemStalled>();
        public IObservable<LoopStalled> LoopStalled { get; } = new Subject<LoopStalled>();
        public IObservable<TimeSpan> PositionTick { get; } = new Subject<TimeSpan>();
        public IObservable<PlaybackError> ErrorOccurred => Errors;

        public Task<Result> LoadAsync(IMediaSource source, CancellationToken ct = default)
        {
            Loads.Add(source);
            return Task.FromResult(Result.Ok());
        }

        public Task<Result> UnloadAsync(CancellationToken ct = default) => Task.FromResult(Result.Ok());
        public Task<Result> PlayAsync(CancellationToken ct = default)
        {
            Plays++;
            return Task.FromResult(Result.Ok());
        }
        public Task<Result> PauseAsync(CancellationToken ct = default) => Task.FromResult(Result.Ok());
        public Task<Result> SeekAsync(TimeSpan position, CancellationToken ct = default) => Task.FromResult(Result.Ok());
        public Task<Result<FrameLanding>> SeekToFrameAsync(TimeSpan position, CancellationToken ct = default) => Task.FromResult(Result<FrameLanding>.Ok(default));
        public Task<Result<FrameLanding>> StepAsync(StepDirection direction, CancellationToken ct = default) => Task.FromResult(Result<FrameLanding>.Ok(default));
        public Task<Result> SetRepeatModeAsync(RepeatMode mode, CancellationToken ct = default) => Task.FromResult(Result.Ok());
        public PlaybackDiagnosticsSnapshot GetDiagnostics() => Snapshot;
        public ValueTask DisposeAsync()
        {
            Errors.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task ReconnectSupervisor_UsesSyntheticTimeProviderAndResetsOnSuccess()
    {
        var time = new ManualTimeProvider();
        var options = new ReconnectOptions
        {
            MaxAttempts = 2,
            InitialDelay = TimeSpan.FromSeconds(1),
            MaxDelay = TimeSpan.FromSeconds(10),
            BackoffMultiplier = 2.0,
        };
        var supervisor = new ReconnectSupervisor(options, time, () => 0.5);
        var error = new PlaybackError(ErrorCategory.Network, "dropped");

        var attempts = 0;
        var task1 = supervisor.TryReconnectAsync(error, _ =>
        {
            attempts++;
            return Task.FromResult(Result.Fail(ErrorCategory.Network, "still down"));
        });
        await time.Armed(1);
        Assert.False(task1.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(await task1);
        Assert.Equal(1, attempts);
        Assert.Equal(1, supervisor.ConsecutiveFailures);

        var task2 = supervisor.TryReconnectAsync(error, _ =>
        {
            attempts++;
            return Task.FromResult(Result.Ok());
        });
        await time.Armed(2);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(task2.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await task2);
        Assert.Equal(2, attempts);
        Assert.Equal(0, supervisor.ConsecutiveFailures);
    }

    [Fact]
    public async Task ReconnectSupervisor_RunRecoveryLoop_RetriesUntilSuccessOrAbortsOnNonTransient()
    {
        var time = new ManualTimeProvider();
        var options = new ReconnectOptions
        {
            MaxAttempts = 3,
            InitialDelay = TimeSpan.FromSeconds(1),
            MaxDelay = TimeSpan.FromSeconds(10),
            BackoffMultiplier = 2.0,
        };
        var supervisor = new ReconnectSupervisor(options, time, () => 0.5);
        var error = new PlaybackError(ErrorCategory.Network, "dropped");

        var attempts = 0;
        var loop = supervisor.RunRecoveryLoopAsync(error, _ =>
        {
            attempts++;
            return attempts < 3
                ? Task.FromResult(Result.Fail(ErrorCategory.Network, $"fail {attempts}"))
                : Task.FromResult(Result.Ok());
        });

        await time.Armed(1);
        Assert.False(loop.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1)); // attempt 1 -> fails
        await time.Armed(2);
        Assert.False(loop.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(2)); // attempt 2 -> fails
        await time.Armed(3);
        Assert.False(loop.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(4)); // attempt 3 -> succeeds
        Assert.True(await loop);
        Assert.Equal(3, attempts);
        Assert.Equal(0, supervisor.ConsecutiveFailures);

        // Non-transient error returned by reconnectAsync aborts immediately without further retries.
        var abortAttempts = 0;
        var abortLoop = supervisor.RunRecoveryLoopAsync(error, _ =>
        {
            abortAttempts++;
            return Task.FromResult(Result.Fail(ErrorCategory.InvalidOperation, "source changed"));
        });
        await time.Armed(4);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(await abortLoop);
        Assert.Equal(1, abortAttempts);
    }

    [Fact]
    public async Task PlaylistMediaPlayerCore_ProjectsBufferedRangeFromDemuxSnapshot()
    {
        var controller = new FakeController
        {
            Snapshot = PlaybackDiagnosticsSnapshot.Empty with
            {
                Position = TimeSpan.FromSeconds(3),
                Duration = TimeSpan.FromSeconds(20),
                Pipeline = PipelineDiagnosticsSnapshot.Empty with
                {
                    Stream = DecodedMediaStreamDiagnosticsSnapshot.Empty with
                    {
                        Demux = new DemuxSessionDiagnosticsSnapshot(
                            PacketsRead: 10,
                            BytesRead: 4096,
                            SeeksPerformed: 0,
                            EndOfStreamReached: false,
                            LatestPacketPts: TimeSpan.FromSeconds(11)
                        ),
                    },
                },
            },
        };
        var source = new MediaSource { DisplayName = "live", Uri = new Uri("https://example.invalid/live.m3u8") };
        var coordinator = new PlaylistCoordinator([source], RepeatMode.Off);
        var item = coordinator.TakeStart()!;
        coordinator.ReportCurrent(item, new MediaInfo("hls", TimeSpan.FromSeconds(20), [], []), wrapped: false);

        await using var player = new PlaylistMediaPlayerCore(controller, coordinator, audioSink: null);
        var diag = player.GetDiagnostics();
        Assert.Equal(new BufferedRange(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(11)), diag.BufferedRange);
        Assert.Equal(TimeSpan.FromSeconds(8), diag.BufferedAhead);
        Assert.Equal(diag.BufferedRange, player.BufferedRange);
    }

    [Fact]
    public void PlayerBuilder_ValidatesReconnectPolicy()
    {
        var builder = FrameFlowPlayer.Create();
        Assert.Throws<ArgumentNullException>(() => builder.WithReconnectPolicy(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.WithReconnectPolicy(new ReconnectOptions { MaxAttempts = -1 })
        );
    }
}

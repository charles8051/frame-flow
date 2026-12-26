// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Tests.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace FrameFlow.Playback.Tests;

public sealed class AudioFailoverClockTests
{
    private sealed class StoppedAtClock(TimeSpan stoppedAt) : IClockSource, ISeekableClock
    {
        private readonly ConcurrentQueue<(TimeSpan Target, TaskCompletionSource Waiter)> _waiters = new();
        private long _latestTicks = stoppedAt.Ticks;

        public TimeSpan? LastBaseline { get; private set; }
        public TimeSpan Latest => TimeSpan.FromTicks(Interlocked.Read(ref _latestTicks));

        public void SetLatest(TimeSpan value)
        {
            Interlocked.Exchange(ref _latestTicks, value.Ticks);
            while (_waiters.TryPeek(out var head) && value >= head.Target)
            {
                _waiters.TryDequeue(out _);
                head.Waiter.TrySetResult();
            }
        }

        public ValueTask WaitUntilAsync(TimeSpan target, CancellationToken cancellationToken = default)
        {
            if (Latest >= target)
                return ValueTask.CompletedTask;
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromCanceled(cancellationToken);

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reg = cancellationToken.Register(static s => ((TaskCompletionSource)s!).TrySetCanceled(), tcs);
            _waiters.Enqueue((target, tcs));
            return new ValueTask(WaitAsync(tcs.Task, reg));

            static async Task WaitAsync(Task task, CancellationTokenRegistration registration)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                finally
                {
                    await registration.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        public void SeekBaseline(TimeSpan position)
        {
            LastBaseline = position;
            SetLatest(position);
        }
    }

    private sealed class CapturingSink(int expectedCount) : IVideoSink
    {
        public ConcurrentQueue<TimeSpan> Presented { get; } = new();
        public TaskCompletionSource AllPresented { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask PresentAsync(IVideoFrame frame, CancellationToken cancellationToken = default)
        {
            Presented.Enqueue(frame.Pts);
            if (Presented.Count >= expectedCount)
                AllPresented.TrySetResult();
            return ValueTask.CompletedTask;
        }

        public ValueTask OnFormatChangedAsync(VideoFormatInfo format, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class WarningCountingLogger : ILogger
    {
        public int PaceCapWarnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (logLevel >= LogLevel.Warning && formatter(state, exception).Contains("WAIT CAP", StringComparison.Ordinal))
                Interlocked.Increment(ref PaceCapWarnings);
        }
    }

    private static CpuVideoFrame MakeFrame(TimeSpan pts, TimeSpan duration) =>
        CpuVideoFrame.Create(
            PixelFormat.Bgra32,
            width: 2,
            height: 2,
            presentationTime: pts,
            duration: duration,
            state: 0,
            fill: static (_, _) => { }
        );

    [Fact]
    public async Task FramesPastAudioEnd_PresentAtPts_WithoutPaceCapWarnings()
    {
        var time = new ArmSignallingTimeProvider();
        var audio = new StoppedAtClock(TimeSpan.FromSeconds(4.0));
        await using var clock = new AudioFailoverClockSource(audio, time);
        var sink = new CapturingSink(expectedCount: 3);
        var logger = new WarningCountingLogger();

        await using var pacer = new ClockSelectVideoSink(
            sink,
            clock,
            logger,
            capacity: 4,
            maxWait: TimeSpan.FromSeconds(5),
            timeProvider: time
        );
        pacer.BeginRun(TimeSpan.Zero, holdForSettle: false, still: false);

        using var f1 = MakeFrame(TimeSpan.FromMilliseconds(4033), TimeSpan.FromMilliseconds(33));
        using var f2 = MakeFrame(TimeSpan.FromMilliseconds(4067), TimeSpan.FromMilliseconds(33));
        using var f3 = MakeFrame(TimeSpan.FromMilliseconds(4100), TimeSpan.FromMilliseconds(33));
        await pacer.PresentAsync(f1, CancellationToken.None);
        await pacer.PresentAsync(f2, CancellationToken.None);
        await pacer.PresentAsync(f3, CancellationToken.None);

        // Wait until the pacer is parked on f1 against the stopped audio clock.
        await pacer.WaitForParkAfterAsync(0).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(sink.Presented);

        // Audio finishes draining at t = 4.000s: clock hands off to monotonic time.
        var armed1 = time.NextTimerCreated;
        clock.NotifyAudioDrained();
        Assert.True(clock.IsHandedOff);

        // Advance past each frame's PTS well below the 5 s pace cap.
        await armed1.WaitAsync(TimeSpan.FromSeconds(5));
        var armed2 = time.NextTimerCreated;
        time.Advance(TimeSpan.FromMilliseconds(33));
        await armed2.WaitAsync(TimeSpan.FromSeconds(5));
        var armed3 = time.NextTimerCreated;
        time.Advance(TimeSpan.FromMilliseconds(34));
        await armed3.WaitAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromMilliseconds(33));

        await sink.AllPresented.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(
            [TimeSpan.FromMilliseconds(4033), TimeSpan.FromMilliseconds(4067), TimeSpan.FromMilliseconds(4100)],
            sink.Presented.ToArray()
        );
        Assert.Equal(0, Volatile.Read(ref logger.PaceCapWarnings));
    }

    [Fact]
    public async Task PauseAndResumeDuringVideoTail_FreezesAndContinues()
    {
        var time = new ArmSignallingTimeProvider();
        var audio = new StoppedAtClock(TimeSpan.FromSeconds(4.0));
        await using var clock = new AudioFailoverClockSource(audio, time);
        clock.NotifyAudioDrained();

        time.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(TimeSpan.FromMilliseconds(4050), clock.Latest);

        clock.Pause();
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromMilliseconds(4050), clock.Latest);

        clock.Resume();
        time.Advance(TimeSpan.FromMilliseconds(25));
        Assert.Equal(TimeSpan.FromMilliseconds(4075), clock.Latest);
    }

    [Fact]
    public async Task SeekBaselineAndReset_ReturnToAudioMaster()
    {
        var time = new FakeTimeProvider();
        var audio = new StoppedAtClock(TimeSpan.FromSeconds(4.0));
        await using var clock = new AudioFailoverClockSource(audio, time);
        clock.NotifyAudioDrained();
        Assert.True(clock.IsHandedOff);

        clock.SeekBaseline(TimeSpan.FromSeconds(1.0));
        Assert.False(clock.IsHandedOff);
        Assert.Equal(TimeSpan.FromSeconds(1.0), audio.LastBaseline);
        Assert.Equal(TimeSpan.FromSeconds(1.0), clock.Latest);

        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(1.0), clock.Latest);

        audio.SetLatest(TimeSpan.FromSeconds(2.25));
        Assert.Equal(TimeSpan.FromSeconds(2.25), clock.Latest);
    }

    [Fact]
    public async Task StaleDrainGeneration_AfterResetOrSeek_IsIgnored()
    {
        var time = new FakeTimeProvider();
        var audio = new StoppedAtClock(TimeSpan.FromSeconds(4.0));
        await using var clock = new AudioFailoverClockSource(audio, time);

        var run1Gen = clock.ResetForRun(paused: false);
        var run2Gen = clock.ResetForRun(paused: false);
        Assert.NotEqual(run1Gen, run2Gen);

        // Stale notification from run 1 cannot hand off run 2.
        clock.NotifyAudioDrained(run1Gen);
        Assert.False(clock.IsHandedOff);

        // Seek advances generation again, invalidating run 2's notification as well.
        clock.SeekBaseline(TimeSpan.FromSeconds(1.0));
        clock.NotifyAudioDrained(run2Gen);
        Assert.False(clock.IsHandedOff);
        Assert.Equal(TimeSpan.FromSeconds(1.0), clock.Latest);
    }
}

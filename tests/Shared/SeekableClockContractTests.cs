// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace FrameFlow.Tests.Shared;

/// <summary>
/// Shared contract suite for <see cref="ISeekableClock"/> implementations (#946).
/// </summary>
public abstract class SeekableClockContractTests
{
    /// <summary>Creates a fresh seekable clock backed by <paramref name="timeProvider"/>.</summary>
    protected abstract ISeekableClock CreateClock(TimeProvider timeProvider);

    /// <summary>Optional hook to start the clock so it advances with <see cref="TimeProvider"/>.</summary>
    protected virtual void StartClock(ISeekableClock clock) { }

    /// <summary>Disposes the clock if it implements <see cref="IAsyncDisposable"/> or <see cref="IDisposable"/>.</summary>
    protected virtual ValueTask DisposeClockAsync(ISeekableClock clock)
    {
        if (clock is IAsyncDisposable asyncDisposable)
            return asyncDisposable.DisposeAsync();
        if (clock is IDisposable disposable)
            disposable.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Latest_IsZeroInitially()
    {
        var time = new FakeTimeProvider();
        var clock = CreateClock(time);
        try
        {
            Assert.Equal(TimeSpan.Zero, clock.Latest);
        }
        finally
        {
            await DisposeClockAsync(clock);
        }
    }

    [Fact]
    public async Task WaitUntilAsync_CompletesSynchronously_WhenTargetIsAtOrBeforeLatest()
    {
        var time = new FakeTimeProvider();
        var clock = CreateClock(time);
        try
        {
            clock.SeekBaseline(TimeSpan.FromSeconds(5));

            var atLatest = clock.WaitUntilAsync(TimeSpan.FromSeconds(5));
            var beforeLatest = clock.WaitUntilAsync(TimeSpan.FromSeconds(2));

            Assert.True(atLatest.IsCompletedSuccessfully);
            Assert.True(beforeLatest.IsCompletedSuccessfully);
            await atLatest;
            await beforeLatest;
        }
        finally
        {
            await DisposeClockAsync(clock);
        }
    }

    [Fact]
    public async Task WaitUntilAsync_CancelsPromptly_WhenTokenCancelsBeforeTarget()
    {
        var time = new FakeTimeProvider();
        var clock = CreateClock(time);
        try
        {
            StartClock(clock);
            using var cts = new CancellationTokenSource();

            var wait = clock.WaitUntilAsync(TimeSpan.FromSeconds(10), cts.Token).AsTask();
            Assert.False(wait.IsCompleted);

            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await DisposeClockAsync(clock);
        }
    }

    [Fact]
    public async Task SeekBaseline_ReseatsIsIdempotent_AndAdvancesWhenRunning()
    {
        var time = new FakeTimeProvider();
        var clock = CreateClock(time);
        try
        {
            var target = TimeSpan.FromSeconds(25);
            clock.SeekBaseline(target);
            Assert.Equal(target, clock.Latest);

            // Idempotent when repeated with the same position.
            clock.SeekBaseline(target);
            Assert.Equal(target, clock.Latest);

            StartClock(clock);
            clock.SeekBaseline(target);
            Assert.Equal(target, clock.Latest);

            time.Advance(TimeSpan.FromMilliseconds(1250));
            Assert.Equal(target + TimeSpan.FromMilliseconds(1250), clock.Latest);

            // Reseating again advances from the new baseline.
            var nextTarget = TimeSpan.FromSeconds(3);
            clock.SeekBaseline(nextTarget);
            Assert.Equal(nextTarget, clock.Latest);
            time.Advance(TimeSpan.FromMilliseconds(500));
            Assert.Equal(nextTarget + TimeSpan.FromMilliseconds(500), clock.Latest);
        }
        finally
        {
            await DisposeClockAsync(clock);
        }
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotent()
    {
        var time = new FakeTimeProvider();
        var clock = CreateClock(time);

        await DisposeClockAsync(clock);
        await DisposeClockAsync(clock);
    }
}

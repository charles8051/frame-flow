// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers;
using FrameFlow.Graph;
using FrameFlow.Media;
using Xunit;

namespace FrameFlow.Tests.Shared;

/// <summary>
/// Shared contract suite for <see cref="IAudioSink"/> implementations (#916).
/// </summary>
public abstract class AudioSinkContractTests
{
    private const int SampleRate = 48_000;
    private const int Channels = 2;
    private const int FramesPerBuffer = 480; // 10 ms at 48 kHz

    /// <summary>Creates a fresh sink instance for one contract test.</summary>
    protected abstract IAudioSink CreateSink();

    /// <summary>
    /// Whether the sink implements <see cref="IClaimableSink"/> and enforces single-claimant
    /// ownership and post-dispose refusal (ADR-0085, decision 6).
    /// </summary>
    protected virtual bool SupportsClaiming => false;

    /// <summary>
    /// Whether the sink implements <see cref="IClockSource"/> and keeps its clock monotonic and
    /// paused while paused.
    /// </summary>
    protected virtual bool SupportsClock => false;

    /// <summary>
    /// Optional hook for test doubles that need a simulated clock or device nudge after present.
    /// </summary>
    protected virtual void AdvanceAfterPresent(IAudioSink sink) { }

    /// <summary>
    /// Optional hook for test doubles with a fake clock: advances simulated time while the sink is
    /// paused so the contract test can prove <see cref="IClockSource.Latest"/> does not drift.
    /// </summary>
    protected virtual void AdvanceClockWhilePaused(IAudioSink sink, TimeSpan elapsed) { }

    [Fact]
    public async Task DisposeAsync_IsIdempotent()
    {
        var sink = CreateSink();

        await sink.DisposeAsync();
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task ActivatePresentDeactivate_CompletesAndReleasesBuffer()
    {
        var pool = new ContractTrackingArrayPool();
        var sink = CreateSink();

        await sink.ActivateAsync(CancellationToken.None);
        var buffer = CreateBuffer(pool, TimeSpan.Zero);
        await sink.PresentAsync(buffer, CancellationToken.None);
        AdvanceAfterPresent(sink);
        await sink.DeactivateAsync(CancellationToken.None);
        await sink.DisposeAsync();

        pool.AssertAllReturnedExactlyOnce(expectedRented: 1);
    }

    [Fact]
    public async Task PauseAndResume_RoundTrip_PreservesPlaybackLifecycle()
    {
        var pool = new ContractTrackingArrayPool();
        var sink = CreateSink();

        await sink.ActivateAsync(CancellationToken.None);
        await sink.PresentAsync(CreateBuffer(pool, TimeSpan.Zero), CancellationToken.None);
        AdvanceAfterPresent(sink);

        await sink.PauseAsync(CancellationToken.None);
        await sink.ResumeAsync(CancellationToken.None);

        await sink.PresentAsync(CreateBuffer(pool, TimeSpan.FromMilliseconds(10)), CancellationToken.None);
        AdvanceAfterPresent(sink);

        await sink.DeactivateAsync(CancellationToken.None);
        await sink.DisposeAsync();

        pool.AssertAllReturnedExactlyOnce(expectedRented: 2);
    }

    [Fact]
    public async Task PausedClock_DoesNotMoveBackwardAndStaysBounded()
    {
        var pool = new ContractTrackingArrayPool();
        var sink = CreateSink();
        if (!SupportsClock)
        {
            await sink.DisposeAsync();
            return;
        }

        var clock = Assert.IsAssignableFrom<IClockSource>(sink);
        var bufferDuration = TimeSpan.FromSeconds((double)FramesPerBuffer / SampleRate);

        await sink.ActivateAsync(CancellationToken.None);
        await sink.PresentAsync(CreateBuffer(pool, TimeSpan.Zero), CancellationToken.None);
        AdvanceAfterPresent(sink);

        await sink.PauseAsync(CancellationToken.None);
        var first = clock.Latest;
        AdvanceClockWhilePaused(sink, TimeSpan.FromMilliseconds(250));
        var second = clock.Latest;

        await sink.DeactivateAsync(CancellationToken.None);
        await sink.DisposeAsync();

        Assert.True(first >= TimeSpan.Zero, $"Expected non-negative clock, got {first}.");
        Assert.True(first <= bufferDuration, $"Clock exceeded presented audio duration: {first} > {bufferDuration}.");
        Assert.True(second >= first, $"Clock moved backward while paused: {first} -> {second}.");
        Assert.Equal(first, second);
        pool.AssertAllReturnedExactlyOnce(expectedRented: 1);
    }

    [Fact]
    public async Task Reactivate_ResetsSinkForReuse()
    {
        var pool = new ContractTrackingArrayPool();
        var sink = CreateSink();

        await sink.ActivateAsync(CancellationToken.None);
        await sink.PresentAsync(CreateBuffer(pool, TimeSpan.Zero), CancellationToken.None);
        AdvanceAfterPresent(sink);
        await sink.DeactivateAsync(CancellationToken.None);

        await sink.ActivateAsync(CancellationToken.None);
        await sink.PresentAsync(CreateBuffer(pool, TimeSpan.Zero), CancellationToken.None);
        AdvanceAfterPresent(sink);
        await sink.DeactivateAsync(CancellationToken.None);

        await sink.DisposeAsync();

        pool.AssertAllReturnedExactlyOnce(expectedRented: 2);
    }

    [Fact]
    public async Task PresentAsync_AfterDispose_DisposesLateBufferAndDoesNotLeak()
    {
        var pool = new ContractTrackingArrayPool();
        var sink = CreateSink();
        await sink.DisposeAsync();

        var lateBuffer = CreateBuffer(pool, TimeSpan.FromMilliseconds(20));
        try
        {
            await sink.PresentAsync(lateBuffer, CancellationToken.None);
        }
        catch (ObjectDisposedException)
        {
            // Allowed after dispose; the sink still owns and must dispose the buffer.
        }

        pool.AssertAllReturnedExactlyOnce(expectedRented: 1);
    }

    [Fact]
    public async Task Claiming_EnforcesSingleClaimantAndRefusesAfterDispose()
    {
        var sink = CreateSink();
        if (!SupportsClaiming)
        {
            await sink.DisposeAsync();
            return;
        }

        var claimable = Assert.IsAssignableFrom<IClaimableSink>(sink);

        var first = claimable.TryClaim("contract-audio-1");
        Assert.NotNull(first);
        Assert.Equal("contract-audio-1", claimable.Claimant);
        Assert.Null(claimable.TryClaim("contract-audio-2"));

        first!.Dispose();
        Assert.Null(claimable.Claimant);

        var second = claimable.TryClaim("contract-audio-2");
        Assert.NotNull(second);
        Assert.Equal("contract-audio-2", claimable.Claimant);
        second!.Dispose();
        Assert.Null(claimable.Claimant);

        await sink.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => claimable.TryClaim("contract-audio-3"));
    }

    private static PcmAudioBuffer CreateBuffer(ArrayPool<short> pool, TimeSpan pts)
    {
        const int scalarCount = FramesPerBuffer * Channels;
        return PcmAudioBuffer.Create(
            capacity: scalarCount,
            sampleRate: SampleRate,
            channels: Channels,
            presentationTime: pts,
            state: scalarCount,
            fill: static (span, count) =>
            {
                span[..count].Clear();
                return count;
            },
            pool: pool
        );
    }

    private sealed class ContractTrackingArrayPool : ArrayPool<short>
    {
        private readonly object _lock = new();
        private readonly Dictionary<short[], int> _returnCounts = new(ReferenceEqualityComparer.Instance);
        private int _unknownReturns;

        public override short[] Rent(int minimumLength)
        {
            var array = new short[minimumLength];
            lock (_lock)
                _returnCounts[array] = 0;
            return array;
        }

        public override void Return(short[] array, bool clearArray = false)
        {
            lock (_lock)
            {
                if (_returnCounts.TryGetValue(array, out var count))
                    _returnCounts[array] = count + 1;
                else
                    _unknownReturns++;
            }
        }

        public void AssertAllReturnedExactlyOnce(int expectedRented)
        {
            lock (_lock)
            {
                Assert.Equal(expectedRented, _returnCounts.Count);
                Assert.Equal(0, _unknownReturns);
                Assert.All(_returnCounts.Values, static count => Assert.Equal(1, count));
            }
        }
    }
}

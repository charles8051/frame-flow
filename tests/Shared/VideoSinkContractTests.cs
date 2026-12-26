// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph;
using FrameFlow.Media;
using Xunit;

namespace FrameFlow.Tests.Shared;

/// <summary>
/// Shared contract suite for <see cref="IVideoSink"/> implementations (#916).
/// </summary>
public abstract class VideoSinkContractTests
{
    /// <summary>Creates a fresh sink instance for one contract test.</summary>
    protected abstract IVideoSink CreateSink();

    /// <summary>
    /// Whether the sink implements <see cref="IClaimableSink"/> and enforces single-claimant
    /// ownership and post-dispose refusal (ADR-0085, decision 6).
    /// </summary>
    protected virtual bool SupportsClaiming => false;

    [Fact]
    public async Task DisposeAsync_IsIdempotent()
    {
        var sink = CreateSink();

        await sink.DisposeAsync();
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task OnFormatChangedAsync_CompletesBeforeAndAfterPresent()
    {
        await using var sink = CreateSink();
        var format1 = new VideoFormatInfo(2, 2, PixelFormat.Bgra32);
        var format2 = new VideoFormatInfo(4, 4, PixelFormat.Bgra32);

        await sink.OnFormatChangedAsync(format1, CancellationToken.None);

        var frame = new ContractCountedVideoFrame(TimeSpan.Zero);
        await sink.PresentAsync(frame, CancellationToken.None);

        await sink.OnFormatChangedAsync(format2, CancellationToken.None);
    }

    [Fact]
    public async Task PresentAsync_ReleasesHeldFramesOnDispose()
    {
        var sink = CreateSink();
        var frame = new ContractCountedVideoFrame(TimeSpan.Zero);

        await sink.PresentAsync(frame, CancellationToken.None);
        await sink.DisposeAsync();

        Assert.Equal(0, frame.RefCount);
        Assert.Equal(frame.AddRefCount + 1, frame.DisposeCount);
    }

    [Fact]
    public async Task PresentAsync_MultipleFrames_NeverLeaksRefCountsOnDispose()
    {
        var sink = CreateSink();
        var frames = new[]
        {
            new ContractCountedVideoFrame(TimeSpan.Zero),
            new ContractCountedVideoFrame(TimeSpan.FromMilliseconds(33)),
            new ContractCountedVideoFrame(TimeSpan.FromMilliseconds(66)),
        };

        foreach (var frame in frames)
            await sink.PresentAsync(frame, CancellationToken.None);

        await sink.DisposeAsync();

        foreach (var frame in frames)
        {
            Assert.Equal(0, frame.RefCount);
            Assert.Equal(frame.AddRefCount + 1, frame.DisposeCount);
        }
    }

    [Fact]
    public async Task PresentAsync_AfterDispose_DisposesLateFrameAndDoesNotLeak()
    {
        var sink = CreateSink();
        await sink.DisposeAsync();

        var lateFrame = new ContractCountedVideoFrame(TimeSpan.FromMilliseconds(100));
        try
        {
            await sink.PresentAsync(lateFrame, CancellationToken.None);
        }
        catch (ObjectDisposedException)
        {
            // Allowed after dispose; the sink still owns and must dispose the frame.
        }

        Assert.Equal(0, lateFrame.RefCount);
        Assert.Equal(lateFrame.AddRefCount + 1, lateFrame.DisposeCount);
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

        var first = claimable.TryClaim("contract-player-1");
        Assert.NotNull(first);
        Assert.Equal("contract-player-1", claimable.Claimant);
        Assert.Null(claimable.TryClaim("contract-player-2"));

        first!.Dispose();
        Assert.Null(claimable.Claimant);

        var second = claimable.TryClaim("contract-player-2");
        Assert.NotNull(second);
        Assert.Equal("contract-player-2", claimable.Claimant);
        second!.Dispose();
        Assert.Null(claimable.Claimant);

        await sink.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => claimable.TryClaim("contract-player-3"));
    }

    /// <summary>
    /// Minimal 2x2 BGRA32 refcounted <see cref="IVideoFrame"/> that detects both leaks and
    /// double-disposes via exact <see cref="RefCount"/> tracking.
    /// </summary>
    protected sealed class ContractCountedVideoFrame : IVideoFrame
    {
        private readonly byte[] _pixels = new byte[2 * 2 * 4];
        private int _refCount = 1;
        private int _addRefCount;
        private int _disposeCount;

        public ContractCountedVideoFrame(TimeSpan pts)
        {
            Pts = pts;
        }

        public TimeSpan Pts { get; }
        public TimeSpan Duration => TimeSpan.FromMilliseconds(33);
        public int Width => 2;
        public int Height => 2;
        public PixelFormat Format => PixelFormat.Bgra32;
        public FrameMemoryDomain MemoryDomain => FrameMemoryDomain.Cpu;

        public int RefCount => Volatile.Read(ref _refCount);
        public int AddRefCount => Volatile.Read(ref _addRefCount);
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public IVideoFrame AddRef()
        {
            Interlocked.Increment(ref _addRefCount);
            Interlocked.Increment(ref _refCount);
            return this;
        }

        public CpuFrameData? AsCpu() => ToCpu();

        public CpuFrameData ToCpu() =>
            new(
                PlaneY: _pixels,
                PlaneU: ReadOnlyMemory<byte>.Empty,
                PlaneV: ReadOnlyMemory<byte>.Empty,
                StrideY: 2 * 4,
                StrideU: 0,
                StrideV: 0,
                Width: 2,
                Height: 2
            );

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            Interlocked.Decrement(ref _refCount);
        }
    }
}

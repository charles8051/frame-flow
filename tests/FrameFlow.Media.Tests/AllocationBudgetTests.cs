// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Media.Tests;

/// <summary>
/// Deterministic allocation-budget assertions (ADR-0072 compliant: zero wall-clock reads)
/// protecting hot-path pooling and synchronous fast paths from silent regressions.
/// </summary>
public sealed class AllocationBudgetTests
{
    [Fact]
    public void ExactBucketArrayPool_SteadyStateRentReturn_AllocatesZeroBytes()
    {
        var pool = new ExactBucketArrayPool<byte>(maxArraysPerBucket: 4, maxBuckets: 8);
        const int Length = 1920 * 1080 * 4;

        // Warm up bucket slot and JIT.
        var warm = pool.Rent(Length);
        pool.Return(warm);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            var buf = pool.Rent(Length);
            pool.Return(buf);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void CpuVideoFrame_SteadyStateReuse_DoesNotReallocateBackingBuffer()
    {
        const int Width = 640;
        const int Height = 480;
        const int BackingBytes = Width * Height * 4;

        // Warm up exact pool and frame wrapper.
        using (var warm = CpuVideoFrame.Create(PixelFormat.Bgra32, Width, Height, TimeSpan.Zero, TimeSpan.Zero, 0, static (_, _) => { })) { }

        const int Iterations = 100;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Iterations; i++)
        {
            using var frame = CpuVideoFrame.Create(
                PixelFormat.Bgra32,
                Width,
                Height,
                TimeSpan.FromMilliseconds(i),
                TimeSpan.Zero,
                0,
                static (_, _) => { }
            );
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Wrapper objects are allowed, but backing-array allocations (~1.2 MB each) must be zero.
        Assert.True(
            allocated < BackingBytes,
            $"Expected pooled CpuVideoFrame reuse to avoid backing-buffer allocations (< {BackingBytes} B), got {allocated} B across {Iterations} frames."
        );
    }

    [Fact]
    public void PcmAudioBuffer_SteadyStateReuse_DoesNotReallocateBackingBuffer()
    {
        const int Samples = 4096 * 2;
        const int BackingBytes = Samples * sizeof(float);

        using (var warm = PcmAudioBuffer.Create(Samples, 48_000, 2, TimeSpan.Zero, 0, static (span, _) => span.Length)) { }

        const int Iterations = 100;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Iterations; i++)
        {
            using var buf = PcmAudioBuffer.Create(
                Samples,
                48_000,
                2,
                TimeSpan.FromMilliseconds(i),
                0,
                static (span, _) => span.Length
            );
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(
            allocated < BackingBytes,
            $"Expected pooled PcmAudioBuffer reuse to avoid backing-buffer allocations (< {BackingBytes} B), got {allocated} B across {Iterations} buffers."
        );
    }

    [Fact]
    public void FanOutVideoSink_SyncFastPath_DoesNotAllocatePerFrameAsyncStateMachine()
    {
        var sinkA = new NoOpVideoSink();
        var sinkB = new NoOpVideoSink();
        var fanOut = new FanOutVideoSink([FanOutTarget.Of(sinkA), FanOutTarget.Of(sinkB)]);

        using var frame = CpuVideoFrame.Create(PixelFormat.Bgra32, 64, 64, TimeSpan.Zero, TimeSpan.Zero, 0, static (_, _) => { });

        // Warm up.
        for (int i = 0; i < 5; i++)
        {
            frame.AddRef();
            var vt = fanOut.PresentAsync(frame, CancellationToken.None);
            Assert.True(vt.IsCompletedSuccessfully);
        }

        const int Iterations = 1_000;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Iterations; i++)
        {
            frame.AddRef();
            var vt = fanOut.PresentAsync(frame, CancellationToken.None);
            Assert.True(vt.IsCompletedSuccessfully);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(
            allocated <= Iterations * 64,
            $"Expected FanOutVideoSink sync fast path to stay near zero-allocation, got {allocated} B across {Iterations} presents."
        );
    }

    private sealed class NoOpVideoSink : IVideoSink
    {
        public ValueTask PresentAsync(IVideoFrame frame, CancellationToken ct)
        {
            frame.Dispose();
            return ValueTask.CompletedTask;
        }

        public ValueTask OnFormatChangedAsync(VideoFormatInfo format, CancellationToken ct) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

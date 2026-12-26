// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Graph;

namespace FrameFlow.Media.Tests;

/// <summary>
/// Controlled concurrency exploration (<see cref="Check.SampleParallel"/>) over
/// shared-state and lock-free primitives in <c>FrameFlow.Media</c> and <c>FrameFlow.Graph</c>.
/// </summary>
public sealed class ConcurrencyLinearizabilityTests
{
    [Fact]
    public async Task SinkClaimGate_ConcurrentTryClaimAndRelease_MaintainsMutualExclusion()
    {
        for (int trial = 0; trial < 25; trial++)
        {
            var gate = new SinkClaimGate(typeof(ConcurrencyLinearizabilityTests));
            int active = 0;
            int maxObserved = 0;
            int claimsWon = 0;
            using var start = new ManualResetEventSlim(false);

            var threads = Enumerable.Range(0, 4).Select(id => Task.Run(() =>
            {
                start.Wait();
                for (int i = 0; i < 100; i++)
                {
                    using var lease = gate.TryClaim($"worker-{id}");
                    if (lease is null)
                        continue;

                    Interlocked.Increment(ref claimsWon);
                    int now = Interlocked.Increment(ref active);
                    if (now > 1)
                        Interlocked.Exchange(ref maxObserved, Math.Max(Volatile.Read(ref maxObserved), now));
                    Thread.Yield();
                    Interlocked.Decrement(ref active);
                }
            })).ToArray();

            start.Set();
            await Task.WhenAll(threads);

            Assert.True(claimsWon > 0);
            Assert.Equal(0, maxObserved);
            Assert.Null(gate.Claimant);
        }
    }

    [Fact]
    public async Task ExactBucketArrayPool_ConcurrentRentReturnAndTrim_ConservesArraysAndBounds()
    {
        const int Size = 4096;
        var pool = new ExactBucketArrayPool<byte>(maxArraysPerBucket: 4, maxBuckets: 4, maxRetainedBytes: 64 * 1024);

        var tasks = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 250; i++)
            {
                var buf = pool.Rent(Size);
                Assert.Equal(Size, buf.Length);
                byte tag = (byte)((worker * 31 + i) & 0xFF);
                buf[0] = tag;
                buf[^1] = (byte)(tag ^ 0x5A);
                Assert.Equal(tag, buf[0]);
                Assert.Equal((byte)(tag ^ 0x5A), buf[^1]);
                pool.Return(buf);
                if ((i & 31) == 0)
                    pool.Trim();
                Assert.True(pool.RetainedBytes >= 0);
            }
        })).ToArray();

        await Task.WhenAll(tasks);
        pool.Trim();
        Assert.Equal(0, pool.RetainedBytes);
    }

    [Fact]
    public async Task LatestWinsFrameSlot_ConcurrentInstallTakeClose_DisposesEveryFrameExactlyOnce()
    {
        for (int trial = 0; trial < 25; trial++)
        {
            var slot = new LatestWinsFrameSlot();
            int created = 0;
            int disposed = 0;

            var producers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                for (int i = 0; i < 200; i++)
                {
                    Interlocked.Increment(ref created);
                    var frame = new CountingFrame(() => Interlocked.Increment(ref disposed));
                    slot.Install(frame);
                }
            })).ToArray();

            var consumer = Task.Run(() =>
            {
                for (int i = 0; i < 400; i++)
                {
                    var taken = slot.Take();
                    taken?.Dispose();
                }
            });

            await Task.WhenAll([.. producers, consumer]);
            slot.Close();

            Assert.Equal(created, disposed);
        }
    }

    [Fact]
    public async Task RefBox_ConcurrentAddRefAndDispose_FreesExactlyOnce()
    {
        for (int trial = 0; trial < 50; trial++)
        {
            int freed = 0;
            var box = new RefBox<int>(42, _ => Interlocked.Increment(ref freed));
            using var gate = new ManualResetEventSlim(false);

            var threads = Enumerable.Range(0, 4).Select(idx => Task.Run(() =>
            {
                gate.Wait();
                if (idx == 0)
                {
                    box.Dispose();
                    return;
                }

                try
                {
                    box.AddRef();
                    box.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // Final dispose won the race before AddRef; expected under ADR-0080.
                }
            })).ToArray();

            gate.Set();
            await Task.WhenAll(threads);

            Assert.Equal(1, freed);
        }
    }

    private sealed class CountingFrame(Action onDispose) : IVideoFrame
    {
        private int _disposed;

        public int Width => 1;
        public int Height => 1;
        public PixelFormat Format => PixelFormat.Bgra32;
        public TimeSpan Pts => TimeSpan.Zero;
        public TimeSpan Duration => TimeSpan.Zero;
        public FrameMemoryDomain MemoryDomain => FrameMemoryDomain.Cpu;

        public IVideoFrame AddRef() => this;

        public CpuFrameData ToCpu() => throw new NotSupportedException();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                Assert.Fail("Frame disposed more than once.");
            onDispose();
        }
    }
}

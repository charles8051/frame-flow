// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using FrameFlow.Media.Core;

namespace FrameFlow.Media;

/// <summary>
/// Bounded, low-contention <see cref="ArrayPool{T}"/> that eliminates power-of-2 LOH waste on
/// recurring video frame dimensions (e.g. 1080p NV12, 4K DCI BGRA, 8K NV12) and tight-buckets
/// smaller audio buffers.
/// </summary>
/// <remarks>
/// Thread-safe and drop-in compatible with <see cref="ArrayPool{T}.Shared"/>. Returned arrays
/// whose length matches a bucket are retained up to <c>_maxArraysPerBucket</c>,
/// <c>_maxBuckets</c>, and <c>_maxRetainedBytes</c>; excess arrays are left to the GC instead of
/// being hoarded indefinitely.
/// </remarks>
internal sealed class ExactBucketArrayPool<T> : ArrayPool<T>
    where T : unmanaged
{
    public const int DefaultMaxArraysPerBucket = 8;
    public const int DefaultMaxBuckets = 16;
    public const long DefaultMaxRetainedBytes = 256L * 1024 * 1024;

    private static readonly int ElementSizeBytes = Unsafe.SizeOf<T>();

    /// <summary>Shared default pool for decoded media buffers.</summary>
    public static ExactBucketArrayPool<T> SharedMedia { get; } = new();

    private readonly int _maxArraysPerBucket;
    private readonly int _maxBuckets;
    private readonly long _maxRetainedBytes;

    // Hot-slot fast path for up to 4 active exact sizes. Each slot holds an immutable reference
    // to a Bucket whose Length is readonly, eliminating torn length/bucket reads.
    private readonly Bucket?[] _hotSlots = new Bucket?[4];
    private readonly ConcurrentDictionary<int, Bucket> _buckets = new();
    private readonly Lock _bucketCreationGate = new();
    private long _retainedBytes;
    private long _tick;

    private sealed class Bucket(int length, int maxItems)
    {
        public readonly int Length = length;
        public readonly Lock Gate = new();
        public readonly T[]?[] Items = new T[]?[maxItems];
        public int Count;
        public bool Evicted;
        public long LastAccessTick;
    }

    public ExactBucketArrayPool(
        int maxArraysPerBucket = DefaultMaxArraysPerBucket,
        int maxBuckets = DefaultMaxBuckets,
        long maxRetainedBytes = DefaultMaxRetainedBytes
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxArraysPerBucket, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBuckets, 1);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRetainedBytes);

        _maxArraysPerBucket = maxArraysPerBucket;
        _maxBuckets = maxBuckets;
        _maxRetainedBytes = maxRetainedBytes;
    }

    /// <summary>Approximate total bytes currently retained in pooled arrays.</summary>
    internal long RetainedBytes => Interlocked.Read(ref _retainedBytes);

    /// <summary>Number of distinct active bucket sizes.</summary>
    internal int BucketCount => _buckets.Count;

    public override T[] Rent(int minimumLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minimumLength);
        if (minimumLength == 0)
            return [];

        int bucketLength = ExactBucketSizing.BucketLengthFor(minimumLength, ElementSizeBytes);
        var bucket = FindHotBucket(bucketLength) ?? GetBucket(bucketLength);
        if (bucket is not null)
        {
            T[]? array = null;
            lock (bucket.Gate)
            {
                if (bucket.Count > 0)
                {
                    int idx = --bucket.Count;
                    array = bucket.Items[idx];
                    bucket.Items[idx] = null;
                    Volatile.Write(ref bucket.LastAccessTick, Interlocked.Increment(ref _tick));
                }
            }

            if (array is not null)
            {
                Interlocked.Add(ref _retainedBytes, -((long)array.Length * ElementSizeBytes));
                return array;
            }
        }

        return new T[bucketLength];
    }

    public override void Return(T[] array, bool clearArray = false)
    {
        ArgumentNullException.ThrowIfNull(array);
        if (array.Length == 0)
            return;

        // Ignore arrays whose length does not match a canonical bucket so foreign or oversized
        // arrays never create unreachable buckets.
        if (ExactBucketSizing.BucketLengthFor(array.Length, ElementSizeBytes) != array.Length)
            return;

        long arrayBytes = (long)array.Length * ElementSizeBytes;
        if (arrayBytes > _maxRetainedBytes)
            return;

        if (clearArray)
            array.AsSpan().Clear();

        var bucket = FindHotBucket(array.Length) ?? GetOrCreateBucket(array.Length);
        if (bucket is null)
            return;

        lock (bucket.Gate)
        {
            if (bucket.Evicted || bucket.Count >= bucket.Items.Length)
                return;

            long newRetained = Interlocked.Add(ref _retainedBytes, arrayBytes);
            if (newRetained > _maxRetainedBytes)
            {
                Interlocked.Add(ref _retainedBytes, -arrayBytes);
                return;
            }

            bucket.Items[bucket.Count++] = array;
            Volatile.Write(ref bucket.LastAccessTick, Interlocked.Increment(ref _tick));
        }
    }

    /// <summary>Drops all retained arrays, releasing memory immediately (e.g. on resolution change).</summary>
    public void Trim()
    {
        foreach (var pair in _buckets)
            DrainBucket(pair.Value, markEvicted: false);
    }

    private Bucket? FindHotBucket(int length)
    {
        var slots = _hotSlots;
        for (int i = 0; i < slots.Length; i++)
        {
            var bucket = Volatile.Read(ref slots[i]);
            if (bucket is not null && bucket.Length == length)
                return bucket;
        }
        return null;
    }

    private void RecordHotBucket(Bucket bucket)
    {
        int idx = (int)((uint)Interlocked.Increment(ref _tick) & 3u);
        Volatile.Write(ref _hotSlots[idx], bucket);
    }

    private Bucket? GetBucket(int length)
    {
        if (_buckets.TryGetValue(length, out var bucket))
        {
            RecordHotBucket(bucket);
            return bucket;
        }
        return null;
    }

    private Bucket? GetOrCreateBucket(int length)
    {
        if (_buckets.TryGetValue(length, out var existing))
        {
            RecordHotBucket(existing);
            return existing;
        }

        lock (_bucketCreationGate)
        {
            if (_buckets.TryGetValue(length, out existing))
            {
                RecordHotBucket(existing);
                return existing;
            }

            if (_buckets.Count >= _maxBuckets)
                EvictLeastRecentlyUsed();

            var created = new Bucket(length, _maxArraysPerBucket);
            _buckets[length] = created;
            RecordHotBucket(created);
            return created;
        }
    }

    private void EvictLeastRecentlyUsed()
    {
        Bucket? oldest = null;
        long oldestTick = long.MaxValue;
        foreach (var pair in _buckets)
        {
            long tick = Volatile.Read(ref pair.Value.LastAccessTick);
            if (tick < oldestTick)
            {
                oldestTick = tick;
                oldest = pair.Value;
            }
        }

        if (oldest is not null && _buckets.TryRemove(oldest.Length, out var removed))
        {
            DrainBucket(removed, markEvicted: true);
            var slots = _hotSlots;
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = Volatile.Read(ref slots[i]);
                if (ReferenceEquals(slot, removed))
                    Volatile.Write(ref slots[i], null);
            }
        }
    }

    private void DrainBucket(Bucket bucket, bool markEvicted)
    {
        int drained;
        lock (bucket.Gate)
        {
            if (markEvicted)
                bucket.Evicted = true;

            drained = bucket.Count;
            for (int i = 0; i < drained; i++)
                bucket.Items[i] = null;
            bucket.Count = 0;
        }

        if (drained > 0)
            Interlocked.Add(ref _retainedBytes, -((long)drained * bucket.Length * ElementSizeBytes));
    }
}

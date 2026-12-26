// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers;

namespace FrameFlow.Graph;

/// <summary>
/// Pool that allocates and recycles CPU-resident tensor buffers.
/// Concrete <see cref="CpuTensor{T}"/> instances rent from the pool;
/// the buffer returns when the final reference disposes.
/// </summary>
/// <remarks>
/// <para>
/// Backed by an <see cref="ArrayPool{Byte}"/> — by default the shared
/// pool, which is sufficient for general-purpose use. A custom pool may
/// be supplied to constrain memory pressure for known-size workloads.
/// </para>
/// <para>
/// The pool tracks <see cref="Outstanding"/> as a diagnostic — the
/// number of tensors that have been rented and not yet had their final
/// reference disposed. A persistently growing value indicates a
/// downstream consumer leaking references.
/// </para>
/// <para>
/// The pool itself is thread-safe; concurrent <see cref="Rent{T}"/> and
/// internal-Return calls are lock-free.
/// </para>
/// </remarks>
public sealed class CpuTensorPool : IDisposable
{
    private readonly ArrayPool<byte> _arrayPool;
    private long _outstanding;
    private long _totalRented;
    private long _totalReturned;
    private bool _disposed;

    /// <summary>
    /// Number of tensors that have been rented and not yet had their
    /// final reference disposed.
    /// </summary>
    public long Outstanding => Interlocked.Read(ref _outstanding);

    /// <summary>Total tensors ever rented from this pool.</summary>
    public long TotalRented => Interlocked.Read(ref _totalRented);

    /// <summary>Total tensors whose final reference has disposed.</summary>
    public long TotalReturned => Interlocked.Read(ref _totalReturned);

    /// <summary>
    /// Creates a pool backed by the supplied <paramref name="arrayPool"/>,
    /// or <see cref="ArrayPool{Byte}.Shared"/> by default.
    /// </summary>
    public CpuTensorPool(ArrayPool<byte>? arrayPool = null)
    {
        _arrayPool = arrayPool ?? ArrayPool<byte>.Shared;
    }

    /// <summary>
    /// Rents a tensor of the given <paramref name="shape"/> with element
    /// type <typeparamref name="T"/>. The returned tensor has refcount 1
    /// and is owned by the caller; <c>Dispose</c> drops the count to zero
    /// and returns the underlying buffer to the pool.
    /// </summary>
    /// <typeparam name="T">
    /// The element type. Must be unmanaged and have a corresponding
    /// <see cref="DType"/>; see <see cref="CpuTensor{T}"/> for the list.
    /// </typeparam>
    public CpuTensor<T> Rent<T>(TensorShape shape)
        where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        var byteCount = shape.ByteCount(TensorDTypes.Resolve<T>(nameof(CpuTensorPool)));
        if (byteCount > int.MaxValue)
        {
            throw new ArgumentException(
                $"Tensor would require {byteCount} bytes, exceeding int.MaxValue ({int.MaxValue}).",
                nameof(shape)
            );
        }

        var buffer = _arrayPool.Rent((int)byteCount);
        CpuTensor<T> tensor;
        try
        {
            tensor = new CpuTensor<T>(buffer, shape, this);
        }
        catch
        {
            _arrayPool.Return(buffer);
            throw;
        }
        Interlocked.Increment(ref _outstanding);
        Interlocked.Increment(ref _totalRented);
        return tensor;
    }

    internal void Return(byte[] buffer)
    {
        _arrayPool.Return(buffer);
        Interlocked.Decrement(ref _outstanding);
        Interlocked.Increment(ref _totalReturned);
    }

    /// <summary>
    /// Marks the pool as disposed. Subsequent <see cref="Rent{T}"/> calls
    /// throw; in-flight tensors that haven't had their final reference
    /// disposed remain valid and will return their buffers normally.
    /// </summary>
    public void Dispose()
    {
        Volatile.Write(ref _disposed, true);
        // ArrayPool.Shared lives forever; nothing to release. Custom
        // arraypools managed by the caller are the caller's concern.
    }
}

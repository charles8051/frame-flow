// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Threading.Channels;

namespace FrameFlow.Graph;

/// <summary>
/// Hands an item somebody must release over to a channel, so that exactly one side owns it.
/// </summary>
internal static class OwnedChannelWrite
{
    /// <summary>
    /// Attempts a synchronous, non-blocking owned write. Returns <see langword="true"/> when the
    /// channel took ownership of <paramref name="item"/>; returns <see langword="false"/> when the
    /// token is cancelled, the channel is full, or the channel is closed (caller retains ownership).
    /// </summary>
    internal static bool TryWriteOwned<T>(
        this ChannelWriter<T> writer,
        T item,
        CancellationToken cancellationToken
    ) => !cancellationToken.IsCancellationRequested && writer.TryWrite(item);

    /// <summary>
    /// Writes <paramref name="item"/>, waiting for room. When this completes the channel owns the
    /// item; when it throws the caller still does, and the channel never delivers it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It throws what <see cref="ChannelWriter{T}.WriteAsync"/> throws, and is not written with it.
    /// On .NET 10 a bounded channel's <c>WriteAsync</c> can throw
    /// <see cref="OperationCanceledException"/> and deliver the item all the same, when the token is
    /// cancelled while the write is registering for the cancellation (dotnet/runtime#132230). The
    /// caller and the reader then both release the item, which for a native packet frees it twice
    /// and ends the process with a corrupted heap (#897).
    /// </para>
    /// <para>
    /// The wait carries no item, and <see cref="ChannelWriter{T}.TryWrite"/> says whether the
    /// channel took it, so a cancelled wait leaves nothing in doubt.
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="ChannelClosedException">The channel was completed.</exception>
    internal static ValueTask WriteOwnedAsync<T>(
        this ChannelWriter<T> writer,
        T item,
        CancellationToken cancellationToken
    )
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled(cancellationToken);
        return writer.TryWrite(item)
            ? ValueTask.CompletedTask
            : WriteOnceRoomAsync(writer, item, cancellationToken);
    }

    private static async ValueTask WriteOnceRoomAsync<T>(
        ChannelWriter<T> writer,
        T item,
        CancellationToken cancellationToken
    )
    {
        // Another writer can take the room first, and then this one waits again.
        while (await WaitForRoomAsync(writer, cancellationToken).ConfigureAwait(false))
        {
            if (writer.TryWrite(item))
                return;
        }

        throw new ChannelClosedException();
    }

    // A channel completed with an error throws it from the wait; WriteAsync wraps it.
    private static async ValueTask<bool> WaitForRoomAsync<T>(
        ChannelWriter<T> writer,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await writer.WaitToWriteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new ChannelClosedException(error);
        }
    }
}

using System.Threading.Channels;
using Xunit;

namespace FrameFlow.Graph.Tests;

/// <summary>
/// A write that throws leaves the item with its writer, and one that completes has handed it over,
/// so the item is released once (#897).
/// </summary>
public sealed class OwnedChannelWriteTests
{
    /// <summary>
    /// The channel here is the .NET 10 one at the moment its race is lost: it delivers the item of a
    /// <c>WriteAsync</c> it reports as cancelled. The race itself is inside the runtime and cannot be
    /// raised on demand, so the double stands in for it.
    /// </summary>
    [Fact]
    public async Task A_cancelled_write_is_not_delivered_by_a_channel_that_loses_the_cancellation_race()
    {
        using var cancellation = new CancellationTokenSource();
        var writer = new RaceLosingWriter(cancellation);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await writer.WriteOwnedAsync("item", cancellation.Token)
        );

        Assert.Empty(writer.Delivered);
    }

    [Fact]
    public async Task A_write_cancelled_while_it_waits_for_room_is_not_delivered()
    {
        var channel = FullChannel();
        using var cancellation = new CancellationTokenSource();
        var write = channel.Writer.WriteOwnedAsync("second", cancellation.Token);
        Assert.False(write.IsCompleted);

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await write);
        Assert.True(channel.Reader.TryRead(out var first));
        Assert.Equal("first", first);
        Assert.False(channel.Reader.TryRead(out _));
    }

    [Fact]
    public async Task A_write_that_waits_is_delivered_once_there_is_room()
    {
        var channel = FullChannel();
        var write = channel.Writer.WriteOwnedAsync("second", CancellationToken.None);
        Assert.False(write.IsCompleted);

        Assert.True(channel.Reader.TryRead(out _));

        await write;
        Assert.True(channel.Reader.TryRead(out var second));
        Assert.Equal("second", second);
    }

    [Fact]
    public async Task A_token_cancelled_before_the_write_writes_nothing()
    {
        var channel = Channel.CreateBounded<string>(1);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await channel.Writer.WriteOwnedAsync("item", new CancellationToken(canceled: true))
        );

        Assert.False(channel.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_completed_channel_throws_as_WriteAsync_does(bool withError)
    {
        var channel = Channel.CreateBounded<string>(1);
        var error = withError ? new InvalidOperationException("upstream") : null;
        channel.Writer.Complete(error);

        var thrown = await Assert.ThrowsAsync<ChannelClosedException>(async () =>
            await channel.Writer.WriteOwnedAsync("item", CancellationToken.None)
        );

        Assert.Same(error, thrown.InnerException);
    }

    private static Channel<string> FullChannel()
    {
        var channel = Channel.CreateBounded<string>(1);
        Assert.True(channel.Writer.TryWrite("first"));
        return channel;
    }

    /// <summary>
    /// A full channel whose token is cancelled as a wait or a write registers for it.
    /// </summary>
    private sealed class RaceLosingWriter(CancellationTokenSource cancellation) : ChannelWriter<string>
    {
        public List<string> Delivered { get; } = [];

        public override bool TryWrite(string item) => false;

        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return ValueTask.FromCanceled<bool>(cancellationToken);
        }

        public override ValueTask WriteAsync(string item, CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            Delivered.Add(item);
            return ValueTask.FromCanceled(cancellationToken);
        }
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Encoding;
using Xunit;

namespace FrameFlow.Tests.Shared;

/// <summary>
/// Shared contract suite for <see cref="IMuxer"/> implementations (#946).
/// </summary>
public abstract class MuxerContractTests
{
    /// <summary>A created muxer paired with an open encoder, a closed encoder, and a packet factory.</summary>
    protected sealed class MuxerFixture : IAsyncDisposable
    {
        private readonly Func<ValueTask>? _cleanup;

        public MuxerFixture(
            IMuxer muxer,
            IVideoEncoder openEncoder,
            IVideoEncoder closedEncoder,
            Func<long, EncodedPacket> createPacket,
            Func<ValueTask>? cleanup = null
        )
        {
            Muxer = muxer;
            OpenEncoder = openEncoder;
            ClosedEncoder = closedEncoder;
            CreatePacket = createPacket;
            _cleanup = cleanup;
        }

        public IMuxer Muxer { get; }
        public IVideoEncoder OpenEncoder { get; }
        public IVideoEncoder ClosedEncoder { get; }
        public Func<long, EncodedPacket> CreatePacket { get; }

        public async ValueTask DisposeAsync()
        {
            await Muxer.DisposeAsync();
            OpenEncoder.Dispose();
            ClosedEncoder.Dispose();
            if (_cleanup is not null)
                await _cleanup();
        }
    }

    /// <summary>Whether the underlying muxer/codec backend is available in this environment.</summary>
    protected virtual bool IsAvailable => true;

    /// <summary>Creates a fresh fixture for one contract test.</summary>
    protected abstract ValueTask<MuxerFixture> CreateFixtureAsync();

    [Fact]
    public async Task DisposeAsync_BeforeStart_IsIdempotent()
    {
        if (!IsAvailable)
            return;

        await using var fixture = await CreateFixtureAsync();
        await fixture.Muxer.DisposeAsync();
        await fixture.Muxer.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_AfterStartWithoutComplete_IsIdempotent()
    {
        if (!IsAvailable)
            return;

        await using var fixture = await CreateFixtureAsync();
        fixture.Muxer.AddVideoStream(fixture.OpenEncoder);
        await fixture.Muxer.StartAsync();

        await fixture.Muxer.DisposeAsync();
        await fixture.Muxer.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_AndCompleteAsync_AfterValidLifecycle_AreIdempotent()
    {
        if (!IsAvailable)
            return;

        await using var fixture = await CreateFixtureAsync();
        int streamIndex = fixture.Muxer.AddVideoStream(fixture.OpenEncoder);
        Assert.True(streamIndex >= 0);

        await fixture.Muxer.StartAsync();
        using var packet = fixture.CreatePacket(0);
        await fixture.Muxer.WriteAsync(packet);

        await fixture.Muxer.CompleteAsync();
        await fixture.Muxer.CompleteAsync();
        await fixture.Muxer.DisposeAsync();
        await fixture.Muxer.DisposeAsync();
    }

    [Fact]
    public async Task AddVideoStream_ValidatesEncoderAndLifecycleState()
    {
        if (!IsAvailable)
            return;

        await using var fixture = await CreateFixtureAsync();

        Assert.Throws<ArgumentNullException>(() => fixture.Muxer.AddVideoStream(null!));
        Assert.Throws<InvalidOperationException>(() => fixture.Muxer.AddVideoStream(fixture.ClosedEncoder));

        fixture.Muxer.AddVideoStream(fixture.OpenEncoder);
        await fixture.Muxer.StartAsync();

        Assert.Throws<InvalidOperationException>(() => fixture.Muxer.AddVideoStream(fixture.OpenEncoder));
    }

    [Fact]
    public async Task StartAsync_BeforeAddingStream_ThrowsInvalidOperationException()
    {
        if (!IsAvailable)
            return;

        await using var fixture = await CreateFixtureAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Muxer.StartAsync().AsTask());
    }

    [Fact]
    public async Task WriteAsync_ValidatesArgumentsAndLifecycle_AndPreservesPacketOwnership()
    {
        if (!IsAvailable)
            return;

        await using var fixture = await CreateFixtureAsync();
        using var packet = fixture.CreatePacket(0);

        await Assert.ThrowsAsync<ArgumentNullException>(() => fixture.Muxer.WriteAsync(null!).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Muxer.WriteAsync(packet).AsTask());

        fixture.Muxer.AddVideoStream(fixture.OpenEncoder);
        await fixture.Muxer.StartAsync();
        await fixture.Muxer.WriteAsync(packet);

        // Caller still owns the packet: AddRef must succeed because WriteAsync did not dispose it.
        var extraRef = packet.AddRef();
        Assert.Same(packet, extraRef);
        extraRef.Dispose();

        await fixture.Muxer.CompleteAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Muxer.WriteAsync(packet).AsTask());
    }

    [Fact]
    public async Task PostDispose_OperationsThrowObjectDisposedException()
    {
        if (!IsAvailable)
            return;

        await using var fixture = await CreateFixtureAsync();
        using var packet = fixture.CreatePacket(0);
        await fixture.Muxer.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => fixture.Muxer.AddVideoStream(fixture.OpenEncoder));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => fixture.Muxer.StartAsync().AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => fixture.Muxer.WriteAsync(packet).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => fixture.Muxer.CompleteAsync().AsTask());
    }
}

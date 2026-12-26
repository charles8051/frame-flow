// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding;
using FrameFlow.Encoding.Internal;
using FrameFlow.Media;
using FrameFlow.Tests.Shared;

namespace FrameFlow.Encoding.Tests;

public sealed class InMemoryMuxerContractTests : MuxerContractTests
{
    protected override ValueTask<MuxerFixture> CreateFixtureAsync()
    {
        var open = new StubVideoEncoder(isOpen: true);
        var closed = new StubVideoEncoder(isOpen: false);
        var muxer = new InMemoryMuxer();
        return ValueTask.FromResult(
            new MuxerFixture(
                muxer,
                open,
                closed,
                pts => new EncodedPacket([1, 2, 3, 4], pts, pts, 1, 1, 30, isKeyFrame: pts == 0)
            )
        );
    }

    private sealed class StubVideoEncoder(bool isOpen) : IVideoEncoder
    {
        public bool IsOpen { get; } = isOpen;

        public EncoderInfo Info { get; } = new("stub", 320, 240, 30, 1);

        public IReadOnlyList<EncodedPacket> Encode(IVideoFrame frame) => [];

        public IReadOnlyList<EncodedPacket> Flush() => [];

        public void Dispose() { }
    }

    private sealed class InMemoryMuxer : IMuxer
    {
        private int _streamCount;
        private bool _started;
        private bool _completed;
        private bool _disposed;

        public int AddVideoStream(IVideoEncoder encoder)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(encoder);
            if (_started)
                throw new InvalidOperationException("Cannot add a stream after the muxer has started.");
            if (!encoder.IsOpen)
                throw new InvalidOperationException("The encoder must be open before it is added to the muxer.");
            return _streamCount++;
        }

        public int AddStreamCopy(IDemuxSession source, int sourceStreamIndex)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(source);
            if (_started)
                throw new InvalidOperationException("Cannot add a stream after the muxer has started.");
            ArgumentOutOfRangeException.ThrowIfNegative(sourceStreamIndex);
            return _streamCount++;
        }

        public ValueTask StartAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
                throw new InvalidOperationException("Muxer already started.");
            if (_streamCount == 0)
                throw new InvalidOperationException("Add a stream before starting the muxer.");
            ct.ThrowIfCancellationRequested();
            _started = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask WriteAsync(EncodedPacket packet, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(packet);
            if (!_started)
                throw new InvalidOperationException("Call StartAsync before writing packets.");
            if (_completed)
                throw new InvalidOperationException("Cannot write after CompleteAsync.");
            ct.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask WriteAsync(
            DemuxPacket packet,
            int outputStreamIndex,
            TimeSpan? timestampOffset = null,
            CancellationToken ct = default
        )
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentNullException.ThrowIfNull(packet);
            if (!_started)
                throw new InvalidOperationException("Call StartAsync before writing packets.");
            if (_completed)
                throw new InvalidOperationException("Cannot write after CompleteAsync.");
            if ((uint)outputStreamIndex >= (uint)_streamCount)
                throw new ArgumentOutOfRangeException(nameof(outputStreamIndex));
            ct.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteAsync(CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_started || _completed)
                return ValueTask.CompletedTask;
            ct.ThrowIfCancellationRequested();
            _completed = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

public sealed class Mp4MuxerContractTests : MuxerContractTests, IClassFixture<FfmpegBootstrapFixture>
{
    public Mp4MuxerContractTests(FfmpegBootstrapFixture _) { }

    [RequiresFfmpegFact]
    public override Task DisposeAsync_BeforeStart_IsIdempotent() =>
        base.DisposeAsync_BeforeStart_IsIdempotent();

    [RequiresFfmpegFact]
    public override Task DisposeAsync_AfterStartWithoutComplete_IsIdempotent() =>
        base.DisposeAsync_AfterStartWithoutComplete_IsIdempotent();

    [RequiresFfmpegFact]
    public override Task DisposeAsync_AndCompleteAsync_AfterValidLifecycle_AreIdempotent() =>
        base.DisposeAsync_AndCompleteAsync_AfterValidLifecycle_AreIdempotent();

    [RequiresFfmpegFact]
    public override Task AddVideoStream_ValidatesEncoderAndLifecycleState() =>
        base.AddVideoStream_ValidatesEncoderAndLifecycleState();

    [RequiresFfmpegFact]
    public override Task StartAsync_BeforeAddingStream_ThrowsInvalidOperationException() =>
        base.StartAsync_BeforeAddingStream_ThrowsInvalidOperationException();

    [RequiresFfmpegFact]
    public override Task WriteAsync_ValidatesArgumentsAndLifecycle_AndPreservesPacketOwnership() =>
        base.WriteAsync_ValidatesArgumentsAndLifecycle_AndPreservesPacketOwnership();

    [RequiresFfmpegFact]
    public override Task PostDispose_OperationsThrowObjectDisposedException() =>
        base.PostDispose_OperationsThrowObjectDisposedException();

    protected override ValueTask<MuxerFixture> CreateFixtureAsync()
    {
        var options = new H264EncoderOptions
        {
            FrameRateNumerator = 30,
            FrameRateDenominator = 1,
            BitRate = 1_000_000,
            GopSize = 30,
        };
        var open = new H264VideoEncoder(options);
        var closed = new H264VideoEncoder(options);
        EncodedPacket? seedPacket = null;
        try
        {
            using var frame = SyntheticFrames.CreateBgra(320, 240, 0, 30);
            var packets = open.Encode(frame);
            if (packets.Count > 0)
            {
                seedPacket = packets[0];
                for (int i = 1; i < packets.Count; i++)
                    packets[i].Dispose();
            }

            var tempPath = Path.Combine(
                Path.GetTempPath(),
                $"frameflow-muxer-contract-{Guid.NewGuid():N}.mp4"
            );
            var muxer = new Mp4Muxer(tempPath);
            var capturedSeed = seedPacket;
            seedPacket = null;

            return ValueTask.FromResult(
                new MuxerFixture(
                    muxer,
                    open,
                    closed,
                    pts =>
                        capturedSeed is not null && pts == 0
                            ? (EncodedPacket)capturedSeed.AddRef()
                            : new EncodedPacket(
                                capturedSeed is not null ? capturedSeed.Data.ToArray() : [0, 0, 0, 1],
                                pts,
                                pts,
                                1,
                                1,
                                30,
                                isKeyFrame: pts == 0
                            ),
                    cleanup: () =>
                    {
                        capturedSeed?.Dispose();
                        try
                        {
                            if (File.Exists(tempPath))
                                File.Delete(tempPath);
                        }
                        catch
                        {
                            // Best-effort temp cleanup.
                        }
                        return ValueTask.CompletedTask;
                    }
                )
            );
        }
        catch
        {
            seedPacket?.Dispose();
            open.Dispose();
            closed.Dispose();
            throw;
        }
    }
}

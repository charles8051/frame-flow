// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding;
using FrameFlow.Media.Diagnostics;
using FrameFlow.Native.Interop;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// <see cref="PausedFrameCache"/> with the video source that fills and reads it: which frames are held, on
/// which timeline they are read, and that each is let go of once. <c>PausedFrameWindowTests</c> covers what is
/// kept and what it answers.
/// </summary>
public sealed class PausedFrameCacheTests
{
    /// <summary>The pixels of one 2 x 2 Bgra32 frame.</summary>
    private const long FrameBytes = 16;

    private const long Roomy = FrameBytes * 100;

    [Fact]
    public async Task ARunThatFills_KeepsEveryFrameItDecodes_AndPassesOnTheOnesItWould()
    {
        var item = new Item(Roomy, 0, 1, 2, 3);

        Assert.Equal([1, 2, 3], await item.WalkAsync(target: 1.5));

        Assert.Equal([0, 1, 2, 3], item.Kept);
        Assert.All(item.Decoded, static f => Assert.NotNull(f.AsCpu()));

        item.Cache.Drop();
        Assert.Empty(item.Kept);
        Assert.All(item.Decoded, static f => Assert.Null(f.AsCpu()));
    }

    [Fact]
    public async Task ARunThatDoesNotFill_KeepsNothing_AndLeavesWhatThereIs()
    {
        var item = new Item(Roomy, 0, 1, 2, 3);
        await item.WalkAsync(target: 2);
        var before = item.Cache.Window;

        item.Rewind();
        await item.WalkAsync(target: 3, fills: false);

        Assert.Same(before, item.Cache.Window);
        Assert.All(item.Decoded.Skip(4), static f => Assert.Null(f.AsCpu()));
    }

    [Fact]
    public async Task WithNoRoomSet_NothingIsKept()
    {
        var item = new Item(maxBytes: 0, 0, 1, 2);

        Assert.Equal([1, 2], await item.WalkAsync(target: 1));

        Assert.Empty(item.Kept);
        Assert.All(item.Decoded, static f => Assert.Null(f.AsCpu()));
    }

    [Fact]
    public async Task PastTheLimit_TheOldestFramesAreLetGo()
    {
        var item = new Item(FrameBytes * 8, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9);

        await item.WalkAsync(target: 9);

        Assert.Equal([2, 3, 4, 5, 6, 7, 8, 9], item.Kept);
        Assert.Equal([0, 1], item.Decoded.Where(static f => f.AsCpu() is null).Select(static f => f.Pts.TotalSeconds));
    }

    [Fact]
    public async Task ARunOverTheKeptFrames_ReadsThemFromTheOneGiven_OnItsTimeline_AndNeverTheDecoder()
    {
        var item = new Item(Roomy, 0, 1, 2, 3);
        await item.WalkAsync(target: 3);
        var reads = item.Reads;

        var timeline = TimelineId.Next();
        item.ArmKept(index: 1, timeline);
        var first = (await item.ReadAsync())!;
        var second = (await item.ReadAsync())!;

        Assert.Equal((At(1), timeline), (first.Pts, first.Timeline));
        Assert.Equal((At(2), timeline), (second.Pts, second.Timeline));
        Assert.Equal(reads, item.Reads);

        // One that was read outlives the drop, since its holder has a reference of its own.
        item.Cache.Drop();
        Assert.NotNull(first.AsCpu());
        Assert.Null(await item.ReadAsync());
        first.Dispose();
        second.Dispose();
        Assert.All(item.Decoded, static f => Assert.Null(f.AsCpu()));
    }

    [Fact]
    public async Task ARunOverTheKeptFrames_StopsAtItsEnd()
    {
        var item = new Item(Roomy, 0, 1, 2, 3);
        await item.WalkAsync(target: 3);

        item.ArmKept(index: 0, TimelineId.Next(), end: 2);

        Assert.Equal([0, 1], await item.ReadToEndAsync());
        Assert.Null(await item.ReadAsync());
    }

    [Fact]
    public void AFrameThatCannotBeKept_EmptiesIt_AndTheRunFillsItNoMore()
    {
        var cache = new PausedFrameCache(Roomy, new Copies());
        using var cpu = Frame(1);
        using var other = new CountedFrame(At(2));
        cache.BeginRun(fills: true, fromSourceStart: true);
        cache.Offer(cpu, At(1));

        cache.Offer(other, At(2));
        Assert.Equal(0, cache.Window.Count);
        Assert.Equal(1, other.References);

        cache.Offer(cpu, At(3));
        Assert.Equal(0, cache.Window.Count);
    }

    [Fact]
    public void AfterADrop_TheRunUnderWayFillsItNoMore()
    {
        var cache = new PausedFrameCache(Roomy, new Copies());
        using var frame = Frame(1);
        cache.BeginRun(fills: true, fromSourceStart: true);
        cache.Offer(frame, At(1));

        cache.Drop();
        cache.Offer(frame, At(2));

        Assert.Equal(0, cache.Window.Count);
        Assert.Null(cache.Read(0, TimelineId.None));
    }

    // ── Frames on the GPU ───────────────────────────────────────────────────
    // An AVFrame with nothing in it stands for the surface, so these need FFmpeg and no GPU.

    [RequiresFfmpegFact]
    public void AGpuFrame_IsKeptAsACopy_AndTheDecodersOwnIsLeftAlone()
    {
        var copies = new Copies();
        var cache = new PausedFrameCache(Roomy, copies);
        cache.BeginRun(fills: true, fromSourceStart: true);
        using (var decoded = GpuFrame(1))
            cache.Offer(decoded, At(1));

        Assert.Equal((1, 6L), (cache.Window.Count, cache.Window.Bytes));
        var timeline = TimelineId.Next();
        var read = Assert.IsType<GpuVideoFrame>(cache.Read(0, timeline));
        Assert.Equal((At(1), timeline), (read.Pts, read.Timeline));
        Assert.Equal(Assert.Single(copies.Made).NativeAvFrame, read.NativeAvFrame);

        // The reader has a reference of its own.
        cache.Drop();
        Assert.Equal(1, copies.Releases);
        Assert.NotEqual(nint.Zero, read.NativeAvFrame);
        read.Dispose();
        Assert.Equal(nint.Zero, copies.Made[0].NativeAvFrame);
    }

    [RequiresFfmpegFact]
    public void PastTheLimit_ACopyIsLetGo_BeforeTheNextIsMade()
    {
        var copies = new Copies();
        var cache = new PausedFrameCache(6 * 8, copies);
        cache.BeginRun(fills: true, fromSourceStart: true);
        var alive = new List<int>();
        copies.Copying = () => alive.Add(copies.Made.Count(static f => f.NativeAvFrame != nint.Zero));

        for (var i = 0; i < 10; i++)
        {
            using var decoded = GpuFrame(i);
            cache.Offer(decoded, At(i));
        }

        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 7, 7], alive);
        Assert.Equal(8, cache.Window.Count);
        cache.Drop();
        Assert.All(copies.Made, static f => Assert.Equal(nint.Zero, f.NativeAvFrame));
    }

    [RequiresFfmpegFact]
    public void ACopyThatFails_EmptiesIt_AndTheRunFillsItNoMore_ButTheNextDoes()
    {
        var copies = new Copies();
        var cache = new PausedFrameCache(Roomy, copies);
        cache.BeginRun(fills: true, fromSourceStart: true);
        using var decoded = GpuFrame(1);
        cache.Offer(decoded, At(1));

        copies.Fails = true;
        cache.Offer(decoded, At(2));
        copies.Fails = false;
        cache.Offer(decoded, At(3));

        Assert.Equal(0, cache.Window.Count);
        Assert.Equal(nint.Zero, Assert.Single(copies.Made).NativeAvFrame);

        cache.BeginRun(fills: true, fromSourceStart: true);
        cache.Offer(decoded, At(1));
        Assert.Equal(1, cache.Window.Count);
        cache.Drop();
    }

    [RequiresFfmpegFact]
    public void OnceTheDeviceIsLost_ItAnswersNothing_AndTheNextRunLetsGoOfTheCopies()
    {
        var copies = new Copies();
        var cache = new PausedFrameCache(Roomy, copies);
        cache.BeginRun(fills: true, fromSourceStart: true);
        using var decoded = GpuFrame(1);
        cache.Offer(decoded, At(1));

        copies.DeviceLost = true;

        Assert.Same(PausedFrameWindow.Empty, cache.Window);

        // A run that keeps nothing itself, such as a plain seek's, lets go of them too.
        cache.BeginRun(fills: false, fromSourceStart: true);
        Assert.Equal(nint.Zero, Assert.Single(copies.Made).NativeAvFrame);
        Assert.Equal(1, copies.Releases);
    }

    /// <summary>A 2 x 2 NV12 frame, of six bytes, with no surface behind it.</summary>
    private static GpuVideoFrame GpuFrame(double seconds) =>
        GpuVideoFrame.FromOwnedAvFrame(
            FFAvUtil.av_frame_alloc(), 2, 2, PixelFormat.Nv12, At(seconds), TimeSpan.Zero, HardwareDecodeBackendKind.D3D11Va);

    /// <summary>Copies that have no surface, and say what the test tells them to.</summary>
    private sealed class Copies : IGpuFrameCopies
    {
        public List<GpuVideoFrame> Made { get; } = [];

        public int Releases { get; private set; }

        public bool Fails { get; set; }

        public Action? Copying { get; set; }

        public bool DeviceLost { get; set; }

        public bool Takes(GpuVideoFrame frame) => true;

        public GpuVideoFrame? Copy(GpuVideoFrame frame)
        {
            Copying?.Invoke();
            if (Fails)
                return null;
            var copy = GpuVideoFrame.CopyOf(frame, FFAvUtil.av_frame_alloc());
            Made.Add(copy);
            return copy;
        }

        public void Release() => Releases++;
    }

    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);

    private static CpuVideoFrame Frame(double seconds) =>
        CpuVideoFrame.Create(PixelFormat.Bgra32, 2, 2, At(seconds), TimeSpan.Zero, 0, static (_, _) => { });

    /// <summary>A source with a frame at each of <paramref name="times"/>, and what a paused item keeps of it.</summary>
    private sealed class Item
    {
        private readonly StillFrameSource _source;
        private readonly SourceNode<IVideoFrame> _node;
        private readonly double[] _times;
        private int _next;

        public Item(long maxBytes, params double[] times)
        {
            _times = times;
            Cache = new PausedFrameCache(maxBytes, new Copies());
            _source = new StillFrameSource(Cache);
            _node = _source.Over(new SourceNode<IVideoFrame>("video-source", _ => ValueTask.FromResult(Decode())));
        }

        public PausedFrameCache Cache { get; }

        /// <summary>Every frame decoded. The source that was given each has let it go or passed it on.</summary>
        public List<CpuVideoFrame> Decoded { get; } = [];

        public int Reads { get; private set; }

        public IEnumerable<double> Kept => Cache.Window.Times.Select(static t => t.TotalSeconds);

        public void Rewind() => _next = 0;

        /// <summary>Walks from the source's start for the frame covering a time, and on to the end.</summary>
        public Task<List<double>> WalkAsync(double target, bool fills = true)
        {
            var start = new StillRunStart(StillFrameBound.Covering(At(target)), null, FromSourceStart: true) { Fills = fills };
            _source.Arm(new StillRun(start, static (_, _) => { }), TimelineId.None, end: null);
            return ReadToEndAsync();
        }

        public void ArmKept(int index, TimelineId timeline, double? end = null)
        {
            var start = new StillRunStart(StillFrameBound.Covering(default), null, FromSourceStart: false) { Kept = index };
            _source.Arm(new StillRun(start, static (_, _) => { }), timeline, end is { } at ? At(at) : null);
        }

        public Task<IVideoFrame?> ReadAsync() => _node.Body(CancellationToken.None).AsTask();

        public async Task<List<double>> ReadToEndAsync()
        {
            var seconds = new List<double>();
            while (await ReadAsync() is { } frame)
            {
                seconds.Add(frame.Pts.TotalSeconds);
                frame.Dispose();
            }
            return seconds;
        }

        private IVideoFrame? Decode()
        {
            Reads++;
            if (_next == _times.Length)
                return null;
            var frame = Frame(_times[_next++]);
            Decoded.Add(frame);
            return frame;
        }
    }
}

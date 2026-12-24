// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using static FrameFlow.Playback.Tests.ItemRuntimeRig;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// Pins what the item runtime tells a video sink about the position clock (#680): the sink hears
/// that it stands still from a pause until the resume, over a paused seek too, and a runtime
/// prepared ahead says nothing to a sink that is playing another item.
/// </summary>
public sealed class SessionTellsSinkOfClockTests
{
    [Fact]
    public async Task APauseAndAPlay_TellTheSink()
    {
        await using var sink = new ClockHearingSink();
        await using var rig = await ItemRuntimeRig.Create(videoSink: sink).PlayingAsync();
        Assert.Equal([true], sink.Heard);

        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);
        Assert.Equal([true, false], sink.Heard);

        await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
        Assert.Equal([true, false, true], sink.Heard);
    }

    [Fact]
    public async Task APausedSeek_LeavesTheSinkToldThatTheClockIsStopped()
    {
        await using var sink = new ClockHearingSink();
        await using var rig = await ItemRuntimeRig.Create(videoSink: sink).PlayingAsync();
        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);
        var paused = sink.Heard.Length;

        await rig.Session.SeekAsync(TimeSpan.FromSeconds(1)).AsTask().WaitAsync(Bound);
        Assert.All(sink.Heard[paused..], running => Assert.False(running));

        await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
        Assert.True(sink.Heard[^1]);
    }

    [Fact]
    public async Task ASeekWhilePlaying_NeverTellsTheSinkThatTheClockStopped()
    {
        await using var sink = new ClockHearingSink();
        await using var rig = await ItemRuntimeRig.Create(videoSink: sink).PlayingAsync();

        await rig.Session.SeekAsync(TimeSpan.FromSeconds(1)).AsTask().WaitAsync(Bound);

        Assert.DoesNotContain(false, sink.Heard);
    }

    [Fact]
    public async Task ARuntimePreparedAhead_TellsTheSinkNothing_UntilItIsAttached()
    {
        await using var sink = new ClockHearingSink();
        await using var rig = ItemRuntimeRig.Create(detached: true, videoSink: sink);
        await rig.OpenAsync(TimeSpan.FromSeconds(1));
        await rig.Session.WarmUpAsync().AsTask().WaitAsync(Bound);
        Assert.Empty(sink.Heard);

        await rig.Session.AttachAsync().AsTask().WaitAsync(Bound);
        await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
        Assert.True(sink.Heard[^1]);
    }

    /// <summary>Keeps what it is told about the clock. The rig's media presents nothing to it.</summary>
    private sealed class ClockHearingSink : IVideoSink, IPlaybackClockObserver
    {
        private readonly Lock _gate = new();
        private readonly List<bool> _heard = [];

        /// <summary>What it was told so far, in order.</summary>
        public bool[] Heard
        {
            get
            {
                lock (_gate)
                    return [.. _heard];
            }
        }

        public void OnPlaybackClock(bool running)
        {
            lock (_gate)
                _heard.Add(running);
        }

        public ValueTask PresentAsync(IVideoFrame frame, CancellationToken ct)
        {
            frame.Dispose();
            return ValueTask.CompletedTask;
        }

        public ValueTask OnFormatChangedAsync(VideoFormatInfo format, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback;

/// <summary>
/// The decoded frames a paused item keeps, so that a step to one of them needs no decode.
/// <see cref="PausedFrameWindow"/> decides which, and this holds a reference to each.
/// </summary>
/// <remarks>
/// <para>
/// <b>Frames in CPU memory only.</b> Their storage is an array, which no decoder waits for. A decoder's GPU
/// frame is one of the few surfaces it has, so a run that decodes those keeps none.
/// </para>
/// <para>
/// <b>Threading.</b> A run's video source offers and reads on the graph's thread. The session begins a walk
/// between runs, and drops the frames and reads the window at any time.
/// </para>
/// </remarks>
/// <param name="maxBytes">
/// The most pixel data to keep, in bytes. Zero keeps none. The pooled arrays that hold it can be longer.
/// </param>
// [[frame-cache-adr/D1]] [[frame-cache-adr/D4]] [[frame-cache-adr/D7]]
internal sealed class PausedFrameCache(long maxBytes)
{
    private readonly Lock _gate = new();
    private readonly List<CpuVideoFrame> _frames = [];
    private PausedFrameWindow _window = PausedFrameWindow.Empty;
    private bool _filling;

    /// <summary>What is kept now.</summary>
    public PausedFrameWindow Window
    {
        get
        {
            lock (_gate)
                return _window;
        }
    }

    /// <summary>Readies the next run, which has not started.</summary>
    /// <param name="fills">Whether it offers the frames it decodes.</param>
    /// <param name="fromSourceStart">Whether it decodes from the source's start.</param>
    public void BeginRun(bool fills, bool fromSourceStart)
    {
        lock (_gate)
        {
            _filling = fills && maxBytes > 0;
            if (_filling)
                _window = _window.BeginWalk(fromSourceStart);
        }
    }

    /// <summary>
    /// The run has decoded <paramref name="frame"/>, which stays the caller's: this takes a reference of its
    /// own if it keeps it.
    /// </summary>
    /// <param name="frame">The frame.</param>
    /// <param name="time">Its time, or null when the decoder knows none.</param>
    public void Offer(IVideoFrame frame, TimeSpan? time)
    {
        lock (_gate)
        {
            if (!_filling)
                return;
            if (frame is not CpuVideoFrame cpu)
            {
                LetGoOfAll();
                return;
            }

            (_window, var take) = _window.Offer(time, cpu.PixelBytes, maxBytes);
            LetGo(take.Evicted);
            if (take.Kept)
                _frames.Add((CpuVideoFrame)cpu.AddRef());
            _filling = !take.Stops;
        }
    }

    /// <summary>The input of the run has ended, at <paramref name="runEnd"/> or at the end of the source.</summary>
    public void End(TimeSpan? runEnd)
    {
        lock (_gate)
        {
            if (_filling)
                _window = _window.End(runEnd);
        }
    }

    /// <summary>
    /// The frame at <paramref name="index"/>, as a frame of <paramref name="timeline"/> that the caller owns, or
    /// null past the newest or once the frames have been dropped.
    /// </summary>
    // [[frame-cache-adr/D3]]
    public IVideoFrame? Read(int index, TimelineId timeline)
    {
        lock (_gate)
            return index < _frames.Count ? _frames[index].OnTimeline(timeline) : null;
    }

    /// <summary>Lets go of every frame, and takes in no more of the run under way.</summary>
    // [[frame-cache-adr/D5]]
    public void Drop()
    {
        lock (_gate)
            LetGoOfAll();
    }

    private void LetGoOfAll()
    {
        _filling = false;
        _window = PausedFrameWindow.Empty;
        LetGo(_frames.Count);
    }

    private void LetGo(int oldest)
    {
        for (var i = 0; i < oldest; i++)
            _frames[i].Dispose();
        _frames.RemoveRange(0, oldest);
    }
}

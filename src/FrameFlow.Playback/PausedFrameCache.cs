// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding;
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
/// <b>What is held.</b> A frame in CPU memory itself, since no decoder waits for its array. For a frame on the
/// GPU a copy, since the decoder has few surfaces. A run whose frames can be neither keeps none.
/// </para>
/// <para>
/// <b>Threading.</b> A run's video source offers and reads on the graph's thread. The session begins a walk
/// between runs, and drops the frames and reads the window at any time.
/// </para>
/// </remarks>
/// <param name="maxBytes">
/// The most pixel data to keep, in bytes. Zero keeps none. The pooled arrays that hold it can be longer.
/// </param>
/// <param name="copies">Makes the copies of GPU frames, and is this cache's alone.</param>
// [[frame-cache-adr/D1]] [[frame-cache-adr/D4]] [[frame-cache-adr/D7]]
internal sealed class PausedFrameCache(long maxBytes, IGpuFrameCopies copies)
{
    private readonly Lock _gate = new();
    private readonly List<IVideoFrame> _frames = [];
    private PausedFrameWindow _window = PausedFrameWindow.Empty;
    private bool _filling;

    /// <summary>
    /// What is kept now: nothing once the device that holds it is lost, so that the next request walks and finds
    /// the loss.
    /// </summary>
    // [[frame-cache-adr/D4]]
    public PausedFrameWindow Window
    {
        get
        {
            lock (_gate)
                return copies.DeviceLost ? PausedFrameWindow.Empty : _window;
        }
    }

    /// <summary>Readies the next run, which has not started.</summary>
    /// <param name="fills">Whether it offers the frames it decodes.</param>
    /// <param name="fromSourceStart">Whether it decodes from the source's start.</param>
    public void BeginRun(bool fills, bool fromSourceStart)
    {
        lock (_gate)
        {
            // Copies on a lost device answer nothing, and a run that does not fault would leave them held.
            if (copies.DeviceLost)
                LetGoOfAll();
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
            if (BytesOf(frame) is not { } bytes)
            {
                LetGoOfAll();
                return;
            }

            // What makes room goes first, so a copy takes a surface that it left.
            (_window, var take) = _window.Offer(time, bytes, maxBytes);
            LetGo(take.Evicted);
            _filling = !take.Stops;
            if (!take.Kept)
                return;

            if ((frame is GpuVideoFrame gpu ? copies.Copy(gpu) : frame.AddRef()) is { } own)
                _frames.Add(own);
            else
                LetGoOfAll();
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
        {
            return index >= _frames.Count ? null
                : _frames[index] is GpuVideoFrame gpu ? gpu.OnTimeline(timeline)
                : ((CpuVideoFrame)_frames[index]).OnTimeline(timeline);
        }
    }

    /// <summary>Lets go of every frame, and takes in no more of the run under way.</summary>
    // [[frame-cache-adr/D5]]
    public void Drop()
    {
        lock (_gate)
            LetGoOfAll();
    }

    // The pixel bytes of a frame that can be kept, or null for any other.
    private long? BytesOf(IVideoFrame frame) =>
        frame switch
        {
            CpuVideoFrame cpu => cpu.PixelBytes,
            GpuVideoFrame gpu when copies.Takes(gpu) => gpu.PixelBytes,
            _ => null,
        };

    private void LetGoOfAll()
    {
        _filling = false;
        _window = PausedFrameWindow.Empty;
        LetGo(_frames.Count);
        copies.Release();
    }

    private void LetGo(int oldest)
    {
        for (var i = 0; i < oldest; i++)
            _frames[i].Dispose();
        _frames.RemoveRange(0, oldest);
    }
}

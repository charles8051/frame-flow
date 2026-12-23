// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Media;

namespace FrameFlow.Decoding;

/// <summary>
/// Reads the time of a frame a <see cref="VideoDecoder"/> handed out, telling one that is not
/// known from zero.
/// </summary>
/// <remarks>
/// <see cref="IVideoFrame"/> has no way to say that a time is not known, and such a frame's
/// <see cref="IVideoFrame.Pts"/> is zero. Read this where the frame comes from the decoder: a frame
/// made from another one, such as a readback or a conversion, copies the zero and not the fact.
/// </remarks>
internal static class DecodedFrameTime
{
    /// <summary>
    /// <paramref name="frame"/>'s presentation time, or null when its stream gave none and FFmpeg
    /// could not estimate one.
    /// </summary>
    internal static TimeSpan? Of(IVideoFrame frame) =>
        frame is CpuVideoFrame { HasPts: false } or GpuVideoFrame { HasPts: false } ? null : frame.Pts;
}

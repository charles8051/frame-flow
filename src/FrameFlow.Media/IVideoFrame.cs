// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph;

namespace FrameFlow.Media;

/// <summary>
/// An opaque handle to a decoded video frame with metadata, ref counting,
/// and domain-specific accessors.
/// </summary>
/// <remarks>
/// <para>
/// Frames are ref-counted (ADR-0080). A new frame starts at ref count 1. Each
/// <see cref="AddRef"/> call increments the count and returns the same instance;
/// each <see cref="IDisposable.Dispose"/> call decrements it. When the count
/// reaches zero the frame releases its storage.
/// </para>
/// <para>
/// A frame is CPU-resident (<see cref="FrameMemoryDomain.Cpu"/>) unless a hardware decoder
/// yields it on the GPU, which it does when asked to (<c>YieldHardwareFrames</c>);
/// <see cref="MemoryDomain"/> says which. A GPU frame's <see cref="AsCpu"/> is
/// <see langword="null"/>.
/// </para>
/// <para>
/// <b>Graph binding.</b> <see cref="IVideoFrame"/> extends
/// <see cref="Graph.IFrame"/> and <see cref="IRefCounted"/>, so a video
/// chain is a <c>GraphChain&lt;IVideoFrame&gt;</c> and the frame itself is
/// the graph item (ADR-0080, decision 6). The runtime requires Width, Height, Timestamp, and IDisposable;
/// FrameFlow's domain-natural name for the timestamp is
/// <see cref="Pts"/>, so <see cref="IFrame.Timestamp"/> is
/// provided here as a default-interface alias for Pts. Existing
/// IVideoFrame implementations remain source-compatible.
/// </para>
/// </remarks>
public interface IVideoFrame : IFrame, IRefCounted
{
    // ── Metadata (always available, zero cost) ────────

    /// <summary>Presentation timestamp of this frame.</summary>
    TimeSpan Pts { get; }

    /// <summary>Display duration of this frame.</summary>
    TimeSpan Duration { get; }

    // Width and Height are inherited from FrameFlow.Graph.IFrame.

    /// <summary>Pixel format of the frame data.</summary>
    PixelFormat Format { get; }

    /// <summary>Memory domain where the frame data resides.</summary>
    FrameMemoryDomain MemoryDomain { get; }

    /// <summary>
    /// The shape of the frame's pixels. Square unless the source says otherwise: a frame of
    /// <see cref="IFrame.Width"/> pixels shows <see cref="SampleAspectRatio.Value"/> times as wide (#542).
    /// </summary>
    SampleAspectRatio SampleAspectRatio => SampleAspectRatio.Square;

    /// <summary>How far the frame turns clockwise to display upright (#542).</summary>
    VideoRotation Rotation => VideoRotation.None;

    /// <summary>
    /// The YUV sample range the frame carries (#388). Unspecified unless the producer signalled
    /// one; YUV consumers treat <see cref="ColorRange.Unspecified"/> as
    /// <see cref="ColorRange.Limited"/>.
    /// </summary>
    ColorRange ColorRange => ColorRange.Unspecified;

    /// <summary>
    /// The YCbCr matrix the frame carries (#388). <see cref="ColorMatrix.Auto"/> when unsignalled,
    /// in which case YUV consumers pick BT.709 at 720 rows or more and BT.601 below.
    /// </summary>
    ColorMatrix ColorMatrix => ColorMatrix.Auto;

    /// <summary>
    /// The substrate-level timestamp, aliased to <see cref="Pts"/>
    /// via a default interface implementation. Implementations that have
    /// a more precise distinction between presentation timestamp and
    /// substrate timestamp can override this.
    /// </summary>
    TimeSpan IFrame.Timestamp => Pts;

    // ── Ref counting ──────────────────────────────────

    /// <summary>
    /// Increments the reference count and returns the same frame for fluent usage.
    /// </summary>
    /// <returns>This frame instance.</returns>
    new IVideoFrame AddRef();

    /// <summary>The graph's view of <see cref="AddRef"/>: the same call, the same instance.</summary>
    IRefCounted IRefCounted.AddRef() => AddRef();

    // ── Domain access ─────────────────────────────────

    /// <summary>
    /// Returns a <see cref="CpuFrameData"/> view if the frame is CPU-resident;
    /// otherwise <see langword="null"/>.
    /// </summary>
    CpuFrameData? AsCpu() => null;

    /// <summary>
    /// Forces a CPU copy of the frame data. For CPU-resident frames this is
    /// zero-cost; for GPU-resident frames this performs a read-back.
    /// </summary>
    CpuFrameData ToCpu();
}

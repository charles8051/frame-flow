// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Video.Core;

namespace FrameFlow.Video;

/// <summary>
/// Port of the old <c>VideoPipelineExtensions</c> to the new
/// primitive-set substrate. Each operator is now a factory that
/// builds an <see cref="OperatorNode{TIn, TOut}"/> wrapping the
/// underlying <see cref="IVideoConverter"/> primitive; consumers
/// chain the nodes into a graph with
/// <see cref="GraphChainExtensions.Pipeline{T}(FrameFlow.Graph.Graph, SourceNode{T})"/>.
/// <see cref="FrameFlow.Graph.Graph.Connect{T}(FrameFlow.Graph.OutputPort{T}, FrameFlow.Graph.InputPort{T}, FrameFlow.Graph.EdgeOptions)"/>
/// remains available for an input the chain cannot reach.
/// </summary>
/// <remarks>
/// <para>
/// <b>Port-vs-pipeline shape difference.</b> The old surface returned
/// a <c>FramePipeline&lt;IVideoFrame&gt;</c> that callers chained:
/// <code>
/// var pipeline = source.AsPipeline()
///     .ConvertPixelFormat(PixelFormat.Bgra32)
///     .Resize(640, 480);
/// </code>
/// The new surface returns nodes, chained into a graph:
/// <code>
/// var graph = new Graph.Graph();
/// graph.Pipeline(source)
///     .Then(VideoOperators.ConvertPixelFormat("convert", PixelFormat.Bgra32))
///     .Then(VideoOperators.Resize("resize", 640, 480))
///     .To(sink);
/// </code>
/// Every edge is still a real port-to-port connection; the chain
/// names them in order instead of one call per edge. For a fan-out,
/// declare the second consumer with
/// <see cref="GraphChain{T}.Branch(EdgeOptions)"/>.
/// </para>
/// <para>
/// <b>Frame ownership.</b> Each operator returns a new frame, or
/// forwards its input by returning it. The substrate releases the
/// input after the operator returns; the output flows downstream and
/// is released by whatever holds it last (ADR-0080).
/// </para>
/// </remarks>
public static class VideoOperators
{
    /// <summary>
    /// Builds an operator node that converts each upstream frame to
    /// <paramref name="target"/> pixel format, keeping source
    /// dimensions.
    /// </summary>
    public static OperatorNode<IVideoFrame, IVideoFrame> ConvertPixelFormat(
        string id,
        PixelFormat target
    )
    {
        // Same lifetime story as original FrameFlow.Video: the converter
        // is captured by the node body closure and outlives the graph run
        // until GC reclaims the closure. SwsContextHandle is a SafeHandle
        // so native cleanup is guaranteed by the finalizer.
#pragma warning disable CA2000
        var converter = VideoConverter.Create(targetFormat: target);
#pragma warning restore CA2000
        return BuildConverterNode(id, converter);
    }

    /// <summary>
    /// Builds an operator node that resizes each upstream frame to
    /// <paramref name="width"/> × <paramref name="height"/>, keeping
    /// source pixel format.
    /// </summary>
    public static OperatorNode<IVideoFrame, IVideoFrame> Resize(
        string id,
        int width,
        int height
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
#pragma warning disable CA2000
        var converter = VideoConverter.Create(targetWidth: width, targetHeight: height);
#pragma warning restore CA2000
        return BuildConverterNode(id, converter);
    }

    /// <summary>
    /// Builds an operator node that resizes AND converts in a single
    /// swscale pass.
    /// </summary>
    public static OperatorNode<IVideoFrame, IVideoFrame> ResizeAndConvert(
        string id,
        int width,
        int height,
        PixelFormat targetFormat
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
#pragma warning disable CA2000
        var converter = VideoConverter.Create(
            targetWidth: width,
            targetHeight: height,
            targetFormat: targetFormat
        );
#pragma warning restore CA2000
        return BuildConverterNode(id, converter);
    }

    /// <summary>
    /// Builds an operator node that brings a hardware-resident frame back to CPU memory, and
    /// passes a frame that is already there straight through.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the readback every other operator in this class needs and none of them can do.
    /// <see cref="ConvertPixelFormat"/>, <see cref="Resize"/> and <see cref="ResizeAndConvert"/>
    /// all route through <c>SwScaleVideoConverter.Process</c>, which calls <c>ToCpu()</c> on the
    /// incoming frame; on a GPU frame that throws. Put this ahead of them and a decoder yielding
    /// hardware frames can reach a CPU operator:
    /// <code>
    /// graph.Pipeline(source)
    ///     .Then(VideoOperators.ToCpu("readback"))
    ///     .Then(VideoOperators.Resize("resize", 640, 480))
    ///     .To(sink);
    /// </code>
    /// </para>
    /// <para>
    /// <b>The pass-through is the point of putting it in a chain.</b> A graph does not know
    /// whether the decoder bound a hwaccel backend, and the answer can differ per run and per
    /// machine. A chain with this in it is correct either way: on a software decode every frame
    /// is already <see cref="FrameMemoryDomain.Cpu"/> and is forwarded untouched, at the cost of
    /// one enum comparison.
    /// </para>
    /// <para>
    /// <b>Cost when it does read back.</b> One <c>av_hwframe_transfer_data</c> across PCIe, then
    /// one <c>sws_scale</c> to tightly-packed <see cref="PixelFormat.Bgra32"/>. The output format
    /// is Bgra32 regardless of what the frame was on the GPU, which is what
    /// <see cref="FrameFlow.Decoding.GpuVideoFrame.ReadbackToCpuBgra32"/> produces; a chain that
    /// wants something else converts after this, not instead of it.
    /// </para>
    /// <para>
    /// <b>Ownership.</b> A readback allocates a new frame, which goes downstream, and the
    /// substrate releases the input's GPU frame when the body returns, so its decode slice is free
    /// before the next node runs. A CPU frame is forwarded by returning it: the substrate sees the
    /// same object and moves its reference downstream (ADR-0080, decision 3).
    /// </para>
    /// </remarks>
    /// <param name="id">Node id, unique within the graph.</param>
    /// <exception cref="NotSupportedException">
    /// Raised at run time for a <see cref="FrameMemoryDomain.Gpu"/> frame that is not a
    /// <see cref="FrameFlow.Decoding.GpuVideoFrame"/>. The readback is
    /// <c>av_hwframe_transfer_data</c> on an <c>AVFrame</c>, so it has nothing to say about a
    /// GPU frame from some other stack (#232).
    /// </exception>
    public static OperatorNode<IVideoFrame, IVideoFrame> ToCpu(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        return new OperatorNode<IVideoFrame, IVideoFrame>(
            id,
            (input, ct) =>
            {
                // Already on the CPU: forward the input itself.
                if (input.MemoryDomain == FrameMemoryDomain.Cpu)
                    return ValueTask.FromResult<IVideoFrame?>(input);

                if (input is not GpuVideoFrame gpu)
                {
                    throw new NotSupportedException(
                        $"ToCpu('{id}') received a GPU frame of type {input.GetType().Name}, which "
                            + "is not a GpuVideoFrame. The readback is av_hwframe_transfer_data on "
                            + "an AVFrame and has no path for another GPU stack."
                    );
                }

                return ValueTask.FromResult<IVideoFrame?>(
                    gpu.ReadbackToCpuBgra32()
                );
            },
            // A CPU frame is forwarded as itself, so this is not a storage boundary for it.
            holding: FrameHolding.InFlight,
            // Takes either domain and hands on CPU frames (#435).
            domains: FrameDomainRule.ToCpu
        );
    }

    /// <summary>
    /// Builds an operator node that uploads each CPU frame to <paramref name="device"/>, and passes
    /// a frame already on that device straight through (#293). The CPU half of a path whose GPU
    /// consumer takes a decoder's frames: a camera feeding a D3D12 inference stage, say.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A CPU frame is converted to NV12 and copied into a surface of a pool the node keeps on the
    /// device, so what comes out is a <see cref="GpuVideoFrame"/> in the shape a decoder on that
    /// device produces: <see cref="GpuVideoFrame.TryGetD3D11Texture"/>,
    /// <see cref="GpuVideoFrame.TryGetD3D12Texture"/> and the presenters read it as they read a
    /// decoded frame. The pool grows by a surface for each uploaded frame still held downstream.
    /// </para>
    /// <para>
    /// The conversion is BT.601 studio range, as <c>ImageToTensorOptions</c> assumes by default,
    /// and the uploaded frame is tagged so: <see cref="ToCpu"/> reads it back with BT.601 (#796).
    /// The presenters assume BT.709 (#388).
    /// </para>
    /// <para>
    /// The caller owns <paramref name="device"/> and disposes it after the graph; uploaded frames
    /// keep what they need of it alive until they are released.
    /// </para>
    /// </remarks>
    /// <param name="id">Node id, unique within the graph.</param>
    /// <param name="device">The device to upload to.</param>
    /// <exception cref="NotSupportedException">
    /// Raised at run time for a GPU frame on another device, which would need a readback first
    /// (<see cref="ToCpu"/>), for a CPU pixel format with no conversion to NV12, and for a device
    /// whose pools cannot hold NV12.
    /// </exception>
    public static OperatorNode<IVideoFrame, IVideoFrame> ToGpu(string id, HardwareDevice device)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(device);

        var upload = new GpuFrameUpload(device);
        return new OperatorNode<IVideoFrame, IVideoFrame>(
            id,
            (input, ct) =>
            {
                if (input.MemoryDomain == FrameMemoryDomain.Cpu)
                    return ValueTask.FromResult<IVideoFrame?>(upload.Upload(input));

                // Already on the device: forward the input itself.
                if (input is GpuVideoFrame gpu && gpu.HwDeviceContext == device.ContextPointer)
                    return ValueTask.FromResult<IVideoFrame?>(input);

                throw new NotSupportedException(
                    $"ToGpu('{id}') received a GPU frame that is not on its {device.Backend} device. "
                        + "Moving it between devices needs a readback: put ToCpu before this node."
                );
            },
            // A frame already on the device is forwarded as itself, so this is not a storage
            // boundary for it.
            holding: FrameHolding.InFlight,
            // Takes CPU frames and the device's own domain, and hands on frames in the device's
            // domain (#293, #566). A GPU frame from another backend has no way in, so a path that
            // would hand it one downloads it first; one on another device of the same backend is
            // still refused at run time.
            domains: FrameDomainRule.Accepting(
                FrameMemoryDomains.Cpu | HardwareFrameDomains.Of(device.Backend),
                emits: HardwareFrameDomains.Of(device.Backend))
        );
    }

    /// <summary>
    /// Constructs the node body around an <see cref="IVideoConverter"/>.
    /// The converter is captured by the operator closure and lives
    /// for the lifetime of the graph run; the <c>SafeHandle</c>-wrapped
    /// native context inside is finalized by GC after the run.
    /// </summary>
    private static OperatorNode<IVideoFrame, IVideoFrame> BuildConverterNode(
        string id,
        IVideoConverter converter
    )
    {
        return new OperatorNode<IVideoFrame, IVideoFrame>(
            id,
            (input, ct) =>
            {
                var output = converter.Process(input);
                // VideoConverter.Process returns a fresh frame the
                // caller owns one ref on. Wrap and forward.
                return ValueTask.FromResult<IVideoFrame?>(output);
            },
            // Every output is a new frame, even at the input's size and format.
            holding: FrameHolding.Boundary,
            // sws_scale reads the input's pixels on the CPU (#435).
            domains: FrameDomainRule.CpuOnly
        );
    }

    /// <summary>
    /// Builds an operator node that crops each packed 32-bit CPU frame (<see cref="PixelFormat.Bgra32"/>
    /// or <see cref="PixelFormat.Rgba32"/>) to the specified rectangle.
    /// </summary>
    public static OperatorNode<IVideoFrame, IVideoFrame> Crop(
        string id,
        int x,
        int y,
        int width,
        int height
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        return new OperatorNode<IVideoFrame, IVideoFrame>(
            id,
            (input, ct) =>
            {
                var src = RequirePacked32Cpu(input, id);
                VideoGeometryCore.ValidateCrop(input.Width, input.Height, x, y, width, height);
                var output = CpuVideoFrame.Create(
                    input.Format,
                    width,
                    height,
                    input.Pts,
                    input.Duration,
                    input.Timeline,
                    (Src: src, X: x, Y: y),
                    static (planes, s) =>
                        VideoGeometryCore.CropPacked32(
                            s.Src.PlaneY.Span,
                            s.Src.StrideY,
                            planes.Y,
                            planes.StrideY,
                            s.X,
                            s.Y,
                            planes.Width,
                            planes.Height
                        ),
                    sampleAspectRatio: input.SampleAspectRatio,
                    rotation: input.Rotation,
                    colorRange: input.ColorRange,
                    colorMatrix: input.ColorMatrix
                );
                return ValueTask.FromResult<IVideoFrame?>(output);
            },
            holding: FrameHolding.Boundary,
            domains: FrameDomainRule.CpuOnly
        );
    }

    /// <summary>
    /// Builds an operator node that rotates each packed 32-bit CPU frame orthogonally clockwise.
    /// </summary>
    public static OperatorNode<IVideoFrame, IVideoFrame> Rotate(
        string id,
        VideoRotation rotation
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!Enum.IsDefined(rotation))
        {
            throw new ArgumentOutOfRangeException(
                nameof(rotation),
                rotation,
                "Undefined VideoRotation value."
            );
        }

        return new OperatorNode<IVideoFrame, IVideoFrame>(
            id,
            (input, ct) =>
            {
                var src = RequirePacked32Cpu(input, id);
                var (dstWidth, dstHeight) = VideoGeometryCore.RotateDimensions(
                    input.Width,
                    input.Height,
                    rotation
                );
                var output = CpuVideoFrame.Create(
                    input.Format,
                    dstWidth,
                    dstHeight,
                    input.Pts,
                    input.Duration,
                    input.Timeline,
                    (Src: src, SrcW: input.Width, SrcH: input.Height, Rotation: rotation),
                    static (planes, s) =>
                        VideoGeometryCore.RotatePacked32(
                            s.Src.PlaneY.Span,
                            s.SrcW,
                            s.SrcH,
                            s.Src.StrideY,
                            planes.Y,
                            planes.StrideY,
                            s.Rotation
                        ),
                    sampleAspectRatio: VideoGeometryCore.RotateSampleAspectRatio(
                        input.SampleAspectRatio,
                        rotation
                    ),
                    rotation: input.Rotation,
                    colorRange: input.ColorRange,
                    colorMatrix: input.ColorMatrix
                );
                return ValueTask.FromResult<IVideoFrame?>(output);
            },
            holding: FrameHolding.Boundary,
            domains: FrameDomainRule.CpuOnly
        );
    }

    /// <summary>
    /// Builds an operator node that mirrors each packed 32-bit CPU frame horizontally, vertically, or both.
    /// </summary>
    public static OperatorNode<IVideoFrame, IVideoFrame> Flip(string id, VideoFlip flip)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if ((flip & ~VideoFlip.Both) != 0)
            throw new ArgumentOutOfRangeException(nameof(flip), flip, "Undefined VideoFlip flags.");

        return new OperatorNode<IVideoFrame, IVideoFrame>(
            id,
            (input, ct) =>
            {
                var src = RequirePacked32Cpu(input, id);
                var output = CpuVideoFrame.Create(
                    input.Format,
                    input.Width,
                    input.Height,
                    input.Pts,
                    input.Duration,
                    input.Timeline,
                    (Src: src, Flip: flip),
                    static (planes, s) =>
                        VideoGeometryCore.FlipPacked32(
                            s.Src.PlaneY.Span,
                            planes.Width,
                            planes.Height,
                            s.Src.StrideY,
                            planes.Y,
                            planes.StrideY,
                            s.Flip
                        ),
                    sampleAspectRatio: input.SampleAspectRatio,
                    rotation: input.Rotation,
                    colorRange: input.ColorRange,
                    colorMatrix: input.ColorMatrix
                );
                return ValueTask.FromResult<IVideoFrame?>(output);
            },
            holding: FrameHolding.Boundary,
            domains: FrameDomainRule.CpuOnly
        );
    }

    /// <summary>
    /// Builds an operator node that pads each packed 32-bit CPU frame to <paramref name="width"/>
    /// × <paramref name="height"/> using <paramref name="fill"/> (defaults to opaque black).
    /// </summary>
    public static OperatorNode<IVideoFrame, IVideoFrame> Pad(
        string id,
        int width,
        int height,
        FrameColor? fill = null,
        int? offsetX = null,
        int? offsetY = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (offsetX is { } ox)
            ArgumentOutOfRangeException.ThrowIfNegative(ox, nameof(offsetX));
        if (offsetY is { } oy)
            ArgumentOutOfRangeException.ThrowIfNegative(oy, nameof(offsetY));

        var resolvedFill = fill ?? FrameColor.Black;
        return new OperatorNode<IVideoFrame, IVideoFrame>(
            id,
            (input, ct) =>
            {
                var src = RequirePacked32Cpu(input, id);
                var (x, y) = VideoGeometryCore.ComputePadOffsets(
                    input.Width,
                    input.Height,
                    width,
                    height,
                    offsetX,
                    offsetY
                );
                var packed = VideoGeometryCore.PackColor(resolvedFill, input.Format);
                var output = CpuVideoFrame.Create(
                    input.Format,
                    width,
                    height,
                    input.Pts,
                    input.Duration,
                    input.Timeline,
                    (Src: src, SrcW: input.Width, SrcH: input.Height, X: x, Y: y, Color: packed),
                    static (planes, s) =>
                        VideoGeometryCore.PadPacked32(
                            s.Src.PlaneY.Span,
                            s.SrcW,
                            s.SrcH,
                            s.Src.StrideY,
                            planes.Y,
                            planes.Width,
                            planes.Height,
                            planes.StrideY,
                            s.X,
                            s.Y,
                            s.Color
                        ),
                    sampleAspectRatio: input.SampleAspectRatio,
                    rotation: input.Rotation,
                    colorRange: input.ColorRange,
                    colorMatrix: input.ColorMatrix
                );
                return ValueTask.FromResult<IVideoFrame?>(output);
            },
            holding: FrameHolding.Boundary,
            domains: FrameDomainRule.CpuOnly
        );
    }

    /// <summary>
    /// Builds an operator node that decimates frame cadence to at most <paramref name="maxFps"/>
    /// frames per second, forwarding kept frames in place across both CPU and GPU domains.
    /// </summary>
    public static OperatorNode<IVideoFrame, IVideoFrame> SampleFps(string id, double maxFps)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var initial = FrameRateSampler.FromMaxFps(maxFps);
        var state = initial;

        return new OperatorNode<IVideoFrame, IVideoFrame>(
            id,
            (input, ct) =>
            {
                (state, var emit) = state.Step(input.Timeline, input.Pts);
                return ValueTask.FromResult<IVideoFrame?>(emit ? input : null);
            },
            holding: FrameHolding.InFlight,
            domains: FrameDomainRule.Any,
            cleanup: () =>
            {
                state = initial.Reset();
                return ValueTask.CompletedTask;
            }
        );
    }

    private static CpuFrameData RequirePacked32Cpu(IVideoFrame input, string id)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!VideoGeometryCore.IsSupportedPacked32(input.Format))
        {
            throw new NotSupportedException(
                $"VideoOperators node '{id}' supports packed 32-bit formats (Bgra32, Rgba32), got {input.Format}. "
                    + "Insert VideoOperators.ConvertPixelFormat(id, PixelFormat.Bgra32) before this node."
            );
        }

        return input.ToCpu();
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using System.Runtime.CompilerServices;
using FFmpeg.AutoGen.Abstractions;

namespace FrameFlow.Native.Interop;

/// <summary>
/// Provides safe, documented read access to fields of a native <c>AVFrame</c> struct
/// via its pointer.
/// </summary>
/// <remarks>
/// <para>
/// Uses <see cref="System.Runtime.CompilerServices.Unsafe.AsRef{T}(void*)"/> to overlay the <c>FFmpeg.AutoGen.Abstractions.AVFrame</c>
/// struct definition onto the raw pointer. Field positions are guaranteed correct for FFmpeg 9.0
/// by the AutoGen binding generator, which derives them from the FFmpeg 9.0 C headers.
/// </para>
/// <para>
/// Key field positions in the AutoGen binding (FFmpeg 9.0):
/// <code>
///   data[8]           — offset 0   (8 × 8-byte plane pointers)
///   linesize[8]       — offset 64  (8 × 4-byte strides)
///   extended_data**   — offset 96
///   width             — offset 104
///   height            — offset 108
///   nb_samples        — offset 112
///   format            — offset 116
///   pts (int64)       — offset 136
///   time_base         — offset 152
///   sample_rate       — offset 180
///   best_effort_timestamp (int64) — offset 304
///   ch_layout         — offset 384 (AVChannelLayout: order=+0, nb_channels=+4)
///   duration (int64)  — offset 408
/// </code>
/// </para>
/// <para>
/// This type does not own the native pointer; it is a temporary view used only within
/// the decoder's decode cycle. The caller is responsible for keeping the backing
/// <see cref="FrameHandle"/> alive for the duration of any access.
/// </para>
/// </remarks>
internal readonly unsafe ref struct AvFrameAccessor
{
    private readonly byte* _ptr;

    /// <summary>
    /// Initializes the accessor over the given <c>AVFrame*</c>.
    /// </summary>
    /// <param name="framePtr">Non-null pointer to a live <c>AVFrame</c>.</param>
    internal AvFrameAccessor(nint framePtr)
    {
        _ptr = (byte*)framePtr;
    }

    /// <summary>Width of the frame in pixels.</summary>
    internal int Width
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return f.width;
        }
    }

    /// <summary>Height of the frame in pixels.</summary>
    internal int Height
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return f.height;
        }
    }

    /// <summary>
    /// The frame's sample aspect ratio, as numerator and denominator. Either is zero when the
    /// decoder does not know it (#542).
    /// </summary>
    internal (int Num, int Den) SampleAspectRatio
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return (f.sample_aspect_ratio.num, f.sample_aspect_ratio.den);
        }
    }

    /// <summary>
    /// Pixel/sample format as an FFmpeg integer.
    /// For video: <c>AVPixelFormat</c>. For audio: <c>AVSampleFormat</c>.
    /// </summary>
    internal int Format
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return f.format;
        }
    }

    /// <summary>The frame's <c>AVColorRange</c> as an integer: 1 limited (MPEG), 2 full (JPEG), 0 unspecified.</summary>
    internal int ColorRange
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return (int)f.color_range;
        }
    }

    /// <summary>The frame's <c>AVColorSpace</c> as an integer: the YUV matrix it signals, 2 unspecified.</summary>
    internal int ColorSpace
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return (int)f.colorspace;
        }
    }

    /// <summary>
    /// Presentation timestamp in the stream's time base.
    /// Returns <see cref="FFAvUtil.AvNoPtsValue"/> if no PTS is available.
    /// </summary>
    internal long Pts
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return f.pts;
        }
    }

    /// <summary>
    /// FFmpeg's best estimate of the presentation timestamp, in the stream's time base. For a
    /// frame with no PTS it is the decode timestamp of the packet it came from.
    /// Returns <see cref="FFAvUtil.AvNoPtsValue"/> if the packet had none either.
    /// </summary>
    internal long BestEffortTimestamp
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return f.best_effort_timestamp;
        }
    }

    /// <summary>
    /// The frame's display duration in the stream's time base, or 0 when the
    /// decoder could not determine one. FFmpeg carries this over from the packet
    /// that produced the frame, so it survives reordering.
    /// </summary>
    internal long Duration
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return f.duration;
        }
    }

    /// <summary>Number of audio samples per channel in this frame.</summary>
    internal int NbSamples
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return f.nb_samples;
        }
    }

    /// <summary>Audio sample rate in Hz.</summary>
    internal int SampleRate
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return f.sample_rate;
        }
    }

    /// <summary>Number of audio channels.</summary>
    internal int NbChannels
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return f.ch_layout.nb_channels;
        }
    }

    /// <summary>
    /// Numerator of the frame's time base (<c>AVRational.num</c>).
    /// </summary>
    internal int TimeBaseNum
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return f.time_base.num;
        }
    }

    /// <summary>
    /// Denominator of the frame's time base (<c>AVRational.den</c>).
    /// </summary>
    internal int TimeBaseDen
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return f.time_base.den;
        }
    }

    /// <summary>
    /// Returns the data pointer for the plane at <paramref name="planeIndex"/>.
    /// Valid plane indices are 0–7 (AV_NUM_DATA_POINTERS).
    /// For packed formats such as BGRA, plane 0 holds all pixel data.
    /// </summary>
    internal byte* GetDataPointer(int planeIndex)
    {
        ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
        // data is a fixed-size array of 8 byte* — use unsafe fixed access via the struct ref.
        // The byte_ptr8 type in AutoGen is a blittable fixed-buffer equivalent.
        fixed (AVFrame* fp = &f)
        {
            // data[planeIndex] — each element is a byte* (8 bytes on x64).
            return ((byte**)&fp->data)[planeIndex];
        }
    }

    /// <summary>
    /// Returns the stride (bytes per row) for the plane at <paramref name="planeIndex"/>.
    /// </summary>
    internal int GetLineSize(int planeIndex)
    {
        ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
        fixed (AVFrame* fp = &f)
        {
            // linesize is a fixed-size array of 8 ints following the data pointers.
            return ((int*)&fp->linesize)[planeIndex];
        }
    }

    /// <summary>
    /// For a D3D12VA hardware frame, the <c>AVD3D12VAFrame</c> that <c>data[0]</c> points to:
    /// the texture, its subresource, and the fence with the value it reaches once the frame is
    /// written. Null when the frame has no plane 0. The caller has checked the frame is D3D12VA;
    /// for any other backend <c>data[0]</c> is something else.
    /// </summary>
    internal AVD3D12VAFrame* GetD3D12Frame() => (AVD3D12VAFrame*)GetDataPointer(0);

    /// <summary>
    /// For a D3D11VA hardware frame, walks <c>hw_frames_ctx → device_ctx → hwctx
    /// (AVD3D11VADeviceContext) → device</c> and returns the underlying
    /// <c>ID3D11Device*</c> as a raw pointer. This is the decode device the frame's
    /// texture lives on — a <b>stable per-decoder identity</b>: every frame from one
    /// decoder reports the same pointer, and a new decoder (e.g. a player swap onto a
    /// warm sink) reports a different one. A zero-copy presenter uses it to detect that
    /// its color-converter is pinned to a now-disposed decode device and rebuild
    /// (ADR-0064). Returns <see cref="nint.Zero"/> if any link in the chain is null
    /// (not a hardware frame, or not D3D11VA).
    /// </summary>
    internal nint GetD3D11DevicePointer()
    {
        ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
        var framesCtxRef = f.hw_frames_ctx;
        if (framesCtxRef is null)
            return nint.Zero;

        var framesCtx = (AVHWFramesContext*)framesCtxRef->data;
        if (framesCtx is null)
            return nint.Zero;

        var deviceCtx = framesCtx->device_ctx;
        if (deviceCtx is null)
            return nint.Zero;

        var d3d11 = (AVD3D11VADeviceContext*)deviceCtx->hwctx;
        if (d3d11 is null)
            return nint.Zero;

        return (nint)d3d11->device;
    }

    /// <summary>
    /// For a CUDA hardware frame, walks <c>hw_frames_ctx → device_ctx → hwctx</c> to the device's
    /// <c>AVCUDADeviceContext</c>. Null when any link is missing. The caller checks that the
    /// frame is a CUDA frame: the walk reads whatever <c>hwctx</c> holds.
    /// </summary>
    internal AVCUDADeviceContext* GetCudaDeviceContext()
    {
        ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
        var framesCtxRef = f.hw_frames_ctx;
        if (framesCtxRef is null)
            return null;

        var framesCtx = (AVHWFramesContext*)framesCtxRef->data;
        if (framesCtx is null || framesCtx->device_ctx is null)
            return null;

        return (AVCUDADeviceContext*)framesCtx->device_ctx->hwctx;
    }

    /// <summary>
    /// The address of the <c>AVHWDeviceContext</c> this hardware frame's pool was made on:
    /// <c>hw_frames_ctx → device_ctx</c>. Decoders that borrowed one <c>HardwareDevice</c> all
    /// report its context. Zero for a software frame.
    /// </summary>
    internal nint GetHwDeviceContextPointer()
    {
        ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
        var framesCtxRef = f.hw_frames_ctx;
        if (framesCtxRef is null)
            return nint.Zero;
        var framesCtx = (AVHWFramesContext*)framesCtxRef->data;
        return framesCtx is null ? nint.Zero : (nint)framesCtx->device_ctx;
    }

    /// <summary>
    /// The address of this hardware frame's <c>AVHWFramesContext</c>, which identifies its pool:
    /// every frame from one pool reports the same value, and a renegotiated pool a different
    /// one. Zero for a software frame.
    /// </summary>
    internal nint GetHwFramesContextPointer()
    {
        ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
        var framesCtxRef = f.hw_frames_ctx;
        return framesCtxRef is null ? nint.Zero : (nint)framesCtxRef->data;
    }

    /// <summary>
    /// The number of surfaces in this hardware frame's pool:
    /// <c>hw_frames_ctx → AVHWFramesContext.initial_pool_size</c>. Zero when the frame has no
    /// frames context (a software frame). Read from the live field rather than re-derived, so
    /// it includes <c>extra_hw_frames</c> and the per-thread surfaces FFmpeg adds.
    /// </summary>
    internal int GetHwFramesPoolSize()
    {
        ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
        var framesCtxRef = f.hw_frames_ctx;
        if (framesCtxRef is null)
            return 0;

        var framesCtx = (AVHWFramesContext*)framesCtxRef->data;
        return framesCtx is null ? 0 : framesCtx->initial_pool_size;
    }

    /// <summary>
    /// The <c>AVPixelFormat</c> of the samples in this hardware frame's surfaces:
    /// <c>hw_frames_ctx → AVHWFramesContext.sw_format</c>, such as NV12 for an 8-bit stream and
    /// P010 for a 10-bit one. -1 (<c>AV_PIX_FMT_NONE</c>) for a software frame.
    /// </summary>
    internal int GetHwFramesSoftwareFormat()
    {
        ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
        var framesCtxRef = f.hw_frames_ctx;
        if (framesCtxRef is null)
            return (int)AVPixelFormat.AV_PIX_FMT_NONE;

        var framesCtx = (AVHWFramesContext*)framesCtxRef->data;
        return framesCtx is null ? (int)AVPixelFormat.AV_PIX_FMT_NONE : (int)framesCtx->sw_format;
    }

    /// <summary>
    /// Returns the <c>extended_data</c> pointer for use with <c>swr_convert</c>.
    /// For planar audio, each element of the pointed array is a pointer to a channel plane.
    /// For packed formats, <c>extended_data[0]</c> equals <c>data[0]</c>.
    /// </summary>
    internal nint ExtendedData
    {
        get
        {
            ref AVFrame f = ref Unsafe.AsRef<AVFrame>((void*)_ptr);
            return (nint)f.extended_data;
        }
    }

    /// <summary>
    /// When the frame is shown, from its PTS or, when it has none, from
    /// <see cref="BestEffortTimestamp"/>. Null when it has neither, or if the time base
    /// denominator is zero.
    /// </summary>
    /// <remarks>
    /// The estimate is read only for a frame with no PTS. FFmpeg can prefer the decode timestamp
    /// over a PTS it takes to be faulty, and a stream that has timestamps is played by them.
    /// </remarks>
    /// <param name="streamTimeBaseNum">Numerator of the stream's time base (e.g. 1).</param>
    /// <param name="streamTimeBaseDen">Denominator of the stream's time base (e.g. 90000).</param>
    internal TimeSpan? ComputePresentationTime(int streamTimeBaseNum, int streamTimeBaseDen)
    {
        // A time that is not known is not zero. [[frame-step-adr/D3]]
        long pts = Pts;
        if (pts == FFAvUtil.AvNoPtsValue)
            pts = BestEffortTimestamp;

        if (pts == FFAvUtil.AvNoPtsValue || streamTimeBaseDen == 0)
            return null;

        long microseconds = pts * (long)streamTimeBaseNum * FFAvUtil.AvTimeBase / streamTimeBaseDen;
        return TimeSpan.FromMicroseconds(microseconds);
    }

    /// <summary>
    /// Converts the frame's display duration to a <see cref="TimeSpan"/> using the stream
    /// time base. Returns <see cref="TimeSpan.Zero"/> when the decoder reported no duration
    /// or the time base denominator is zero, which is what every frame carried before
    /// this was read at all.
    /// </summary>
    /// <param name="streamTimeBaseNum">Numerator of the stream's time base (e.g. 1).</param>
    /// <param name="streamTimeBaseDen">Denominator of the stream's time base (e.g. 90000).</param>
    internal TimeSpan ComputeDuration(int streamTimeBaseNum, int streamTimeBaseDen)
    {
        long duration = Duration;

        if (duration <= 0 || streamTimeBaseDen == 0)
            return TimeSpan.Zero;

        long microseconds = duration * (long)streamTimeBaseNum * FFAvUtil.AvTimeBase / streamTimeBaseDen;
        return TimeSpan.FromMicroseconds(microseconds);
    }
}

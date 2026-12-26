// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;
using FrameFlow.Media;

namespace FrameFlow.Player;

/// <summary>
/// Result batch returned by <c>FrameFlowPass.ExtractThumbnailsAsync</c>, aligned with the
/// caller's <see cref="RequestedTimestamps"/> order. Entries past end-of-stream (or from a source
/// without a video stream) are <see langword="null"/>.
/// </summary>
/// <remarks>
/// Disposing this batch releases every non-null frame it holds. Call
/// <see cref="CpuVideoFrame.AddRef"/> on any frame that must outlive the batch (ADR-0080).
/// </remarks>
public sealed class ExtractedFrames : IDisposable
{
    private readonly CpuVideoFrame?[] _ownedFrames;
    private int _disposed;

    internal ExtractedFrames(
        CpuVideoFrame?[] frames,
        TimeSpan[] requestedTimestamps
    )
    {
        _ownedFrames = frames;
        Frames = ImmutableArray.Create(frames);
        RequestedTimestamps = ImmutableArray.Create(requestedTimestamps);
    }

    /// <summary>Extracted frames in caller request order (<see langword="null"/> where unavailable).</summary>
    public IReadOnlyList<CpuVideoFrame?> Frames { get; }

    /// <summary>Copy of the timestamps requested by the caller.</summary>
    public IReadOnlyList<TimeSpan> RequestedTimestamps { get; }

    /// <summary>Number of requested entries in this batch.</summary>
    public int Count => _ownedFrames.Length;

    /// <summary>Gets the extracted frame at <paramref name="index"/>, or <see langword="null"/> if unavailable.</summary>
    public CpuVideoFrame? this[int index] => _ownedFrames[index];

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        for (var i = 0; i < _ownedFrames.Length; i++)
            _ownedFrames[i]?.Dispose();
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.CompilerServices;

// The native bootstrappers reach BundleExtractionHelper, RuntimeIdentifierHelper, and
// HomebrewLayout. ADR-0019 forbids FrameFlow.Sdl referencing FrameFlow.Native, so the
// helpers both need live here.
[assembly: InternalsVisibleTo("FrameFlow.Sdl")]
[assembly: InternalsVisibleTo("FrameFlow.Native")]

// AsyncManualResetEvent and AsyncAutoResetEvent. Generic concurrency plumbing rather than
// media API, so they stay internal and are shared this way instead of being published.
[assembly: InternalsVisibleTo("FrameFlow.Playback")]
[assembly: InternalsVisibleTo("FrameFlow.Audio.OpenAL")]

// FrameCopyMetrics.Record: the copy and conversion sites live in these assemblies, and only the
// library records (#435).
[assembly: InternalsVisibleTo("FrameFlow.Decoding")]
[assembly: InternalsVisibleTo("FrameFlow.Video")]
[assembly: InternalsVisibleTo("FrameFlow.Encoding")]
[assembly: InternalsVisibleTo("FrameFlow.Avalonia")]
[assembly: InternalsVisibleTo("FrameFlow.Avalonia.Windows")]

// WorkScope and DisposeOnce (ADR-0086): every owner of work in flight disposes the same way, and
// the player is one. The assemblies above that own work take them through the grants already made.
[assembly: InternalsVisibleTo("FrameFlow.Player")]

[assembly: InternalsVisibleTo("FrameFlow.Media.Tests")]

// IPlaybackClockObserver: the session's tests check what it tells a sink (#680), and
// create frames whose time is not known, as the decoder does, for the video source of a still run.
[assembly: InternalsVisibleTo("FrameFlow.Playback.Tests")]
[assembly: InternalsVisibleTo("FrameFlow.Avalonia.Tests")]

// The decoder's and the presenters' tests check the matrix each converts with (#841).
[assembly: InternalsVisibleTo("FrameFlow.Decoding.Tests")]
[assembly: InternalsVisibleTo("FrameFlow.Avalonia.Windows.Tests")]

// Inference, encoding, and video conversion share YcbcrMatrices, YuvConversion (#388), and DeviceLoss (#840).
[assembly: InternalsVisibleTo("FrameFlow.Inference.Abstractions")]
[assembly: InternalsVisibleTo("FrameFlow.Inference.D3D12")]
[assembly: InternalsVisibleTo("FrameFlow.Inference.Abstractions.Tests")]
[assembly: InternalsVisibleTo("FrameFlow.Inference.D3D12.Tests")]
[assembly: InternalsVisibleTo("FrameFlow.Encoding.Tests")]
[assembly: InternalsVisibleTo("FrameFlow.Video.Tests")]

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback;

/// <summary>
/// The runtime a <see cref="PlaylistSession"/> plays one item on. <see cref="SubstrateSession"/>
/// implements it, and tests supply fakes, so the session's decisions run without media.
/// </summary>
internal interface IPlaylistItemRuntime : IPlaybackSession
{
    /// <summary>
    /// The timeline the current run presents under, named before the run starts. A new run number
    /// has a new timeline. See <see cref="SubstrateSession.Timeline"/>.
    /// </summary>
    TimelineId Timeline { get; }

    /// <summary>
    /// Opens <paramref name="clip"/> positioned at its start so that warm-up decodes from there and
    /// nothing before it is presented. When <see cref="MediaClip.End"/> is set, a run that starts
    /// before it ends there.
    /// </summary>
    ValueTask InitializeAsync(MediaClip clip, CancellationToken cancellationToken);

    /// <summary>
    /// Rewinds the runtime in place to <paramref name="span"/>'s start; runs that follow stop at
    /// its end when given.
    /// </summary>
    ValueTask RewindToAsync(ClipSpan span, CancellationToken cancellationToken);

    /// <summary>
    /// Attaches a runtime that was created detached, when it becomes the current item: from here
    /// on it acts on the position clock and the audio sink it shares with the playlist. A no-op on
    /// a runtime that was never detached. It completes once the runtime is attached, with the
    /// shared clocks seated where it was positioned, so a command called after it finds the
    /// runtime attached.
    /// </summary>
    ValueTask AttachAsync();

    /// <summary>
    /// Completes once a dispose has let go of everything the runtime shares with the playlist: no
    /// more frames reach the video sink, its audio is deactivated and the position clock is
    /// stopped. What the dispose does after that touches nothing the next item uses, so the
    /// session goes on to the next item from here and waits for the rest in the background
    /// (#780). Completes when the dispose does, at the latest, and never faults. See
    /// <see cref="SubstrateSession.SharedReleased"/>.
    /// </summary>
    Task SharedReleased { get; }
}

/// <summary>Creates the runtime for each item a <see cref="PlaylistSession"/> opens.</summary>
internal interface IPlaylistItemRuntimeFactory
{
    /// <summary>
    /// Creates an item runtime that presents on the playlist's shared sinks and reports to
    /// <paramref name="callbacks"/>.
    /// </summary>
    IPlaylistItemRuntime CreateItem(IPlaybackClock clock, SessionCallbacks callbacks);

    /// <summary>
    /// Creates an item runtime that is prepared ahead while another item plays: detached from the
    /// shared clock and audio sink until <see cref="IPlaylistItemRuntime.AttachAsync"/>.
    /// </summary>
    IPlaylistItemRuntime CreatePreparedItem(IPlaybackClock clock, SessionCallbacks callbacks);
}

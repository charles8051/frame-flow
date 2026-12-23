// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// The playlist session answers each request for a seek's frame once: with what the item runtime it gave
/// the request to says, or itself when it gave it to none, or a skip took its place.
/// </summary>
public sealed class PlaylistSessionFrameLandingTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan At1 = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task ARequestGivenToARuntime_IsAnsweredByIt_WithItsNumber_AndOnce()
    {
        await using var rig = await PlaylistSessionRig.PlayingAsync(RepeatMode.Off, "a");

        await rig.Session.SeekToFrameAsync(At1, request: 7, default).AsTask().WaitAsync(Bound);
        Assert.Equal(["a#1.SeekToFrame(00:00:01,7)"], rig.TakeLog()); // the seek does not wait for the frame

        rig.Runtime("a#1").Land(7, StillFrameLanding.Shown(At1));
        rig.Runtime("a#1").Land(7, StillFrameLanding.Superseded);
        rig.Runtime("a#1").Land(null, StillFrameLanding.Shown(At1)); // a seek nobody waits on
        Assert.Equal(["ctl.FrameLanded(7,Shown)", "ctl.StillFrameLanded(Shown)"], rig.TakeLog());
    }

    [Fact]
    public async Task ARequestCancelledBeforeARuntimeHasIt_IsSuperseded_AndTheOneAheadIsLeftAlone()
    {
        await using var rig = await PlaylistSessionRig.PlayingAsync(RepeatMode.Off, "a");
        var hold = rig.Hold("a", ItemOp.Seek);
        var first = rig.Session.SeekToFrameAsync(At1, request: 1, default).AsTask();
        await hold.EnteredAsync();
        using var cancel = new CancellationTokenSource();
        var second = rig.Session.SeekToFrameAsync(At1, request: 2, cancel.Token).AsTask();
        rig.TakeLog();

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Bound));
        Assert.Equal(["ctl.FrameLanded(2,Superseded)"], rig.TakeLog());

        hold.Release();
        await first.WaitAsync(Bound);
        rig.Runtime("a#1").Land(1, StillFrameLanding.Shown(At1));
        Assert.Equal(["ctl.FrameLanded(1,Shown)"], rig.TakeLog());
    }

    [Fact]
    public async Task ARequestThatFindsNothingToSeek_IsSuperseded()
    {
        var rig = await PlaylistSessionRig.PlayingAsync(RepeatMode.Off, "a");
        await using (rig)
        {
            rig.Runtime("a#1").RaiseEndOfStream();
            await rig.SettleAsync();
            rig.TakeLog();

            await rig.Session.SeekToFrameAsync(At1, request: 1, default).AsTask().WaitAsync(Bound);
            Assert.Equal(["ctl.FrameLanded(1,Superseded)"], rig.TakeLog());
        }
        rig.TakeLog();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => rig.Session.SeekToFrameAsync(At1, request: 2, default).AsTask().WaitAsync(Bound)
        );
        Assert.Equal(["ctl.FrameLanded(2,Superseded)"], rig.TakeLog());
    }

    [Fact]
    public async Task ASkipThatEndsTheQueue_AnswersTheRequestBeforeItPausesTheItem_WhoseOwnAnswerIsDropped()
    {
        await using var rig = await PlaylistSessionRig.PlayingAsync(RepeatMode.Off, "a");
        await rig.Session.SeekToFrameAsync(At1, request: 7, default).AsTask().WaitAsync(Bound);
        rig.TakeLog();

        rig.Coordinator.RequestSkip();
        await rig.SettleAsync();
        rig.Runtime("a#1").Land(7, StillFrameLanding.Shown(At1));

        var log = rig.TakeLog();
        Assert.Equal(["ctl.FrameLanded(7,Superseded)", "a#1.Pause"], log[..2]);
        Assert.Single(log, line => line.StartsWith("ctl.FrameLanded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnItemThatEndsByItself_LeavesTheRequestToTheRuntime()
    {
        await using var rig = await PlaylistSessionRig.PlayingAsync(RepeatMode.Off, "a");
        await rig.Session.SeekToFrameAsync(At1, request: 7, default).AsTask().WaitAsync(Bound);
        rig.TakeLog();

        rig.Runtime("a#1").RaiseEndOfStream();
        await rig.SettleAsync();
        Assert.DoesNotContain(rig.TakeLog(), line => line.StartsWith("ctl.FrameLanded", StringComparison.Ordinal));

        rig.Runtime("a#1").Land(7, StillFrameLanding.None);
        Assert.Equal(["ctl.FrameLanded(7,None)"], rig.TakeLog());
    }
}

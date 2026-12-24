// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Playback.Core;
using Microsoft.Extensions.Time.Testing;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// <see cref="MediaGates"/>: each <see cref="ItemGates"/> moves the two gates, the pacer's pause and
/// the pool's watchdog together (#127, ADR-0081 decision 5).
/// </summary>
public sealed class MediaGatesTests
{
    private static readonly ItemGates[] All = Enum.GetValues<ItemGates>();

    [Fact]
    public async Task EachState_SetsAllFourParts_WhateverCameBefore()
    {
        foreach (var from in All)
        {
            foreach (var to in All)
            {
                await using var rig = new Rig();

                rig.Gates.Set(from, rig.Pacer);
                Assert.Equal((from, Expected(from)), (from, await rig.ReadAsync()));

                rig.Gates.Set(to, rig.Pacer);
                Assert.Equal((from, to, Expected(to)), (from, to, await rig.ReadAsync()));
            }
        }
    }

    [Fact]
    public async Task APacerBornBehindTheFirstGates_IsPaused()
    {
        await using var rig = new Rig();

        rig.Gates.Seat(rig.Pacer);

        Assert.False(rig.Gates.Video.IsOpen);
        Assert.False(rig.Gates.Audio.IsOpen);
        Assert.True(await rig.PacerIsPausedAsync());
    }

    [Fact]
    public async Task APacerSeatedOnTheGates_IsPausedUnlessTheyAreOpen()
    {
        foreach (var gates in All)
        {
            await using var rig = new Rig();
            rig.Gates.Set(gates, pacer: null);

            rig.Gates.Seat(rig.Pacer);

            Assert.Equal((gates, gates != ItemGates.Open), (gates, await rig.PacerIsPausedAsync()));
        }
    }

    [Fact]
    public async Task OnlyAStillRunWithoutAudio_ReleasesWhatReachesTheAudioGate()
    {
        foreach (var gates in All)
        {
            await using var rig = new Rig();
            rig.Gates.Set(gates, rig.Pacer);
            using var stop = new CancellationTokenSource();
            using var buffer = Buffer();

            var passing = rig.Gates.Audio.AsOperator("gate").Body(buffer, stop.Token);

            // A gate that is shut is still waiting once the call has returned.
            Assert.Equal((gates, gates is ItemGates.Closed or ItemGates.Still), (gates, !passing.IsCompleted));
            await stop.CancelAsync();
            if (gates == ItemGates.Open)
                Assert.Same(buffer, await passing);
            else if (gates == ItemGates.StillWithoutAudio)
                Assert.Null(await passing);
            else
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => passing.AsTask());
        }
    }

    [Fact]
    public async Task ABufferBlockedAtTheAudioGate_IsReleasedWhenTheRunDropsItsAudio()
    {
        await using var rig = new Rig();
        rig.Gates.Set(ItemGates.Still, rig.Pacer);
        using var buffer = Buffer();
        var blocked = rig.Gates.Audio.AsOperator("gate").Body(buffer, CancellationToken.None).AsTask();
        Assert.False(blocked.IsCompleted);

        rig.Gates.Set(ItemGates.StillWithoutAudio, rig.Pacer);

        Assert.Null(await blocked.WaitAsync(ItemRuntimeRig.Bound));
    }

    [Fact]
    public async Task ABufferBlockedAtTheAudioGate_IsReleased_WhateverTheGateDoesNext()
    {
        await using var rig = new Rig();
        rig.Gates.Set(ItemGates.Still, rig.Pacer);
        using var buffer = Buffer();
        var blocked = rig.Gates.Audio.AsOperator("gate").Body(buffer, CancellationToken.None).AsTask();
        Assert.False(blocked.IsCompleted);

        rig.Gates.Set(ItemGates.StillWithoutAudio, rig.Pacer);
        rig.Gates.Set(ItemGates.Closed, rig.Pacer);
        rig.Gates.Set(ItemGates.Open, rig.Pacer);

        Assert.Null(await blocked.WaitAsync(ItemRuntimeRig.Bound));
    }

    private static Parts Expected(ItemGates gates) =>
        gates switch
        {
            ItemGates.Closed => new(Video: false, Audio: false, PacerPaused: true, WatchdogSuspended: true),
            ItemGates.Open => new(Video: true, Audio: true, PacerPaused: false, WatchdogSuspended: false),
            ItemGates.Still => new(Video: true, Audio: false, PacerPaused: true, WatchdogSuspended: true),
            ItemGates.StillWithoutAudio => new(Video: true, Audio: false, PacerPaused: true, WatchdogSuspended: true),
            _ => throw new ArgumentOutOfRangeException(nameof(gates)),
        };

    private static PcmAudioBuffer Buffer() =>
        PcmAudioBuffer.Create(
            capacity: 2,
            sampleRate: 48_000,
            channels: 2,
            TimeSpan.Zero,
            state: 0,
            static (samples, _) => samples.Length
        );

    private readonly record struct Parts(bool Video, bool Audio, bool PacerPaused, bool? WatchdogSuspended);

    private sealed class Rig : IAsyncDisposable
    {
        private readonly CountingSink _sink = new();
        private bool? _watchdogSuspended;

        public Rig()
        {
            Gates = new MediaGates(suspended => _watchdogSuspended = suspended);
            Pacer = new ClockSelectVideoSink(_sink, new StoppedClock(), timeProvider: new FakeTimeProvider());
        }

        public MediaGates Gates { get; }

        public ClockSelectVideoSink Pacer { get; }

        public async Task<Parts> ReadAsync() =>
            new(Gates.Video.IsOpen, Gates.Audio.IsOpen, await PacerIsPausedAsync(), _watchdogSuspended);

        /// <summary>
        /// Whether the pacer is paused, read from whether it times its wait on an empty ring. It
        /// decides that as it parks, so a frame that is due goes through first: the park after that
        /// frame reaches the sink is one the pacer took with the gates as they are now.
        /// </summary>
        public async Task<bool> PacerIsPausedAsync()
        {
            var presented = _sink.NextPresent();
            await Pacer.PresentAsync(new CountedFrame(), CancellationToken.None);
            await presented;
            await Pacer.ParkedGenerationAsync();
            return Pacer.StarvationWait is null;
        }

        public async ValueTask DisposeAsync()
        {
            await Pacer.DisposeAsync();
            await _sink.DisposeAsync();
        }
    }

    private sealed class CountingSink : IVideoSink
    {
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes with the next frame presented. Taken before that frame is offered.</summary>
        public Task NextPresent()
        {
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _next, next);
            return next.Task;
        }

        public ValueTask PresentAsync(IVideoFrame frame, CancellationToken ct)
        {
            frame.Dispose();
            Volatile.Read(ref _next).TrySetResult();
            return ValueTask.CompletedTask;
        }

        public ValueTask OnFormatChangedAsync(VideoFormatInfo format, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A clock that stands at zero, where the frames offered here are due.</summary>
    private sealed class StoppedClock : IClockSource
    {
        private readonly TaskCompletionSource _never = new();

        public TimeSpan Latest => TimeSpan.Zero;

        public ValueTask WaitUntilAsync(TimeSpan target, CancellationToken cancellationToken = default) =>
            target <= TimeSpan.Zero
                ? ValueTask.CompletedTask
                : new(_never.Task.WaitAsync(cancellationToken));
    }
}

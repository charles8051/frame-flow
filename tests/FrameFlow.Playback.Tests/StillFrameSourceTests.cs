// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Decoding;
using FrameFlow.Playback.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// The video source's part in a still run: what it does with each frame
/// <see cref="StillFrameSelection"/> decides on, and that it lets go of every one it keeps.
/// </summary>
public sealed class StillFrameSourceTests
{
    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public async Task ATargetBetweenTwoFrames_PassesOnTheOneBeforeIt_AndThoseAfter()
    {
        var source = new Source([0, 1, 2, 3]);
        source.Arm(At(1.5), fromSourceStart: true);

        Assert.Equal([1, 2, 3], await source.ReadToEndAsync());
        Assert.Empty(source.Nothing);
        Assert.All(source.Frames, f => Assert.Equal(0, f.References));
    }

    [Fact]
    public async Task ATargetPastTheLastFrame_PassesOnTheLastFrame_OnceTheInputEnds()
    {
        var source = new Source([0, 1, 2]);
        source.Arm(At(9), fromSourceStart: false);

        Assert.Equal([2], await source.ReadToEndAsync());
        Assert.Empty(source.Nothing);
    }

    [Fact]
    public async Task AWalkThatBeganTooLate_PassesOnNothing_SaysSoOnce_AndReadsNoFurther()
    {
        var source = new Source([4, 5, 6]);
        source.Arm(At(3), fromSourceStart: false);

        Assert.Empty(await source.ReadToEndAsync());

        Assert.Equal([(StillFrameOutcome.BeganTooLate, false)], source.Nothing);
        Assert.Equal(1, source.Reads);
        Assert.Equal(0, source.Frames[0].References);

        // A pump that asks again gets the end again, and the owner hears nothing new.
        Assert.Null(await source.ReadAsync());
        Assert.Single(source.Nothing);
    }

    [Fact]
    public async Task AnInputWithNoFrames_EndsWithNone()
    {
        var source = new Source([]);
        source.Arm(At(3), fromSourceStart: true);

        Assert.Empty(await source.ReadToEndAsync());
        Assert.Equal([(StillFrameOutcome.None, false)], source.Nothing);
    }

    [Fact]
    public async Task FramesWithNoTimeAlone_AreDropped_AndTheOwnerIsToldThatNoneHadOne()
    {
        var source = new Source([null, null]);
        source.Arm(At(3), fromSourceStart: false);

        Assert.Empty(await source.ReadToEndAsync());
        Assert.Equal([(StillFrameOutcome.BeganTooLate, true)], source.Nothing);
    }

    [Fact]
    public async Task AFrameWithNoTimeAfterTheOneSelected_IsDropped()
    {
        // Past this node it would read as one at zero.
        var source = new Source([1, 2, null, 3]);
        source.Arm(At(1), fromSourceStart: false);

        Assert.Equal([1, 2, 3], await source.ReadToEndAsync());
    }

    [Fact]
    public async Task AWalkThatIsStopped_SettlesNothing_AndLetsItsCandidateGo()
    {
        using var stop = new CancellationTokenSource();
        var source = new Source([0, 1]) { OnEnd = stop.Cancel };
        source.Arm(At(5), fromSourceStart: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ReadAsync(stop.Token));
        Assert.Equal(1, source.Frames[1].References);

        await source.CleanUpAsync();
        Assert.Empty(source.Nothing);
        Assert.All(source.Frames, f => Assert.Equal(0, f.References));
        Assert.True(source.CleanedUp);
    }

    [Fact]
    public async Task ARunThatPlays_AfterAStillRun_PassesOnEverything()
    {
        var source = new Source([4]);
        source.Arm(At(3), fromSourceStart: false);
        Assert.Empty(await source.ReadToEndAsync());
        await source.CleanUpAsync();

        source.Rewind([0, 1, null, 2]);
        source.Arm((StillRun?)null);
        Assert.Equal([0, 1, 0, 2], await source.ReadToEndAsync());
    }

    [Fact]
    public void WhateverIsRead_AndWhereverItStops_EveryFrameIsPassedOnOrReleased_Once_AndInOrder()
    {
        var times = Gen.Int[0, 12].Array[0, 10];
        Gen.Select(times, Gen.Int[0, 12], Gen.Bool, Gen.Int[0, 12])
            .Sample(
                (at, target, fromSourceStart, reads) =>
                {
                    var source = new Source([.. at.Select(t => (double?)t)]);
                    source.Arm(At(target), fromSourceStart);
                    var passed = new List<IVideoFrame>();
                    for (var i = 0; i < reads; i++)
                    {
                        // No body here waits, so every read completes as it is made.
                        if (source.ReadAsync().GetAwaiter().GetResult() is not { } frame)
                            break;
                        passed.Add(frame);
                    }
                    source.CleanUpAsync().AsTask().GetAwaiter().GetResult();

                    var order = passed.Select(p => source.Frames.IndexOf((CountedFrame)p)).ToArray();
                    return order.SequenceEqual(order.Order())
                        && order.Distinct().Count() == order.Length
                        && source.Frames.Take(source.Reads).All(f => f.References == (passed.Contains(f) ? 1 : 0));
                }
            );
    }

    /// <summary>A source of frames at given seconds, null for one with no time, with the selection over it.</summary>
    private sealed class Source
    {
        private readonly StillFrameSource _selection = new(new PausedFrameCache(maxBytes: 0, new D3D11FrameCopies(NullLogger.Instance)));
        private readonly SourceNode<IVideoFrame> _node;
        private double?[] _times;

        public Source(double?[] times)
        {
            _times = times;
            _node = _selection.Over(
                new SourceNode<IVideoFrame>(
                    "video-source",
                    _ => ValueTask.FromResult(Next()),
                    cleanup: () =>
                    {
                        CleanedUp = true;
                        return ValueTask.CompletedTask;
                    }
                )
            );
        }

        /// <summary>The frames with a time that were read, in order.</summary>
        public List<CountedFrame> Frames { get; } = [];

        public int Reads { get; private set; }

        public List<(StillFrameOutcome Outcome, bool OnlyUntimed)> Nothing { get; } = [];

        public System.Action? OnEnd { get; init; }

        public bool CleanedUp { get; private set; }

        public void Arm(TimeSpan target, bool fromSourceStart) =>
            Arm(
                new StillRun(
                    new StillRunStart(StillFrameBound.Covering(target), null, fromSourceStart),
                    (outcome, onlyUntimed) => Nothing.Add((outcome, onlyUntimed))
                )
            );

        public void Arm(StillRun? run) => _selection.Arm(run, TimelineId.None, end: null);

        public void Rewind(double?[] times)
        {
            _times = times;
            Reads = 0;
        }

        public Task<IVideoFrame?> ReadAsync(CancellationToken ct = default) => _node.Body(ct).AsTask();

        /// <summary>The seconds of each frame passed on, which this lets go.</summary>
        public async Task<List<double>> ReadToEndAsync()
        {
            var seconds = new List<double>();
            while (await ReadAsync() is { } frame)
            {
                seconds.Add(frame.Pts.TotalSeconds);
                frame.Dispose();
            }
            return seconds;
        }

        public ValueTask CleanUpAsync() => _node.Cleanup!();

        private IVideoFrame? Next()
        {
            if (Reads == _times.Length)
            {
                OnEnd?.Invoke();
                return null;
            }

            if (_times[Reads++] is not { } seconds)
            {
                return CpuVideoFrame.CreateDecoded(
                    PixelFormat.Bgra32,
                    2,
                    2,
                    presentationTime: null,
                    TimeSpan.Zero,
                    TimelineId.None,
                    0,
                    static (_, _) => { },
                    null,
                    default,
                    default
                );
            }

            var frame = new CountedFrame(At(seconds));
            Frames.Add(frame);
            return frame;
        }
    }
}

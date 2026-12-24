// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using System.Collections.Concurrent;
using FrameFlow.Playback;
using Step = FrameFlow.Playback.SubstrateSession.Step;

namespace FrameFlow.Player.Tests;

/// <summary>
/// Pins what a playback session does with the tasks of a run a seek was waiting for when the seek
/// was cancelled (#707). It holds on to them, so the next stop waits for them: the dispose before it
/// frees the pump pipeline, the decoders and the demux session, and a seek that supersedes the
/// cancelled one before it seeks the demuxer, resets the decoders or launches a run of its own. A
/// scrub, which cancels each seek as the next is accepted, ends at its last target with one run
/// replacing another.
/// </summary>
/// <remarks>
/// <para>
/// The run is held by an audio sink that ignores cancellation until the test releases it, as a sink
/// of a caller's own may, so its graph cannot end while a seek waits for it. Audio reaches its sink
/// from inside the graph, where a video frame goes to the pacer first. The order is read from the
/// steps the session reports through <see cref="SubstrateSession.OnStep"/>, and the races are driven
/// by acting at them. Every wait is on a signal the session or a sink raises; the bound only limits a
/// failure. A run's pump, graph and recovery walk take their start step on the thread pool, which can
/// be after the call that launched the run has returned, so a test that counts those starts first
/// waits for the start it expects, or for a dispose, which waits for the run.
/// </para>
/// <para>
/// A play after such a seek, the first play or a resume, repositions where the clock stands and
/// launches a run from there, rather than opening the gates on the stopped one (#714). A rewind
/// stops a run still going and waits for it, a warm-up made again while the graph waits at the
/// closed gates launches no second run beside it, and the end-of-stream flush gives up with the
/// run. The lateness-recovery walk, which acts on the video decoder and ends only when cancelled, is
/// stopped and waited for with the rest of the run.
/// </para>
/// <para>
/// Where the run should have ended and has not, at a demuxer seek, a reset or a free, the test
/// records that and then lets the run end before the step goes on, so a regression fails here
/// rather than crashing the test host in native code.
/// </para>
/// </remarks>
public sealed class SubstrateSessionSeekWaitTests
{
    private const string AvFile = "test-av-h264-aac.mp4";
    private const string VideoFile = "test-video-h264-yuv420p.mp4";
    private const string ShortAvFile = "test-subsecond.mp4";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    // In reverse allocation order: the decoders are made video first, then audio (ADR-0005).
    private static readonly Step[] Teardown =
    [
        Step.DisposingPipeline,
        Step.DisposingAudioDecoder,
        Step.DisposingVideoDecoder,
        Step.DisposingDemux,
    ];

    private static readonly Step[] Reposition = [Step.SeekingDemux, Step.ResettingForSeek];

    [RequiresFfmpegAndCorpusFact]
    public async Task ADisposeAfterASeekWasCancelledWaitingForTheRun_FreesNothingUntilTheRunHasEnded()
    {
        await using var rig = await Rig.PlayingAsync();
        await rig.SeekCutShortAsync(TimeSpan.FromSeconds(1));

        // The dispose waits for the run the seek left, and the run ends once the sink lets go.
        rig.Steps.At(Step.WaitingForRun, rig.Audio.Release);

        await rig.Session.DisposeAsync().AsTask().WaitAsync(Bound);

        Assert.Empty(rig.RunStillGoingAt);
        Assert.Equal(Teardown, rig.Steps.Taken.Where(Teardown.Contains));
        Assert.True(rig.Steps.Quiet, "A task of the run was still going after the dispose returned.");
        Assert.Empty(rig.Faults);
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task ASeekSupersedingOneCancelledWhileWaiting_WaitsForTheRun_BeforeItTouchesTheDemuxer()
    {
        await using var rig = await Rig.PlayingAsync();
        await rig.SeekCutShortAsync(TimeSpan.FromSeconds(1));

        rig.Steps.At(Step.WaitingForRun, rig.Audio.Release);
        var nextPump = rig.Steps.Next(Step.PumpStarted);
        var nextGraph = rig.Steps.Next(Step.GraphStarted);

        await rig.Session.SeekAsync(TimeSpan.FromSeconds(2)).AsTask().WaitAsync(Bound);
        // The next run's pump and graph start on the thread pool, maybe after the seek returns.
        await nextPump.WaitAsync(Bound);
        await nextGraph.WaitAsync(Bound);

        Assert.Empty(rig.RunStillGoingAt);
        var taken = rig.Steps.Taken;
        Assert.Equal(Reposition, taken.Where(Reposition.Contains));
        Assert.Equal(1, rig.Steps.MostPumpsAtOnce);
        Assert.Equal(1, rig.Steps.MostGraphsAtOnce);

        // The superseding seek launched the next run, after it had sought the demuxer.
        var reset = Array.IndexOf(taken, Step.ResettingForSeek);
        Assert.Equal(2, taken.Count(s => s == Step.PumpStarted));
        Assert.True(Array.LastIndexOf(taken, Step.PumpStarted) > reset, "The next run's pump started before the reset.");
        Assert.True(Array.LastIndexOf(taken, Step.GraphStarted) > reset, "The next run's graph started before the reset.");
        Assert.Equal(1, rig.Session.RunNumber);
        Assert.Empty(rig.Faults);
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task AScrub_EndsAtItsLastTarget_WithOneRunReplacingAnother()
    {
        // Each seek but the last is cancelled while it waits for the run, as a scrub does when it
        // sends the next seek as soon as the last is accepted. Only the last repositions.
        TimeSpan[] superseded = [TimeSpan.FromSeconds(0.4), TimeSpan.FromSeconds(0.8), TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(1.6)];
        var last = TimeSpan.FromSeconds(2);

        await using var rig = await Rig.PlayingAsync();
        var firstTimeline = await rig.Video.FirstTimeline.WaitAsync(Bound);
        foreach (var target in superseded)
            await rig.SeekCutShortAsync(target);

        var runWhileScrubbing = rig.Session.RunNumber;
        rig.Steps.At(Step.WaitingForRun, rig.Audio.Release);

        await rig.Session.SeekAsync(last).AsTask().WaitAsync(Bound);
        var landed = await rig.Video.FirstFrameAfter(firstTimeline).WaitAsync(Bound);
        await rig.Session.DisposeAsync().AsTask().WaitAsync(Bound);

        Assert.Empty(rig.RunStillGoingAt);
        Assert.Equal(0, runWhileScrubbing); // no seek it superseded waited out the run, so it is still the run
        Assert.Equal(1, rig.Session.RunNumber);
        Assert.True(landed >= last, $"The scrub landed at {landed}, before its last target {last}.");

        var taken = rig.Steps.Taken;
        Assert.Equal(Reposition, taken.Where(Reposition.Contains)); // once, for the last seek
        Assert.Equal(2, taken.Count(s => s == Step.PumpStarted));
        Assert.Equal(2, taken.Count(s => s == Step.GraphStarted));
        Assert.Equal(1, rig.Steps.MostPumpsAtOnce);
        Assert.Equal(1, rig.Steps.MostGraphsAtOnce);
        Assert.True(rig.Steps.Quiet, "A task of a run was still going after the dispose returned.");
        Assert.Empty(rig.Faults);
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task AWarmUpAgain_AfterThePumpHasReadTheFile_LaunchesNoRunBesideTheGraph()
    {
        // The pump reads a short file to its end during the warm-up, and the graph waits at the
        // closed gates for the play. A run launched now would decode beside that graph on the
        // same decoders. The file's 72 packets fit the video decoder's queue of 512 with room for
        // the flush marker, which is what lets the pump end while nothing drains the queue.
        await using var rig = await Rig.OpenAsync(VideoFile);
        var pumpEnded = rig.Steps.Next(Step.PumpEnded);
        await rig.Session.WarmUpAsync().AsTask().WaitAsync(Bound);
        await pumpEnded.WaitAsync(Bound);

        await rig.Session.WarmUpAsync().AsTask().WaitAsync(Bound);
        // A run launched here would start on the thread pool, possibly after the warm-up returns.
        // The dispose waits for the run the session holds, so after it any start is on the log.
        await rig.Session.DisposeAsync().AsTask().WaitAsync(Bound);

        var taken = rig.Steps.Taken;
        Assert.Equal(1, taken.Count(s => s == Step.PumpStarted));
        Assert.Equal(1, taken.Count(s => s == Step.GraphStarted));
        Assert.Equal(1, rig.Steps.MostGraphsAtOnce);
        Assert.Empty(rig.Faults);
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task AFirstPlayAfterASeekCancelledWhileWaiting_RepositionsAtTheClock_AndLaunchesARun()
    {
        // Before the first play nothing reaches a sink, so the warmed run is held at its end
        // instead: its graph task cannot complete until the play's stop waits for it.
        await using var rig = await Rig.OpenAsync(AvFile);
        rig.Audio.Release();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Steps.At(Step.GraphEnded, () => hold.Task.Wait(Bound));
        await rig.Session.WarmUpAsync().AsTask().WaitAsync(Bound);
        await rig.SeekCutShortAsync(TimeSpan.FromSeconds(1));

        rig.Steps.At(Step.WaitingForRun, () => hold.TrySetResult());
        var relaunched = rig.Steps.Next(Step.PumpStarted);
        await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);

        Assert.Equal(Reposition, rig.Steps.Taken.Where(Reposition.Contains));
        Assert.Empty(rig.RunStillGoingAt);
        await relaunched.WaitAsync(Bound);
        await rig.Video.FirstTimeline.WaitAsync(Bound); // the picture moves
        Assert.Equal(2, rig.Steps.Taken.Count(s => s == Step.PumpStarted));
        Assert.Equal(1, rig.Steps.MostPumpsAtOnce);
        Assert.Equal(1, rig.Session.RunNumber);
        Assert.Empty(rig.Faults);
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task AResumeAfterASeekCancelledWhileWaiting_RepositionsWhereItPaused_AndPlaysOn()
    {
        // The controller cancels a seek in progress when a pause arrives, then pauses (#714).
        await using var rig = await Rig.PlayingAsync();
        var firstTimeline = await rig.Video.FirstTimeline.WaitAsync(Bound);
        await rig.SeekCutShortAsync(TimeSpan.FromSeconds(1));
        await rig.Session.PauseAsync().AsTask().WaitAsync(Bound);
        var pausedAt = rig.Clock.Position;

        rig.Steps.At(Step.WaitingForRun, rig.Audio.Release);
        await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
        var landed = await rig.Video.FirstFrameAfter(firstTimeline).WaitAsync(Bound);

        Assert.Equal(Reposition, rig.Steps.Taken.Where(Reposition.Contains));
        Assert.Empty(rig.RunStillGoingAt);
        Assert.True(landed >= pausedAt, $"The resume showed {landed}, before where it paused, {pausedAt}.");
        Assert.True(rig.Clock.IsRunning);
        Assert.Equal(2, rig.Steps.Taken.Count(s => s == Step.PumpStarted));
        Assert.Equal(1, rig.Steps.MostPumpsAtOnce);
        Assert.Equal(1, rig.Session.RunNumber);
        Assert.Empty(rig.Faults);
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task ARewindWhileTheRunIsGoing_StopsIt_AndWaitsForIt_BeforeItTouchesTheDemuxer()
    {
        // A rewind expects a run that has ended by itself, and waits for it without cancelling.
        // This one is still going, so the rewind has to stop it: one left going would never end,
        // since the rewind has closed the gates in front of it.
        await using var rig = await Rig.PlayingAsync();
        rig.Steps.At(Step.WaitingForRun, rig.Audio.Release);
        var nextPump = rig.Steps.Next(Step.PumpStarted);

        await rig.Session.RewindToStartAsync().AsTask().WaitAsync(Bound);
        // The next run's pump starts on the thread pool, maybe after the rewind returns.
        await nextPump.WaitAsync(Bound);

        Assert.Empty(rig.RunStillGoingAt);
        Assert.Equal(Reposition, rig.Steps.Taken.Where(Reposition.Contains));
        Assert.Equal(2, rig.Steps.Taken.Count(s => s == Step.PumpStarted));
        Assert.Equal(1, rig.Steps.MostPumpsAtOnce);
        Assert.Equal(1, rig.Session.RunNumber);
        Assert.Empty(rig.Faults);
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task ARewindAtTheEnd_StopsTheLatenessRecoveryWalk_AndWaitsForIt_BeforeItResetsTheDecoders()
    {
        // A rewind at the end of an item waits for a run that ended by itself, and the pump and the
        // graph have. The recovery walk does not end by itself, and it sets the video decoder's
        // discard level, so the rewind has to stop it and wait for it. The walk is held at its
        // start, where it ignores its token, until the rewind's wait has begun.
        await using var rig = await Rig.OpenAsync(ShortAvFile, latenessRecovery: true);
        rig.Audio.Release();
        var walkHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Steps.At(Step.RecoveryStarted, () => walkHold.Task.Wait(Bound));
        var walkStarted = rig.Steps.Next(Step.RecoveryStarted);
        await rig.Session.WarmUpAsync().AsTask().WaitAsync(Bound);
        await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
        await rig.EndOfStream.WaitAsync(Bound);
        await walkStarted.WaitAsync(Bound); // the walk's task is scheduled apart from the run's end
        Assert.Equal(1, rig.Steps.RecoveriesGoing);

        rig.Steps.At(Step.WaitingForRun, () => walkHold.TrySetResult());
        var nextWalk = rig.Steps.Next(Step.RecoveryStarted);
        await rig.Session.RewindToStartAsync().AsTask().WaitAsync(Bound);
        // The next run's walk starts on the thread pool, maybe after the rewind returns.
        await nextWalk.WaitAsync(Bound);

        Assert.Empty(rig.RunStillGoingAt);
        var taken = rig.Steps.Taken;
        Assert.Equal(Reposition, taken.Where(Reposition.Contains));
        Assert.True(
            Array.IndexOf(taken, Step.RecoveryEnded) < Array.IndexOf(taken, Step.ResettingForSeek),
            "The decoders were reset before the recovery walk had ended."
        );
        Assert.Equal(1, rig.Steps.MostRecoveriesAtOnce);
        Assert.Equal(1, rig.Session.RunNumber);
        Assert.Empty(rig.Faults);
    }

    [RequiresFfmpegAndCorpusFact]
    public async Task TheEndOfStreamFlush_GivesUpWithTheRun()
    {
        // The flush marker waits for space in a decoder's queue, which nothing drains once the
        // run is cancelled, so the flush has to watch the run's token.
        await using var rig = await Rig.OpenAsync(VideoFile);
        var flushed = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Session.OnFlushingDecoders = token => flushed.TrySetResult(token);
        await rig.Session.WarmUpAsync().AsTask().WaitAsync(Bound);
        var token = await flushed.Task.WaitAsync(Bound); // the short file's pump reaches its end
        Assert.True(token.CanBeCanceled, "The flush cannot be cancelled.");
        Assert.False(token.IsCancellationRequested);

        await rig.Session.SeekAsync(TimeSpan.FromSeconds(1)).AsTask().WaitAsync(Bound);

        Assert.True(token.IsCancellationRequested, "Stopping the run did not cancel the flush.");
    }

    private static string Corpus(string name) =>
        TestEnvironment.GetCorpusFile(name) ?? throw new InvalidOperationException($"{name} is missing.");

    /// <summary>A session playing <see cref="AvFile"/>, its run held by the audio sink.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly ConcurrentQueue<Exception> _faults = new();
        private readonly ConcurrentQueue<Step> _stillGoing = new();

        private readonly TaskCompletionSource _endOfStream = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Rig(bool latenessRecovery)
        {
            Session = new SubstrateSession(
                Video,
                Audio,
                Clock,
                new SessionCallbacks(
                    OnEndOfStream: () => _endOfStream.TrySetResult(),
                    OnWorkerFaulted: _faults.Enqueue,
                    OnBufferReady: static () => { },
                    OnBufferUnderrun: static () => { },
                    OnRecoverableError: error => _faults.Enqueue(error.Inner ?? new InvalidOperationException(error.Message)),
                    OnCurrentItemChanged: static _ => { },
                    OnLoopRestarted: static (_, _, _) => { },
                    OnItemFailed: static (_, _, _) => { },
                    OnStillFrameLanded: static (_, _, _) => { }
                ),
                HardwareDecodeMode.Disabled
            )
            {
                LatenessRecovery = latenessRecovery ? new LatenessRecoveryOptions { Enabled = true } : null,
            };
            Steps = StepLog.On(Session);
            CheckRunEndedAt([.. Reposition, .. Teardown]);
        }

        public PlaybackClock Clock { get; } = new();

        public RecordingVideoSink Video { get; } = new();

        public HoldingAudioSink Audio { get; } = new();

        public SubstrateSession Session { get; }

        public StepLog Steps { get; }

        public IReadOnlyCollection<Exception> Faults => _faults;

        /// <summary>Completes when the session raises its end of stream.</summary>
        public Task EndOfStream => _endOfStream.Task;

        /// <summary>The steps taken while a task of a run was still going, where none should have been.</summary>
        public IReadOnlyCollection<Step> RunStillGoingAt => _stillGoing;

        /// <summary>A session that has opened <paramref name="file"/>, and launched no run.</summary>
        public static async Task<Rig> OpenAsync(string file, bool latenessRecovery = false)
        {
            var rig = new Rig(latenessRecovery);
            await rig.Session.InitializeAsync(MediaSource.FromFile(Corpus(file))).AsTask().WaitAsync(Bound);
            return rig;
        }

        public static async Task<Rig> PlayingAsync()
        {
            var rig = await OpenAsync(AvFile);
            await rig.Session.WarmUpAsync().AsTask().WaitAsync(Bound);
            await rig.Session.PlayAsync().AsTask().WaitAsync(Bound);
            await rig.Audio.Entered.WaitAsync(Bound); // the graph is in the sink, and stays there
            return rig;
        }

        /// <summary>
        /// Seeks to <paramref name="target"/>, and cancels the seek once it waits for the run.
        /// </summary>
        public async Task SeekCutShortAsync(TimeSpan target)
        {
            using var cancel = new CancellationTokenSource();
            var waiting = Steps.Next(Step.WaitingForRun);
            var seek = Session.SeekAsync(target, cancel.Token).AsTask();

            var first = await Task.WhenAny(waiting, seek).WaitAsync(Bound);
            Assert.True(first == waiting, $"The seek to {target} did not wait for the run.");

            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => seek.WaitAsync(Bound));
        }

        /// <summary>
        /// At each of <paramref name="steps"/>, records the step if a task of a run is still going,
        /// then lets the run end and waits for it before the step goes on.
        /// </summary>
        private void CheckRunEndedAt(IEnumerable<Step> steps)
        {
            foreach (var step in steps)
            {
                Steps.At(
                    step,
                    () =>
                    {
                        if (Steps.Quiet)
                            return;
                        _stillGoing.Enqueue(step);
                        Audio.Release();
                        Steps.WhenQuiet.Wait(Bound);
                    }
                );
            }
        }

        public async ValueTask DisposeAsync()
        {
            // Whatever a test left held is let go, so the session's dispose does not wait on it.
            Audio.Release();
            await Session.DisposeAsync().AsTask().WaitAsync(Bound);
            await Video.DisposeAsync();
            await Audio.DisposeAsync();
        }
    }

    /// <summary>
    /// The steps a session takes, in order, with an action to run at any of them, and how many of
    /// its runs' pumps, graphs and recovery walks are going.
    /// </summary>
    private sealed class StepLog
    {
        private readonly Lock _gate = new();
        private readonly List<Step> _taken = [];
        private readonly Dictionary<Step, Action> _actions = [];
        private readonly Dictionary<Step, TaskCompletionSource> _next = [];
        private int _pumps;
        private int _graphs;
        private int _recoveries;
        private int _mostPumps;
        private int _mostGraphs;
        private int _mostRecoveries;
        private TaskCompletionSource _quiet = Done();

        public static StepLog On(SubstrateSession session)
        {
            var log = new StepLog();
            session.OnStep = log.Take;
            return log;
        }

        public Step[] Taken
        {
            get
            {
                lock (_gate)
                    return [.. _taken];
            }
        }

        /// <summary>Whether no pump, no graph and no recovery walk of any run is going.</summary>
        public bool Quiet
        {
            get
            {
                lock (_gate)
                    return QuietLocked;
            }
        }

        /// <summary>How many recovery walks are going.</summary>
        public int RecoveriesGoing
        {
            get
            {
                lock (_gate)
                    return _recoveries;
            }
        }

        public int MostRecoveriesAtOnce
        {
            get
            {
                lock (_gate)
                    return _mostRecoveries;
            }
        }

        private bool QuietLocked => _pumps == 0 && _graphs == 0 && _recoveries == 0;

        /// <summary>Completes once no pump, no graph and no recovery walk is going.</summary>
        public Task WhenQuiet
        {
            get
            {
                lock (_gate)
                    return _quiet.Task;
            }
        }

        public int MostPumpsAtOnce
        {
            get
            {
                lock (_gate)
                    return _mostPumps;
            }
        }

        public int MostGraphsAtOnce
        {
            get
            {
                lock (_gate)
                    return _mostGraphs;
            }
        }

        /// <summary>Runs <paramref name="action"/> each time the session takes <paramref name="step"/>, on its thread.</summary>
        public void At(Step step, Action action)
        {
            lock (_gate)
                _actions[step] = action;
        }

        /// <summary>Completes the next time the session takes <paramref name="step"/>.</summary>
        public Task Next(Step step)
        {
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
                _next[step] = next;
            return next.Task;
        }

        private void Take(Step step)
        {
            Action? action;
            TaskCompletionSource? next;
            lock (_gate)
            {
                _taken.Add(step);
                switch (step)
                {
                    case Step.PumpStarted:
                        _mostPumps = Math.Max(_mostPumps, ++_pumps);
                        break;
                    case Step.PumpEnded:
                        _pumps--;
                        break;
                    case Step.GraphStarted:
                        _mostGraphs = Math.Max(_mostGraphs, ++_graphs);
                        break;
                    case Step.GraphEnded:
                        _graphs--;
                        break;
                    case Step.RecoveryStarted:
                        _mostRecoveries = Math.Max(_mostRecoveries, ++_recoveries);
                        break;
                    case Step.RecoveryEnded:
                        _recoveries--;
                        break;
                }

                if (QuietLocked)
                    _quiet.TrySetResult();
                else if (_quiet.Task.IsCompleted)
                    _quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                _actions.TryGetValue(step, out action);
                _next.Remove(step, out next);
            }

            next?.TrySetResult();
            action?.Invoke();
        }

        private static TaskCompletionSource Done()
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            done.TrySetResult();
            return done;
        }
    }

    /// <summary>
    /// An audio sink that holds the first buffer it is given, ignoring cancellation, until it is
    /// released, and holds nothing after that.
    /// </summary>
    private sealed class HoldingAudioSink : IAudioSink
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _holding;

        public Task Entered => _entered.Task;

        public void Release() => _released.TrySetResult();

        public async ValueTask PresentAsync(IAudioBuffer buffer, CancellationToken ct)
        {
            buffer.Dispose();
            if (Interlocked.Exchange(ref _holding, 1) != 0)
                return;
            _entered.TrySetResult();
            await _released.Task.ConfigureAwait(false);
        }

        public ValueTask ActivateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DeactivateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Release();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A video sink that records the timeline of the first frame, and the first frame of another.</summary>
    private sealed class RecordingVideoSink : IVideoSink
    {
        private readonly TaskCompletionSource<TimelineId> _firstTimeline = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<(TimelineId Timeline, TimeSpan Pts)> _frames = new();
        private readonly Lock _gate = new();
        private (TimelineId After, TaskCompletionSource<TimeSpan> Landed)? _waiting;

        public Task<TimelineId> FirstTimeline => _firstTimeline.Task;

        /// <summary>Completes with the presentation time of the first frame on a timeline after <paramref name="timeline"/>.</summary>
        public Task<TimeSpan> FirstFrameAfter(TimelineId timeline)
        {
            var landed = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                foreach (var (frameTimeline, pts) in _frames)
                {
                    if (frameTimeline != timeline)
                    {
                        landed.TrySetResult(pts);
                        return landed.Task;
                    }
                }
                _waiting = (timeline, landed);
            }
            return landed.Task;
        }

        public ValueTask PresentAsync(IVideoFrame frame, CancellationToken ct)
        {
            var timeline = frame.Timeline;
            var pts = frame.Pts;
            frame.Dispose();
            _firstTimeline.TrySetResult(timeline);
            lock (_gate)
            {
                _frames.Enqueue((timeline, pts));
                if (_waiting is { } waiting && timeline != waiting.After)
                {
                    waiting.Landed.TrySetResult(pts);
                    _waiting = null;
                }
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask OnFormatChangedAsync(VideoFormatInfo format, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

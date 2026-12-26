// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using FrameFlow.Playback.Core;
using Xunit.Abstractions;
using Action = FrameFlow.Playback.Core.ItemRuntimeAction;
using Input = FrameFlow.Playback.Core.ItemRuntimeInput;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// Walks every state <see cref="ItemRuntimeProtocol"/> can reach, for each shape of item, playing the
/// shell: it performs each step's actions on a model of what the shell holds and runs, feeds back
/// every outcome an awaited action can have and every way a piece of work can end, and checks the
/// rules ADR-0086 decision 2 sets after every step.
/// </summary>
/// <remarks>
/// <para>
/// From each state the walk sends every command, the caller's cancellation of the command in
/// progress, an attach, a dispose, each outcome of the action under way, the end of each piece of
/// work the shell is running, completed, cancelled or faulted, and the first frame. A command or a
/// completion may arrive while an action is under way, as it may in a shell that does not queue
/// them. A run's work runs from the moment the shell is asked to start it, so a piece can end before
/// the start's outcome. The position clock is the model's: a command reads whether it is paused,
/// and once a run has played to its end the controller may freeze it between commands, as it does
/// at the end of the stream. So is the wallclock the runtime owns, which the core's actions start,
/// pause and resume with the position clock and which the controller's freeze leaves running. Time
/// passes between any two events, so a wallclock left running while the position clock stands still
/// reads ahead of it until the two are seated together again (#739). How far the item has got as a pause
/// reads it, and whether its run has shown a frame, are anything at all. In a still run the source may say
/// how its walk ended, and the pacer may answer the delivery it was asked for. In a run that plays the
/// pacer may answer the seek that asked for its first frame.
/// </para>
/// <para>
/// Steps multiply the states by the frame they count from, so they have two shapes of their own, with
/// and without audio. Those send fewer of the other commands: one rewind, one pause, a seek whose caller
/// waits only where frames may be kept, or before the first play without audio, and nothing about where a pause's
/// still run starts, all of which the other shapes cover. Their source has three frames, and the pacer answers
/// with the one that was asked for. In the shapes where every step is refused, one is sent too.
/// </para>
/// <para>
/// Once a run has started that keeps its frames, a step, and a seek whose caller waits, finds either all of the
/// source's or none, in both of those shapes. What a window of other frames answers is
/// <see cref="PausedFrameWindow"/>'s own, and tested there.
/// </para>
/// <para>
/// The model keeps its own account of what the checks read: whether the runtime is attached,
/// opened and has played, and what each command was sent with. The core's view is checked against
/// it, not used in place of it.
/// </para>
/// <para>
/// A state is visited once under its canonical key: the run number, the command's number and a
/// delivery's only label, and the machine compares them only for equality with the current ones, so
/// the key holds them relative to the current run, command and delivery. That covers every sequence that reaches a state,
/// of any length. From every state reached, a dispose followed by the end of whatever is still
/// running reaches a disposed runtime that owes nothing.
/// </para>
/// </remarks>
public sealed class ItemRuntimeProtocolWalkTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Start = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan End = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Clock = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Target = TimeSpan.FromSeconds(3);

    // Past the item's end when it has one, so the run it starts plays to the end of the source.
    private static readonly TimeSpan OtherTarget = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan PastTheEnd = TimeSpan.FromSeconds(12);

    // The frames of the source that is stepped. A seek between the last two shows one from inside an item
    // that ends between them.
    private static readonly TimeSpan[] Frames = [Target, TimeSpan.FromSeconds(4), OtherTarget];
    private static readonly TimeSpan BetweenFrames = TimeSpan.FromSeconds(5.5);

    // All of them, as one walk of the whole source keeps them.
    private static readonly PausedFrameWindow AllKept = Frames
        .Aggregate(PausedFrameWindow.Empty.BeginWalk(fromSourceStart: true), (w, f) => w.Offer(f, 1, long.MaxValue).Next)
        .End(runEnd: null);

    // What a pause may read: a clock before most runs' starts, one past the start of a run from the
    // target, one past the item's end, and a frame already shown.
    private static readonly ItemRunProgress[] Progresses =
    [
        new(Clock, ShownAt: null),
        new(TimeSpan.FromSeconds(4), ShownAt: null),
        new(TimeSpan.FromSeconds(7), ShownAt: null),
        new(TimeSpan.FromSeconds(4), ShownAt: TimeSpan.FromSeconds(4)),
    ];

    private static readonly Exception Boom = new InvalidOperationException("boom");

    // A fault from outside the run's work: the pacer's delivery, or an immediate action that threw.
    private static readonly Exception ItemBoom = new InvalidOperationException("item boom");

    private const string Shared =
        "A detached runtime touches neither the position clock nor the audio sink it shares with the item that is playing";
    private static readonly Exception Cancellation = new OperationCanceledException();

    private const ItemResources Media = ItemResources.Demux | ItemResources.Pipeline;

    private static readonly Dictionary<string, Shape> ShapesByName = new Shape[]
    {
        // A wallclock master with a pacer and an audio sink: every step of every path, and the
        // lateness-recovery walk that only a stop ends.
        new("audio and video", ItemRuntimeTranscript.AudioAndVideo, Attached: true, LatenessRecovery: true),
        new("video only", ItemResources.Clock | Media | ItemResources.VideoDecoder | ItemResources.Pacer, true, false),
        // The audio sink masters the clock, so the open frees the wallclock.
        new(
            "audio masters the video",
            Media | ItemResources.VideoDecoder | ItemResources.AudioDecoder | ItemResources.Pacer,
            true,
            false
        ),
        new("a source that cannot seek", ItemRuntimeTranscript.AudioAndVideo, true, false, CanSeek: false, KeepsStarts: false, Steps: true),
        new("audio only", Media | ItemResources.AudioDecoder, true, false, Steps: true),
        // No sink for any stream: a run is only its end of stream.
        new("nothing to play", ItemResources.Clock | Media, true, false, Steps: true),
        new("prepared ahead", ItemRuntimeTranscript.AudioAndVideo, Attached: false, LatenessRecovery: false, KeepsStarts: false, FewOnceAttached: true),
        new("stepping", ItemRuntimeTranscript.AudioAndVideo, true, false, KeepsStarts: false, Steps: true, OnlySteps: true),
        new(
            "stepping without audio",
            ItemResources.Clock | Media | ItemResources.VideoDecoder | ItemResources.Pacer,
            true,
            false,
            KeepsStarts: false,
            Steps: true,
            OnlySteps: true
        ),
    }.ToDictionary(s => s.Name);

    public static TheoryData<string> Shapes
    {
        get
        {
            var shapes = new TheoryData<string>();
            foreach (var name in ShapesByName.Keys)
                shapes.Add(name);
            return shapes;
        }
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void EveryReachableState_KeepsTheRuntimeRules(string shape)
    {
        var spec = ShapesByName[shape];
        var walk = Walk(spec);
        output.WriteLine($"{shape}: {walk.Count} states.");

        foreach (var node in walk)
        {
            Drain(spec, node, () => PathTo(spec, node));
            IgnoresWhatIsLate(node.State, () => PathTo(spec, node));
        }
    }

    [Fact]
    public void TheWalk_ReachesEveryStageAndEveryStatus()
    {
        var walk = Walk(ShapesByName["audio and video"]);

        Assert.Equal(
            Enum.GetValues<ItemCommandStage>().Where(s => s != ItemCommandStage.RepositionReadingFrame).Order(), // a step's
            walk.Select(n => n.State.Command?.Stage).OfType<ItemCommandStage>().Distinct().Order()
        );
        Assert.Equal(
            Enum.GetValues<ItemRunStatus>().Order(),
            walk.Where(n => n.State.Phase == ItemRuntimePhase.Open).Select(n => n.State.Status).Distinct().Order()
        );
        Assert.Equal(
            Enum.GetValues<ItemRuntimePhase>().Order(),
            walk.Select(n => n.State.Phase).Distinct().Order()
        );
        Assert.Contains(walk, n => n.State.Command?.Abandoned == true);
        Assert.Contains(walk, n => n.State.Command?.SettleHeld == true);
        Assert.Contains(walk, n => n.State.EndedBeforeStart != ItemWork.None);
        Assert.Contains(walk, n => n.State.DisposeRequested);
        Assert.Contains(walk, n => n.State.Faulted && n.State.Phase == ItemRuntimePhase.Open);
        Assert.Contains(walk, n => n.State.StopOwed);
        Assert.Contains(walk, n => n.State.Phase == ItemRuntimePhase.Disposing && n.State.Status == ItemRunStatus.Stopping);
        Assert.Contains(walk, n => n.Model.Gates && n.Model.Clock == ClockModel.Paused); // frozen at the end, not paused
        Assert.Contains(walk, n => n.Model.WallclockAhead && n.State.Command?.Reposition is { Relaunch: false }); // a hold after it

        Assert.Equal(
            Enum.GetValues<ItemGates>().Order(),
            walk.Select(n => n.State.Gates).Distinct().Order()
        );
        Assert.Equal(
            Enum.GetValues<ItemWalkAction>().Order(),
            walk.Select(n => n.State.WalkAction).Distinct().Order()
        );
        Assert.Contains(walk, n => n.State.Still is { Walk.FromSourceStart: true }); // the last walk back
        Assert.Contains(walk, n => n.State.Still is { EndedBeforeStart: not null });
        Assert.Contains(walk, n => n.State is { AudioBlocks: true, Still.AudioDropped: false }); // after the landing, or before the gates
        Assert.Contains(walk, n => n.State is { AudioBlocks: true, Still: null, Played: false, FirstFrameSeen: false, Command: null }); // a warm-up ended on it
        Assert.Contains(walk, n => n.State.Still is { AudioDropped: true, Delivery: null }); // rests on its frame without its audio
        Assert.Contains(walk, n => n.State is { Still.Delivery: null, OpenRequest: null, Status: ItemRunStatus.Running }); // resting on its frame
        Assert.Contains(walk, n => n.State.Still is not null && !n.State.Played);
        Assert.Contains(walk, n => n.State is { Still: null, RunEnd: ItemRunEnd.Owed, Command: { Stage: ItemCommandStage.ResumingAudio } }); // its end is raised by the resume
        Assert.Contains(walk, n => n.State is { Still: null, RunEnd: ItemRunEnd.Held, Command: null, Status: ItemRunStatus.Running }); // the resume was cut short
        Assert.Contains(walk, n => n.State is { Still: null, WalkAction: not ItemWalkAction.None, DisposeRequested: true });
        Assert.Contains(walk, n => n.State.Still is not null && n.Model.ForAPause);
        Assert.Contains(walk, n => n.State.Still is { GoingBack: true } && n.Model.ForAPause);

        Assert.Contains(walk, n => n.State is { FirstFrame: not null, Gates: ItemGates.Open, Command: null }); // plays, and has yet to show its frame
        Assert.Contains(walk, n => n.State is { FirstFrame: not null, Gates: ItemGates.Closed, Command: null }); // paused as the sink takes it
        Assert.Contains(walk, n => n.State is { Still: not null, OpenRequest: not null } && n.Model.ForAPause); // the request moved to the pause's run
        Assert.Contains(walk, n => n.State is { OpenRequest: not null, Status: ItemRunStatus.Idle, Command: null }); // cut short once committed
    }

    [Fact]
    public void TheWalk_ReachesEveryWayAStepGoes()
    {
        var walk = Walk(ShapesByName["stepping"]);
        var silent = Walk(ShapesByName["stepping without audio"]);

        foreach (var direction in Enum.GetValues<StepDirection>())
            Assert.Contains(walk, n => n.State.Command?.Reposition is { Bound: not null } r && r.Step == direction);
        Assert.Equal(
            Enum.GetValues<StillFrameBoundKind>().Order(),
            walk.Select(n => n.State.Still).Where(s => s is { Stepped: true }).Select(s => s!.Bound.Kind).Distinct().Order()
        );
        Assert.Contains(walk, n => n.State.Command is { Stage: ItemCommandStage.RepositionReadingFrame });
        Assert.Contains(walk, n => n.State.Command is { Stage: ItemCommandStage.EndingWalk, Deferred: Input.Step });
        Assert.Contains(walk, n => n.State.Still is { Stepped: true, GoingBack: true });
        Assert.Contains(walk, n => n.State.Still is { Stepped: true, Shown: true });
        Assert.Contains(walk, n => n.State.Still is { Stepped: true, Bound.Kind: StillFrameBoundKind.Covering, Delivery: not null }); // it goes on from a seek's
        Assert.Contains(walk, n => n.State is { Still: null, ShownFrame: not null, OpenRequest: null, Status: ItemRunStatus.Stopping }); // found nothing
        Assert.Contains(walk, n => n.State is { Still: null, Command: null, Status: ItemRunStatus.Stopped, ShownFrame: not null }); // cut short past its commit, or found nothing
        Assert.Contains(silent, n => n.State is { Still: null, Command: null, RunEnd: ItemRunEnd.Raised, Gates: ItemGates.Open } && n.Model.Stepped); // a play goes on over it
        Assert.DoesNotContain(walk, n => n.State.Gates == ItemGates.Open && n.Model.Stepped);

        // Over the kept frames.
        foreach (var reached in new[] { walk, silent })
        {
            Assert.Equal(
                Enum.GetValues<StillFrameBoundKind>().Order(),
                reached.Select(n => n.State.Still).Where(s => s is { Kept: not null }).Select(s => s!.Bound.Kind).Distinct().Order()
            );
            Assert.Contains(reached, n => n.State is { ReadsWindow: true, RunEnd: ItemRunEnd.Owed, Command: null }); // rests past its last frame
            Assert.Contains(reached, n => n.State is { ReadsWindow: true, DisposeRequested: true });
            Assert.Contains(reached, n => n.State is { Played: true, Still: { Kept: not null, Stepped: false, Shown: true } }); // a seek's
            Assert.Contains(reached, n => n.State is { ReadsWindow: true, Still: { Stepped: true, Fills: false, Bound.Kind: StillFrameBoundKind.Covering } }); // a step goes on from it
        }
    }

    // The two rules of where a pause's still run starts are told apart by who masters the clock.
    [Theory]
    [InlineData("audio and video", false)]
    [InlineData("video only", false)]
    [InlineData("audio masters the video", true)]
    public void AStillRunOfAPause_StartsPastItsRunsStart_OnlyWhereTheAudioMastersTheClock(string shape, bool expected)
    {
        var starts = Walk(ShapesByName[shape])
            .Where(n => n.Model.ForAPause && n.State.Still is not null)
            .Select(n => n.State.Still!.Target)
            .Distinct()
            .ToArray();

        Assert.NotEmpty(starts);
        Assert.Equal(expected, starts.Contains(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public void AStillRunOfAPause_IsNeverStarted_OnASourceThatCannotSeek() =>
        Assert.DoesNotContain(Walk(ShapesByName["a source that cannot seek"]), n => n.Model.ForAPause);

    // ── The walk ────────────────────────────────────────────────────────────

    /// <param name="KeepsStarts">
    /// Whether a state's key has where its run started. Only a pause before the first frame reads that.
    /// It multiplies the states, so two shapes go without: one never reads it, and in the other a pause
    /// goes back to the source's start, the rest of what follows being the same as in the first shape.
    /// </param>
    /// <param name="FewOnceAttached">
    /// Whether the walk sends few commands once the runtime is attached: one seek, whose caller does not
    /// wait, and one rewind. The shape that is attached on the way has every state twice over without that,
    /// and what follows the attach is the same as in the first shape.
    /// </param>
    /// <param name="Steps">Whether the walk sends steps.</param>
    /// <param name="OnlySteps">
    /// Whether it sends few of the other commands, to make room for them. With audio it seeks to one target,
    /// and the shape without audio has the other.
    /// </param>
    private sealed record Shape(
        string Name,
        ItemResources Resources,
        bool Attached,
        bool LatenessRecovery,
        bool CanSeek = true,
        bool KeepsStarts = true,
        bool FewOnceAttached = false,
        bool Steps = false,
        bool OnlySteps = false
    )
    {
        public bool HasAudio => (Resources & ItemResources.AudioDecoder) != 0;

        public bool HasVideo => (Resources & ItemResources.VideoDecoder) != 0;

        public bool HasPacer => (Resources & ItemResources.Pacer) != 0;
    }

    private enum ClockModel
    {
        Stopped,
        Running,
        Paused,
    }

    private enum AudioModel
    {
        Inactive,

        /// <summary>Activated: it plays what reaches it through the gates, and nothing has yet.</summary>
        Primed,

        /// <summary>Playing what it holds.</summary>
        Playing,

        /// <summary>Paused, holding what it was given.</summary>
        Paused,
    }

    /// <summary>What the walk does next: step an input, or freeze the position clock.</summary>
    private abstract record Event;

    private sealed record Feed(Input Input) : Event
    {
        public override string ToString() => Input.ToString();
    }

    /// <summary>The controller pauses the position clock itself, as it does at the end of the stream.</summary>
    private sealed record FreezeClock : Event;

    /// <summary>A command the shell owes an answer, and what it was sent with.</summary>
    /// <param name="Id">Its number.</param>
    /// <param name="Kind">Which command.</param>
    /// <param name="Target">Where it positions, if it does: a seek's target, a rewind's position, an open's start, where the clock stood for a play or a warm-up, and where a pause's still run is due.</param>
    /// <param name="PlaysOn">Whether it was sent to a runtime that had played, with the clock running.</param>
    /// <param name="Cancelled">Whether its caller has cancelled it.</param>
    /// <param name="Direction">Which way a step goes. Its target is where the clock stood.</param>
    /// <param name="Fills">Whether the frames of a still run it starts are kept.</param>
    private sealed record Owed(
        int Id,
        ItemCommandKind Kind,
        TimeSpan? Target,
        bool PlaysOn,
        bool Cancelled,
        StepDirection Direction = default,
        bool Fills = false
    );

    /// <summary>What the shell holds and runs once it has done the work so far.</summary>
    private sealed record Model
    {
        /// <summary>The pieces of work started and not ended.</summary>
        public ItemWork Working { get; init; }

        /// <summary>The run they belong to.</summary>
        public int WorkRun { get; init; }

        /// <summary>The run started and not cancelled.</summary>
        public int? Live { get; init; }

        /// <summary>What is allocated and not freed: the wallclock from construction on.</summary>
        public ItemResources Alive { get; init; } = ItemResources.Clock;

        /// <summary>The command issued and not completed.</summary>
        public Owed? Outstanding { get; init; }

        /// <summary>The action under way, whose outcome the walk feeds back.</summary>
        public Action? Awaiting { get; init; }

        /// <summary>Both gates are open.</summary>
        public bool Gates { get; init; }

        /// <summary>The video's gate alone is open, over a pacer that is paused.</summary>
        public bool StillGates { get; init; }

        /// <summary>The audio's gate releases what reaches it.</summary>
        public bool AudioReleased { get; init; }

        /// <summary>The pump of the run started last has waited on the audio, if it is a still one.</summary>
        public bool AudioBlocks { get; init; }

        /// <summary>The run started last is a still one, and no play has gone on over it.</summary>
        public bool StillRun { get; init; }

        /// <summary>The run started last was started still, so its pump says when it waits on the audio.</summary>
        public bool StartedStill { get; init; }

        /// <summary>The sink has the frame that run was started for.</summary>
        public bool Shown { get; init; }

        /// <summary>
        /// The time of the frame on screen, which a step counts from: none since the item was positioned
        /// anywhere but by a step.
        /// </summary>
        public TimeSpan? Frame { get; init; }

        /// <summary>The frame the reposition under way, or the still run started last, is for.</summary>
        public StillFrameBound? Wanted { get; init; }

        /// <summary>A step started the run started last, or is about to, or has asked it for another frame.</summary>
        public bool Stepped { get; init; }

        /// <summary>That run reads the frames that are kept, so the decoders are as the run before left them.</summary>
        public bool ReadsKept { get; init; }

        /// <summary>A run that keeps its frames has started, and nothing has dropped them since.</summary>
        public bool Keeps { get; init; }

        /// <summary>That run's end is not raised as it comes: no play has opened the gates over it yet.</summary>
        public bool HoldsEnd { get; init; }

        /// <summary>That run has played to its end, and the end has not been raised.</summary>
        public bool EndHeld { get; init; }

        /// <summary>The run started last, or a still run it went back from, was started by a pause.</summary>
        public bool ForAPause { get; init; }

        /// <summary>
        /// The item is where the open or a reposition put it: no run has started from there, and no
        /// reposition has begun to leave it.
        /// </summary>
        public bool Positioned { get; init; } = true;

        /// <summary>Where the run started last started, or the next one will.</summary>
        public TimeSpan RunStart { get; init; }

        /// <summary>Where the item's runs stop, from the open or a rewind.</summary>
        public TimeSpan? ItemEnd { get; init; }

        /// <summary>The source of that run has said how its walk ended, or has released a frame.</summary>
        public bool WalkEnded { get; init; }

        /// <summary>The delivery asked of the pacer and neither answered nor retired.</summary>
        public long? Delivery { get; init; }

        /// <summary>The seek that is owed an answer about its frame.</summary>
        public int? Request { get; init; }

        /// <summary>
        /// What the pacer of a run that plays was asked to answer with its first frame, neither answered
        /// nor retired.
        /// </summary>
        public long? FirstPresent { get; init; }

        /// <summary>The position clock.</summary>
        public ClockModel Clock { get; init; }

        /// <summary>The wallclock the runtime owns, while it owns one. The controller never touches it.</summary>
        public ClockModel Wallclock { get; init; }

        /// <summary>
        /// The wallclock has run while the position clock stood still since the shell last seated the
        /// two together, so it reads ahead of it (#739).
        /// </summary>
        public bool WallclockAhead { get; init; }

        public AudioModel Audio { get; init; }

        /// <summary>No run has started on the decoders since the open, or since they were reset.</summary>
        public bool Clean { get; init; } = true;

        /// <summary>The live run has raised its end of stream.</summary>
        public bool EndRaised { get; init; }

        /// <summary>The live run holds its destination frame for a settle.</summary>
        public bool SettleOwed { get; init; }

        public bool DisposeCompleted { get; init; }

        /// <summary>The teardown has said it let go of what the runtime shares (#780).</summary>
        public bool SharedReleased { get; init; }

        /// <summary>The runtime acts on the shared clock and sink: from construction, or since its attach.</summary>
        public bool Attached { get; init; }

        /// <summary>An open has succeeded.</summary>
        public bool Opened { get; init; }

        /// <summary>A play of the opened runtime has completed.</summary>
        public bool Played { get; init; }

        /// <summary>The decoder has signalled its first frame, which it does once.</summary>
        public bool FirstFrame { get; init; }

        /// <summary>The item's fault has been reported to its owner (#824).</summary>
        public bool Faulted { get; init; }

        /// <summary>Where a detached runtime's clocks were last seated, for its attach.</summary>
        public TimeSpan DetachedSeat { get; init; }
    }

    private sealed record Node(ItemRuntimeState State, Model Model);

    // Cached constant events reused across every visited state to avoid per-node allocations.
    private const int Fresh = 2;
    private static readonly Event InitZero = new Feed(new Input.Initialize(Fresh, TimeSpan.Zero, null));
    private static readonly Event InitRange = new Feed(new Input.Initialize(Fresh, Start, End));
    private static readonly Event WarmUpEv = new Feed(new Input.WarmUp(Fresh, Clock));
    private static readonly Event PlayRunning = new Feed(new Input.Play(Fresh, Clock, ClockPaused: false));
    private static readonly Event PlayPaused = new Feed(new Input.Play(Fresh, Clock, ClockPaused: true));
    private static readonly Event AttachEv = new Feed(new Input.Attach());
    private static readonly Event DisposeEv = new Feed(new Input.Dispose());
    private static readonly Event FaultedEv = new Feed(new Input.Faulted(ItemBoom));
    private static readonly Event FreezeEv = new FreezeClock();
    private static readonly Event PerformedOk = new Feed(new Input.Performed(ItemActionOutcome.Ok));
    private static readonly Event PerformedFailed = new Feed(new Input.Performed(ItemActionOutcome.Failed, Boom));
    private static readonly Event PerformedCancelled = new Feed(new Input.Performed(ItemActionOutcome.Cancelled, Cancellation));
    private static readonly Event FirstFrameEv = new Feed(new Input.FirstFrameDecoded());
    private static readonly Event SeekTargetRunning = new Feed(new Input.Seek(Fresh, Target, ClockPaused: false));
    private static readonly Event SeekTargetPaused = new Feed(new Input.Seek(Fresh, Target, ClockPaused: true));
    private static readonly Event SeekOtherRunning = new Feed(new Input.Seek(Fresh, OtherTarget, ClockPaused: false));
    private static readonly Event SeekOtherPaused = new Feed(new Input.Seek(Fresh, OtherTarget, ClockPaused: true));
    private static readonly Event SeekTargetWantsFrame = new Feed(new Input.Seek(Fresh, Target, ClockPaused: false, WantsFrame: true));
    private static readonly Event RewindEndRunning = new Feed(new Input.Rewind(Fresh, TimeSpan.Zero, End, ClockPaused: false));
    private static readonly Event RewindEndPaused = new Feed(new Input.Rewind(Fresh, TimeSpan.Zero, End, ClockPaused: true));
    private static readonly Event RewindOpenRunning = new Feed(new Input.Rewind(Fresh, TimeSpan.Zero, null, ClockPaused: false));
    private static readonly Event RewindOpenPaused = new Feed(new Input.Rewind(Fresh, TimeSpan.Zero, null, ClockPaused: true));
    private static readonly Event RewindPastRunning = new Feed(new Input.Rewind(Fresh, PastTheEnd, null, ClockPaused: false));
    private static readonly Event RewindPastPaused = new Feed(new Input.Rewind(Fresh, PastTheEnd, null, ClockPaused: true));
    private static readonly Event PauseLast = new Feed(new Input.Pause(Fresh, Progresses[^1]));
    private static readonly Event PauseFirst = new Feed(new Input.Pause(Fresh, Progresses[0]));
    private static readonly Event[] AllPauseEvents = [.. Progresses.Select(p => new Feed(new Input.Pause(Fresh, p)))];
    private static readonly Event[] PauseAudioOkEvents = [.. Progresses.Select(p => new Feed(new Input.Performed(ItemActionOutcome.Ok) { Progress = p }))];
    private static readonly Event StepFwdNullRunning = new Feed(new Input.Step(Fresh, StepDirection.Forward, Clock, ClockPaused: false) { Window = null });
    private static readonly Event StepFwdNullPaused = new Feed(new Input.Step(Fresh, StepDirection.Forward, Clock, ClockPaused: true) { Window = null });
    private static readonly Event StepBwdNullRunning = new Feed(new Input.Step(Fresh, StepDirection.Backward, Clock, ClockPaused: false) { Window = null });
    private static readonly Event StepBwdNullPaused = new Feed(new Input.Step(Fresh, StepDirection.Backward, Clock, ClockPaused: true) { Window = null });
    private static readonly Event StepFwdKeptRunning = new Feed(new Input.Step(Fresh, StepDirection.Forward, Clock, ClockPaused: false) { Window = AllKept });
    private static readonly Event StepFwdKeptPaused = new Feed(new Input.Step(Fresh, StepDirection.Forward, Clock, ClockPaused: true) { Window = AllKept });
    private static readonly Event StepBwdKeptRunning = new Feed(new Input.Step(Fresh, StepDirection.Backward, Clock, ClockPaused: false) { Window = AllKept });
    private static readonly Event StepBwdKeptPaused = new Feed(new Input.Step(Fresh, StepDirection.Backward, Clock, ClockPaused: true) { Window = AllKept });
    private static readonly Event[] ReadShownNullWindow =
    [
        new Feed(new Input.Performed(ItemActionOutcome.Ok) { Progress = new ItemRunProgress(Clock, null), Window = null }),
        new Feed(new Input.Performed(ItemActionOutcome.Ok) { Progress = new ItemRunProgress(Clock, Frames[1]), Window = null }),
    ];
    private static readonly Event[] ReadShownAllKept =
    [
        new Feed(new Input.Performed(ItemActionOutcome.Ok) { Progress = new ItemRunProgress(Clock, null), Window = AllKept }),
        new Feed(new Input.Performed(ItemActionOutcome.Ok) { Progress = new ItemRunProgress(Clock, Frames[1]), Window = AllKept }),
    ];
    private static readonly ItemWork[] AllWork = [ItemWork.Pump, ItemWork.Graph, ItemWork.Recovery, ItemWork.EmptyEnd];

    // Shapes read by multiple tests are cached; single-use shapes are walked once and released for GC.
    private static readonly HashSet<string> CachedShapes =
    [
        "audio and video",
        "video only",
        "audio masters the video",
        "a source that cannot seek",
        "stepping",
        "stepping without audio",
    ];

    private static readonly ConcurrentDictionary<string, Lazy<HashSet<Node>>> Walks = new();

    private static HashSet<Node> Walk(Shape shape) =>
        CachedShapes.Contains(shape.Name)
            ? Walks.GetOrAdd(shape.Name, _ => new(() => WalkOf(shape))).Value
            : WalkOf(shape);

    // Breadth first, each canonical state once. Parent/event chains are omitted in the hot set
    // and reconstructed only on assertion failure via PathTo.
    private static HashSet<Node> WalkOf(Shape shape)
    {
        var root = new Node(
            ItemRuntimeState.Initial(shape.Attached, shape.LatenessRecovery),
            new Model { Attached = shape.Attached }
        );
        var seen = new HashSet<Node> { root };
        var queue = new Queue<Node>([root]);
        while (queue.TryDequeue(out var node))
        {
            foreach (var e in Events(shape, node))
            {
                var next = Canonical(shape, Apply(shape, node, e, () => PathTo(shape, node)));
                if (seen.Add(next))
                    queue.Enqueue(next);
            }
        }

        return seen;
    }

    private static string PathTo(Shape shape, Node target)
    {
        var root = new Node(
            ItemRuntimeState.Initial(shape.Attached, shape.LatenessRecovery),
            new Model { Attached = shape.Attached }
        );
        if (target == root)
            return "After []";

        var seen = new Dictionary<Node, (Node? Parent, Event? Event)> { [root] = (null, null) };
        var queue = new Queue<Node>([root]);
        while (queue.TryDequeue(out var node))
        {
            foreach (var e in Events(shape, node))
            {
                var next = Canonical(shape, Apply(shape, node, e, static () => "<reconstructing path>"));
                if (seen.TryAdd(next, (node, e)))
                {
                    if (next == target)
                    {
                        var events = new List<string>();
                        for (var at = target; seen[at] is (Node parent, Event ev); at = parent)
                            events.Add(ev.ToString());
                        events.Reverse();
                        return $"After [{string.Join(", ", events)}]";
                    }
                    queue.Enqueue(next);
                }
            }
        }

        return "After [<unreachable>]";
    }

    // Holds the run numbers relative to the current run and the command's number as 1. Each check
    // compares them only with the current ones, so the renumbered state checks the same. The item's
    // start is left out: the core only hands it to a still run's selection.
    private static Node Canonical(Shape shape, Node node)
    {
        var (state, model) = node;
        var shift = state.Run;

        // Where a run that has been stopped started is not read again.
        var start =
            !shape.KeepsStarts || state.Status is ItemRunStatus.Stopping or ItemRunStatus.Stopped
                ? TimeSpan.Zero
                : state.RunStart;
        return new Node(
            state with
            {
                Run = 0,
                ItemStart = TimeSpan.Zero,
                RunStart = start,
                Command = state.Command is { } c
                    ? c with
                    {
                        Id = 1,
                        Deferred = c.Deferred is { } d ? d with { Command = 1 } : null,
                        Window = state.Status == ItemRunStatus.Idle ? c.Window : null, // read again otherwise
                        Progress = c.Stage == ItemCommandStage.PausingAudio ? c.Progress : default, // read nowhere else
                    }
                    : null,
                OpenRequest = RequestOf(state.OpenRequest),
                LastDelivery = 1,
                FrameCounts = PausedFrameCounts.Zero, // the diagnostics' alone
                ReadsWindow = state.ReadsWindow && (state.Status == ItemRunStatus.Running || state.IsStartingRun),
                FirstFrame = DeliveryOf(state.FirstFrame),
                Still = state.Still is { } still ? still with { Delivery = DeliveryOf(still.Delivery) } : null,
            },
            model with
            {
                StillRun = model.StillRun && (model.Working != ItemWork.None || model.Live is not null),
                StartedStill = model.StartedStill && (model.Working != ItemWork.None || model.Live is not null),
                Shown = model.Shown && model.Live is not null,
                Wanted = model.Outstanding is null && state.Still is null ? null : model.Wanted,
                Stepped = model.Stepped && (model.Live is not null || state.Still is not null || model.Outstanding is { Kind: ItemCommandKind.Step }),
                ReadsKept = model.ReadsKept && model.Live is not null,
                HoldsEnd = model.HoldsEnd && model.Live is not null,
                ForAPause = model.ForAPause && state.Still is not null,
                RunStart = start,
                AudioBlocks = model.AudioBlocks && (model.StartedStill || !model.Played) && (model.Working != ItemWork.None || model.Live is not null),
                WalkEnded = model.WalkEnded && model.StillRun && (model.Working != ItemWork.None || model.Live is not null),
                Delivery = DeliveryOf(model.Delivery),
                Request = RequestOf(model.Request),
                FirstPresent = DeliveryOf(model.FirstPresent),
                WorkRun = model.Working == ItemWork.None ? 0 : model.WorkRun - shift,
                Live = model.Live - shift,
                Outstanding = model.Outstanding is { } owed ? owed with { Id = owed.Id == state.Command?.Id ? 1 : -1 } : null,
                Awaiting = model.Awaiting is Action.StartRun starts
                    ? starts with
                    {
                        Run = starts.Run - shift,
                        Still = starts.Still is { } selects ? selects with { ItemStart = null } : null,
                    }
                    : model.Awaiting,
            }
        );

        // The seek's own number while it is in progress, and one no command has after it.
        int? RequestOf(int? request) =>
            request is null ? null
            : request == state.Command?.Id ? 1
            : 0;

        // The outstanding delivery is always the last one asked for.
        long? DeliveryOf(long? delivery) =>
            delivery is null ? null
            : delivery == state.LastDelivery ? 1
            : -1;
    }

    private static IEnumerable<Event> Events(Shape shape, Node node)
    {
        var (state, model) = node;

        // The in-progress command is 1 in a canonical state, so a new one is 2. The shell reads
        // whether the clock is paused when a command arrives.
        var paused = model.Clock == ClockModel.Paused;
        yield return InitZero;
        yield return InitRange;
        yield return WarmUpEv;
        yield return paused ? PlayPaused : PlayRunning;
        if (shape.Steps)
        {
            // Over any other run, the window is read again once that run has ended.
            yield return paused ? StepFwdNullPaused : StepFwdNullRunning;
            yield return paused ? StepBwdNullPaused : StepBwdNullRunning;
            if (model.Keeps && (state.Status == ItemRunStatus.Idle || state.ReadsWindow))
            {
                yield return paused ? StepFwdKeptPaused : StepFwdKeptRunning;
                yield return paused ? StepBwdKeptPaused : StepBwdKeptRunning;
            }
        }
        if (shape.OnlySteps)
        {
            yield return PauseLast;
            yield return new Feed(new Input.Seek(Fresh, BetweenFrames, paused, WantsFrame: !shape.HasAudio && !model.Played));
            if (model.Keeps && (paused || !model.Played))
                yield return new Feed(new Input.Seek(Fresh, BetweenFrames, paused, WantsFrame: true));
            if (!shape.HasAudio)
                yield return paused ? SeekOtherPaused : SeekOtherRunning;
            yield return paused ? RewindOpenPaused : RewindOpenRunning;
        }
        else if (shape.FewOnceAttached && model.Attached)
        {
            yield return PauseFirst;
            yield return paused ? SeekTargetPaused : SeekTargetRunning;
            yield return paused ? RewindEndPaused : RewindEndRunning;
        }
        else
        {
            if (shape.HasAudio)
                yield return PauseFirst;
            else
                foreach (var p in AllPauseEvents)
                    yield return p;
            yield return paused ? SeekTargetPaused : SeekTargetRunning;
            yield return paused ? SeekOtherPaused : SeekOtherRunning;

            // Every seek that holds asks for its frame, so a caller that waits changes only one that plays on, and
            // whether the frames of one that holds are kept, which the shapes that step cover.
            if (!paused && model.Played)
                yield return SeekTargetWantsFrame;
            yield return paused ? RewindEndPaused : RewindEndRunning;
            yield return paused ? RewindOpenPaused : RewindOpenRunning;
            yield return paused ? RewindPastPaused : RewindPastRunning;
        }

        if (model.Outstanding is { } owed)
            yield return new Feed(new Input.CallerCancelled(owed.Id));
        yield return AttachEv;
        yield return DisposeEv;
        yield return FaultedEv;

        // At the end of the stream, between commands.
        if (model.Outstanding is null && model.Clock == ClockModel.Running && model.EndRaised)
            yield return FreezeEv;

        switch (model.Awaiting)
        {
            case Action.Open:
                yield return new Feed(new Input.Opened(shape.Resources, Duration, shape.HasVideo, shape.CanSeek));
                break;
            case Action.PauseAudio when state.Command is { Stage: ItemCommandStage.PausingAudio }:
                if (shape.OnlySteps)
                    yield return PauseAudioOkEvents[^1];
                else
                    foreach (var p in PauseAudioOkEvents)
                        yield return p;
                break;
            case Action.ReadShownFrame:
                // A run that plays may have shown any frame by then, or none.
                foreach (var e in ReadShownNullWindow)
                    yield return e;
                if (model.Keeps)
                    foreach (var e in ReadShownAllKept)
                        yield return e;
                break;
            case not null:
                yield return PerformedOk;
                break;
        }

        // A start that fails starts nothing, so it cannot fail once a piece of its run has ended.
        if (model.Awaiting is not null && !(model.Awaiting is Action.StartRun start && model.Working != start.Work))
        {
            yield return PerformedFailed;
            yield return PerformedCancelled;
        }

        foreach (var work in AllWork)
        {
            if ((model.Working & work) == 0)
                continue;
            yield return new Feed(new Input.WorkEnded(model.WorkRun, work, ItemWorkEnding.Completed));
            yield return new Feed(new Input.WorkEnded(model.WorkRun, work, ItemWorkEnding.Cancelled));
            yield return new Feed(new Input.WorkEnded(model.WorkRun, work, ItemWorkEnding.Faulted, Boom));
        }

        if (!model.FirstFrame && shape.HasVideo && (model.Working & ItemWork.Graph) != 0)
            yield return FirstFrameEv;

        // The source says once how its walk ended, before its graph does, and that may be before the
        // start's outcome or after the run was cancelled. One that reads the kept frames has no walk.
        if (model is { StillRun: true, WalkEnded: false, ReadsKept: false } && (model.Working & ItemWork.Graph) != 0)
        {
            yield return new Feed(new Input.StillWalkEnded(model.WorkRun, StillFrameOutcome.None, OnlyUntimed: false));
            yield return new Feed(new Input.StillWalkEnded(model.WorkRun, StillFrameOutcome.BeganTooLate, OnlyUntimed: false));
        }

        // The audio may block the video at any time while the pump runs, in a stopped run too, and so may
        // that of a run a play has gone on over. For any other run it matters to a warm-up alone, and only
        // that is walked.
        var mayEndAWarmUp = model is { FirstFrame: false, Outstanding.Kind: ItemCommandKind.WarmUp };
        if (!model.AudioBlocks && (model.StartedStill || mayEndAWarmUp) && shape.HasAudio && (model.Working & ItemWork.Pump) != 0)
            yield return new Feed(new Input.AudioBlocks(model.WorkRun));

        if ((model.Delivery ?? model.FirstPresent) is { } delivery)
        {
            if (!shape.OnlySteps || model.Delivery is null)
                yield return new Feed(new Input.StillFrameAnswered(delivery, StillFrameLanding.Shown(Target)));
            else if (FrameFor(model) is { } frame)
                yield return new Feed(new Input.StillFrameAnswered(delivery, StillFrameLanding.Shown(frame)));
            yield return new Feed(new Input.StillFrameAnswered(delivery, StillFrameLanding.None));
            yield return new Feed(new Input.StillFrameAnswered(delivery, StillFrameLanding.Failed(Boom)));
        }
    }

    // The frame the still run is asked for: the next after the one shown, once it has shown one.
    private static TimeSpan? FrameFor(Model model)
    {
        var bound = model.WalkEnded ? StillFrameBound.After(model.Frame!.Value) : model.Wanted!.Value;
        var found = bound.Kind switch
        {
            StillFrameBoundKind.Before => Frames.Where(f => f < bound.Time).Select(f => (TimeSpan?)f).LastOrDefault(),
            StillFrameBoundKind.After => Frames.Where(f => f > bound.Time).Select(f => (TimeSpan?)f).FirstOrDefault(),
            _ => Frames.Where(f => f <= bound.Time).DefaultIfEmpty(Frames[0]).Last(),
        };
        return EndOf(model, model.Wanted!.Value.Time) is { } end && found >= end ? null : found;
    }

    // Where a run of the item from there stops: at the item's end when it starts before it.
    private static TimeSpan? EndOf(Model model, TimeSpan start) => start < model.ItemEnd ? model.ItemEnd : null;

    // The frame a step is for, from the one on screen.
    private static StillFrameBound WantedBy(Owed step, TimeSpan? shown) =>
        shown is not { } from ? StillFrameBound.Covering(step.Target!.Value)
        : step.Direction == StepDirection.Forward ? StillFrameBound.After(from)
        : StillFrameBound.Before(from);

    private static IEnumerable<ItemWork> Pieces(ItemWork work) =>
        new[] { ItemWork.Pump, ItemWork.Graph, ItemWork.Recovery, ItemWork.EmptyEnd }.Where(w => (work & w) != 0);

    // From any state, a dispose and the end of whatever runs reaches a disposed runtime that owes
    // nothing: no state is stuck, and every command and the dispose complete.
    private static void Drain(Shape shape, Node node, Func<string> path)
    {
        var at = Apply(shape, node, new Feed(new Input.Dispose()), path);
        for (var step = 0; step < 32 && at.State.Phase != ItemRuntimePhase.Disposed; step++)
        {
            Input? next = at.Model switch
            {
                { Awaiting: Action.Open } => new Input.Opened(shape.Resources, Duration, shape.HasVideo, shape.CanSeek),
                { Awaiting: not null } => new Input.Performed(ItemActionOutcome.Ok),
                { Working: not ItemWork.None } m => new Input.WorkEnded(m.WorkRun, Pieces(m.Working).First(), ItemWorkEnding.Cancelled),
                _ => null,
            };
            if (next is null)
                break;
            at = Apply(shape, at, new Feed(next), path);
        }

        if (at.State.Phase != ItemRuntimePhase.Disposed)
            Assert.Fail($"A dispose never finished. {path()}, then a dispose: now {at.State}, shell {at.Model}.");
    }

    // What an earlier still run's source or pacer still had to say changes nothing.
    private static void IgnoresWhatIsLate(ItemRuntimeState state, Func<string> path)
    {
        CheckLate(state, new Input.StillFrameAnswered(state.LastDelivery - 1, StillFrameLanding.Shown(Target)), path);
        CheckLate(state, new Input.StillFrameAnswered(state.LastDelivery - 1, StillFrameLanding.Failed(Boom)), path);
        CheckLate(state, new Input.StillWalkEnded(state.Run - 1, StillFrameOutcome.None, OnlyUntimed: false), path);
        CheckLate(state, new Input.StillWalkEnded(state.Run - 1, StillFrameOutcome.BeganTooLate, OnlyUntimed: false), path);
        CheckLate(state, new Input.AudioBlocks(state.Run - 1), path);

        static void CheckLate(ItemRuntimeState state, Input input, Func<string> path)
        {
            var (after, step) = ItemRuntimeProtocol.Step(state, input);
            if (after != state || !step.Actions.IsEmpty || step.Awaited is not null)
                Assert.Fail($"{input} changed something. {path()}: {state} became {after}.");
        }
    }

    // ── The shell, and the checks ───────────────────────────────────────────

    // Performs one event on the model, checking each action as it goes and the state both sides
    // arrive at. Returns the state and the model after it.
    private static Node Apply(Shape shape, Node node, Event e, Func<string> path)
    {
        if (e is FreezeClock)
            return node with { Model = Elapse(node.Model with { Clock = ClockModel.Paused }) };

        var input = ((Feed)e).Input;
        var (before, model) = node;
        var (after, step) = ItemRuntimeProtocol.Step(before, input);
        var m = model;

        // Built only on a failure.
        void Ensure(bool ok, string what)
        {
            if (!ok)
            {
                Assert.Fail(
                    $"{what}. {path()} ({shape.Name}): {input} from {before} gave "
                        + $"[{string.Join(", ", step.Actions)}] then {step.Awaited?.ToString() ?? "nothing"}, "
                        + $"now {after}; shell was {model}."
                );
            }
        }

        // The commands the shell owes an answer: the one in progress, and a new one.
        var owed = new Dictionary<int, Owed>();
        if (m.Outstanding is { } outstanding)
            owed[outstanding.Id] = outstanding;
        var newCommand = input as Input.CommandInput;
        if (newCommand is not null)
        {
            Ensure(!owed.ContainsKey(newCommand.Command), "The walk numbers each command afresh");
            owed[newCommand.Command] = Owe(newCommand, m);
        }
        var completed = new List<(Owed Command, ItemCommandResult Result)>();

        // The requests for a frame it owes an answer: the open one, that of a paused seek that is not
        // refused, and that of any seek whose caller waits for its frame.
        var requests = new HashSet<int>();
        if (m.Request is { } open)
            requests.Add(open);
        var accepted =
            newCommand is not null
            && before is { DisposeRequested: false, Phase: not (ItemRuntimePhase.Disposing or ItemRuntimePhase.Disposed) }
            && before.Command is not { IsWaiting: false };
        if (
            input is Input.Seek asking
            && (asking.WantsFrame || (accepted && before.Phase == ItemRuntimePhase.Open && !owed[asking.Command].PlaysOn))
        )
            requests.Add(asking.Command);

        // A step is refused, or finds a frame that has not landed, and then changes nothing.
        // [[frame-step-adr/D9]]
        StillFrameLanding? turnedAway = null;
        if (input is Input.Step stepping)
        {
            requests.Add(stepping.Command);
            if (before is { DisposeRequested: false, Phase: not (ItemRuntimePhase.Disposing or ItemRuntimePhase.Disposed) })
            {
                var steppable =
                    before.Phase == ItemRuntimePhase.Open
                    && m is { Attached: true, Faulted: false }
                    && shape is { HasVideo: true, HasPacer: true }
                    && !owed[stepping.Command].PlaysOn;
                turnedAway =
                    !steppable ? StillFrameLanding.Refused(ItemRefusal.CannotStep)
                    : !shape.CanSeek ? StillFrameLanding.Refused(ItemRefusal.CannotSeek)
                    : m.Request is not null
                    || m.Delivery is not null
                    || before.Still is { GoingBack: true }
                    || (m.Outstanding is { } earlier && !(earlier.Kind == ItemCommandKind.WarmUp && before.Command is { IsWaiting: true }))
                        ? StillFrameLanding.Busy
                    : null;
            }
            accepted &= turnedAway is null;
            if (turnedAway is { } answer)
            {
                Ensure(
                    after == before
                        && step.Awaited is null
                        && step.Actions.SequenceEqual(
                            [new Action.CompleteCommand(stepping.Command, ItemCommandResult.Ok), new Action.LandStillFrame(stepping.Command, answer)]
                        ),
                    "A step that cannot be done, or that finds a frame still to land, is told so and changes nothing"
                );
            }
        }

        // What the kept frames say to a step that has to know: one over a run that reads them, and one that has
        // just learned which frame it counts from. [[frame-cache-adr/D2]]
        PausedFrameAnswer Kept(PausedFrameWindow? window, StillFrameBound wanted) =>
            window?.Ask(wanted, null, EndOf(m, wanted.Time)) ?? default;
        var saysNone = false;

        // A forward step over a still run that has shown a frame asks it for the next, unless the item's end
        // is past the frame and the run would not stop there. [[frame-step-adr/D9]]
        var stepsOn =
            accepted
            && input is Input.Step { Direction: StepDirection.Forward }
            && m is { StillRun: true, Shown: true, Live: not null, Frame: { } onScreen }
            && EndOf(m, m.Wanted!.Value.Time) == EndOf(m, onScreen);

        // One that reads the kept frames is asked only for a frame they have. [[frame-cache-adr/D3]]
        if (stepsOn && m.ReadsKept)
        {
            var next = Kept(((Input.Step)input).Window, StillFrameBound.After(m.Frame!.Value)).Kind;
            stepsOn = next == PausedFrameAnswerKind.Hit;
            saysNone = next == PausedFrameAnswerKind.None;
            Ensure(
                !saysNone
                    || (
                        after with { FrameCounts = before.FrameCounts } == before
                        && step.Awaited is null
                        && step.Actions.SequenceEqual(
                            [
                                new Action.CompleteCommand(newCommand!.Command, ItemCommandResult.Ok),
                                new Action.LandStillFrame(newCommand.Command, StillFrameLanding.None),
                            ]
                        )
                    ),
                "A step past the last of the kept frames, which is the last there is, is told so and leaves the run"
            );
        }
        Ensure(
            !stepsOn
                || (
                    step.Awaited is null
                    && after.Command is null
                    && after.Run == before.Run
                    && !step.Actions.Any(a => a is Action.CancelRun)
                    && step.Actions.Any(a => a is Action.RequestStillFrame { Request.After: { } past } && past == m.Frame)
                ),
            "A forward step over a still run that has shown a frame asks it for the next one, with no seek"
        );

        // What the input itself tells the shell.
        var faultFed = false;
        var endOfStreamDue = false;
        var attachDue = false;
        switch (input)
        {
            case Input.Opened opened:
                m = m with { Awaiting = null, Alive = opened.Resources, Opened = true };
                break;
            case Input.Performed performed:
                var awaitedBefore = m.Awaiting!;
                m = m with { Awaiting = null };
                m = performed.Outcome == ItemActionOutcome.Ok ? Succeeded(m, awaitedBefore) : Failed(m, awaitedBefore);
                if (
                    awaitedBefore is Action.ReadShownFrame
                    && model.Outstanding is { Kind: ItemCommandKind.Step, Cancelled: false }
                    && !before.DisposeRequested
                )
                    m = m with { Frame = performed.Progress?.ShownAt ?? m.Frame };
                break;
            case Input.WorkEnded ended:
                // The end of stream of a live run that played to its end, which nothing has stopped,
                // of an item that has not faulted.
                var reachedItsEnd =
                    ended.Ending == ItemWorkEnding.Completed
                    && ended.Work is ItemWork.Graph or ItemWork.EmptyEnd
                    && m.Live == ended.Run
                    && !m.Faulted;
                endOfStreamDue = reachedItsEnd && !m.HoldsEnd; // held: the player is paused on a frame of it
                m = m with { Working = m.Working & ~ended.Work, EndHeld = m.EndHeld || (reachedItsEnd && m.HoldsEnd) };

                // A recovery walk's fault is reported each time; the item's, once.
                faultFed = ended.Ending == ItemWorkEnding.Faulted && (ended.Work == ItemWork.Recovery || !m.Faulted);
                break;
            case Input.Faulted:
                faultFed = !m.Faulted && before.Phase != ItemRuntimePhase.Disposed;
                break;
            case Input.CallerCancelled cancelled when owed.TryGetValue(cancelled.Command, out var target):
                owed[cancelled.Command] = target with { Cancelled = true };
                break;
            case Input.FirstFrameDecoded:
                m = m with { FirstFrame = true };
                break;
            case Input.StillWalkEnded:
                m = m with { WalkEnded = true, Delivery = null };
                break;
            case Input.StillFrameAnswered first when first.Number == m.FirstPresent:
                m = m with { FirstPresent = null };
                break;
            case Input.StillFrameAnswered answered:
                m = m with { WalkEnded = true, Delivery = null, Shown = answered.Landing.Kind == StillFrameLandingKind.Shown };
                if (m.Shown)
                    m = m with { Frame = answered.Landing.Time };
                break;
            case Input.AudioBlocks:
                m = m with { AudioBlocks = true };
                break;
            case Input.Attach:
                attachDue = !m.Attached && before.Phase is not (ItemRuntimePhase.Disposing or ItemRuntimePhase.Disposed);
                break;
        }

        // The command that begins in this step: one that was accepted, or one that waited for a walk's action.
        var beginning =
            accepted && after.Command?.Stage != ItemCommandStage.EndingWalk ? newCommand
            : input is Input.Performed && before is { Command.Stage: ItemCommandStage.EndingWalk, DisposeRequested: false }
                ? before.Command.Deferred
            : null;
        if (beginning is Input.Initialize initialize && before.Phase == ItemRuntimePhase.New)
            m = m with { ItemEnd = initialize.End };
        if (beginning is Input.Rewind rewinding && before.Phase == ItemRuntimePhase.Open)
            m = m with { ItemEnd = rewinding.End };

        // A pause that finds a run which has shown no frame, or a position no run has started from, owes a
        // still run from there. It is decided as the audio falls silent. [[frame-step-adr/D7]]
        var keepsStill = accepted && input is Input.Pause && before.Still is not null;
        ItemRunProgress? read =
            // One that waited for a walk's start finds that run stopped.
            beginning is Input.Pause pausing && !keepsStill && !shape.HasAudio && (accepted || m.Live is null) ? pausing.Progress
            : input is Input.Performed { Outcome: ItemActionOutcome.Ok, Progress: { } then }
            && model.Outstanding is { Cancelled: false }
            && !before.DisposeRequested
                ? then
            : null;
        var stillDue = false;
        if (read is { } got && StillOfAPause(shape, m, got) is { } from)
        {
            stillDue = true;
            var pause = owed.Values.Single(c => c.Kind == ItemCommandKind.Pause);
            owed[pause.Id] = pause with { Target = from };
        }

        // A pause leaves the request with a frame the sink has, or is being handed.
        var leavesRequest = read is { FrameShown: true } && model.FirstPresent is not null && !stillDue;

        // A play goes on over a still run that is complete, and over no other. [[frame-step-adr/D8]]
        var goesOnDue =
            accepted
            && input is Input.Play
            && m is { StillRun: true, Shown: true, AudioReleased: false, ReadsKept: false }
            && m.Live is not null
            // A step on an item with audio leaves sound from before its frame, and one back into the item can
            // leave a run that plays on past its end.
            && (!m.Stepped || (!shape.HasAudio && EndOf(m, m.Wanted!.Value.Time) == EndOf(m, m.Frame!.Value)));

        var teardown = after.Phase == ItemRuntimePhase.Disposed;
        var goesOn = false;
        var faults = 0;
        var endsOfStream = 0;
        var attached = false;
        var released = false;
        var stillFailed = false;
        var seated = false;

        // A step's aim, once it knows which frame it counts from.
        var aims =
            before.Command is { Reposition: { Step: not null, Bound: null } } or { Deferred: Input.Step } || (accepted && input is Input.Step && !stepsOn && !saysNone);
        var aimed =
            model.Awaiting is Action.ReadShownFrame ? (input as Input.Performed)?.Window
            : (beginning as Input.Step)?.Window ?? before.Command?.Window;

        // What the kept frames say to a paused seek whose caller waits, once the run before it has ended. Null for
        // any other step. [[frame-cache-adr/D6]]
        PausedFrameAnswerKind? tellsSeek =
            model.Awaiting is Action.ReadShownFrame
            && input is Input.Performed { Outcome: ItemActionOutcome.Ok } told
            && model.Outstanding is { Kind: ItemCommandKind.Seek, Target: { } sought }
            && !m.Faulted
                ? Kept(told.Window, StillFrameBound.Covering(sought)).Kind
                : null;
        foreach (var action in step.Actions)
        {
            switch (action)
            {
                case Action.CancelRun cancel:
                    Ensure(m.Live == cancel.Run, "Cancels only the live run, and each run once");
                    Ensure(!m.SettleOwed, "Cancels no run whose settle is owed");
                    Ensure(!goesOnDue, "A play over a complete still run keeps the run, so none of it plays twice");
                    m = m with { Live = null, EndRaised = false, EndHeld = false };
                    break;
                case Action.SetGates { Gates: ItemGates.Closed }:
                    m = m with { Gates = false, StillGates = false, AudioReleased = false };
                    break;
                case Action.SetGates { Gates: ItemGates.Open }:
                    Ensure(m.Live is not null, "Opens the gates only over a live run");
                    Ensure(
                        input is not Input.Dispose,
                        "A dispose opens no gate: what waits there would race the cancellation to the sinks"
                    );
                    Ensure(
                        after.Phase is not (ItemRuntimePhase.Disposing or ItemRuntimePhase.Disposed),
                        "Nor does the end of the action a dispose waited for"
                    );
                    Ensure(m.Attached, "A detached runtime opens no gate: what waits there would reach the sinks it shares");
                    Ensure(!m.StillRun, "Opens the audio's gate over no still run");
                    endOfStreamDue |= m.EndHeld && !m.Faulted;
                    m = m with
                    {
                        Gates = true,
                        StillGates = false,
                        AudioReleased = false,
                        HoldsEnd = false,
                        EndHeld = false,
                        Audio = m.Audio == AudioModel.Primed && m.Live is not null ? AudioModel.Playing : m.Audio,
                    };
                    break;
                case Action.SetGates { Gates: ItemGates.Still }:
                    Ensure(m.StillRun && m.Live == after.Run || after.Still is { GoingBack: true }, "Sets a still run's gates only for a still run");
                    Ensure(m.Attached, "A detached runtime opens no gate: what waits there would reach the sinks it shares");
                    m = m with { Gates = false, StillGates = true, AudioReleased = false };
                    break;
                case Action.SetGates { Gates: ItemGates.StillWithoutAudio }:
                    Ensure(
                        m.StillRun
                            && m.Live == after.Run
                            && ((m.AudioBlocks && m.Delivery is not null) || (shape.HasAudio && (m.Stepped || stepsOn))),
                        "Releases a still run's audio only once the pump waits on it with a frame asked for, or for a step"
                    );
                    m = m with { Gates = false, StillGates = true, AudioReleased = true };
                    break;
                case Action.RequestStillFrame { Request: var ask }:
                    Ensure(m.StillRun && m.Live == after.Run && (!m.WalkEnded || stepsOn), "Asks for a frame only of a still run that may yet have one");
                    Ensure(m.Delivery is null && ask.Number == before.LastDelivery + 1, "Asks for one delivery at a time, each with the next number");
                    Ensure(requests.Count == 1 || m.ForAPause, "Asks for a frame only for an open request, or for a pause");
                    Ensure(ask.After == (stepsOn ? m.Frame : null), "Asks for the frame after the one shown only for a step that goes on");
                    m = m with { Delivery = ask.Number, Shown = false, Stepped = m.Stepped || stepsOn };
                    break;
                case Action.PlayStillRun:
                    Ensure(goesOnDue && !goesOn, "Has a still run play only for a play, once, when its frame is shown and its audio is still held");
                    Ensure(!m.Gates && !m.StillGates, "Has a still run play only behind shut gates");
                    goesOn = true;
                    m = m with { StillRun = false };
                    break;
                case Action.RequestFirstFrame first:
                    Ensure(!m.StillRun && m.Live == after.Run, "Asks for a first frame only of a run that plays");
                    Ensure(!m.Gates && !m.StillGates, "Asks for a first frame before the gates let one through");
                    Ensure(m.FirstPresent is null && first.Number == before.LastDelivery + 1, "Asks for one first frame, with the next number");
                    Ensure(requests.Count == 1, "Asks for a first frame only for an open request");
                    m = m with { FirstPresent = first.Number };
                    break;
                case Action.RetireStillFrame:
                    Ensure(m.Delivery is not null || m.FirstPresent is not null, "Retires only a delivery that is outstanding");
                    m = m with { Delivery = null, FirstPresent = null };
                    break;
                case Action.CutWalkShort:
                    Ensure(m.Awaiting is not null && before.WalkAction != ItemWalkAction.None, "Cuts short only a walk's action that is under way");
                    Ensure(after.Still is null, "Cuts a walk short only as its still run ends");
                    break;
                case Action.LandStillFrame land:
                    Ensure(requests.Remove(land.Command), "Answers each request for a frame exactly once");
                    Ensure(
                        land.Landing.Kind switch
                        {
                            StillFrameLandingKind.Busy or StillFrameLandingKind.Refused => land.Landing == turnedAway,
                            StillFrameLandingKind.Shown => input is Input.StillFrameAnswered shown
                                && (shown.Number == model.Delivery || shown.Number == model.FirstPresent)
                                && shown.Landing == land.Landing,
                            // What a pause takes the place of had moved nothing yet: the seek, or a pause
                            // that had given up the run which was to answer it.
                            StillFrameLandingKind.Superseded when input is Input.Pause && model.Outstanding is not null => accepted,
                            StillFrameLandingKind.Superseded when read is not null => !leavesRequest && !stillDue,
                            StillFrameLandingKind.Superseded => (accepted && input is not (Input.Pause or Input.Step))
                                || after.DisposeRequested
                                || after.Phase is ItemRuntimePhase.Disposing or ItemRuntimePhase.Disposed
                                || input is Input.CallerCancelled
                                || model.Outstanding is { Cancelled: true }
                                || input is Input.Performed { Outcome: ItemActionOutcome.Cancelled },
                            StillFrameLandingKind.Failed => faultFed
                                || m.Faulted
                                || (newCommand is not null && !accepted) // refused as busy
                                || input is Input.Performed { Outcome: not ItemActionOutcome.Ok }
                                || input is Input.StillFrameAnswered { Landing.Kind: StillFrameLandingKind.Failed },
                            _ => input is Input.StillFrameAnswered { Landing.Kind: StillFrameLandingKind.None }
                                || model.WalkEnded
                                || m.WalkEnded
                                || saysNone
                                || (aims && Kept(aimed, WantedBy(model.Outstanding ?? Owe(newCommand!, m), m.Frame)).Kind == PausedFrameAnswerKind.None)
                                || (newCommand is not null && before.Phase != ItemRuntimePhase.Open)
                                || !(m.Attached && shape.HasVideo && shape.HasPacer),
                        },
                        "Answers a request with what happened to it"
                    );
                    break;
                case Action.FlushPacer:
                    Ensure(m.Working == ItemWork.None, "Flushes the pacer only once no work is pending");
                    m = m with { Positioned = false }; // the first thing a reposition does once the run has ended
                    break;
                case Action.DropKeptFrames:
                    Ensure(m.Keeps, "Drops the kept frames once, and only when some may be");
                    Ensure(
                        beginning is Input.Play || m.Faulted || after.Phase is ItemRuntimePhase.Disposing or ItemRuntimePhase.Disposed,
                        "Drops the kept frames only for a play, the item's fault or a dispose"
                    );
                    m = m with { Keeps = false };
                    break;
                case Action.ReleaseSettle:
                    Ensure(m.SettleOwed, "Releases only a hold a run took for its settle");
                    released = true;
                    m = m with { SettleOwed = false };
                    break;
                case Action.ResetDecoders:
                    Ensure(m.Working == ItemWork.None && m.Live is null, "Resets the decoders only from a state with no work of any run pending");
                    m = m with { Clean = true };
                    if (model.Outstanding is { Kind: ItemCommandKind.Step })
                        m = m with { RunStart = m.Wanted!.Value.Time };
                    break;
                case Action.SeatClocks seat when input is Input.StillFrameAnswered { Landing: var landed }:
                    Ensure(
                        m.StillRun && m.Stepped && landed.Kind == StillFrameLandingKind.Shown && seat == new Action.SeatClocks(landed.Time, true),
                        "Outside a reposition, moves the position only as a step's frame lands, and to that frame"
                    );
                    seated = true;
                    m = m with { WallclockAhead = false };
                    break;
                case Action.SeatClocks seat:
                    Ensure(m.Working == ItemWork.None, "Seats the clocks for a reposition only once no work is pending");
                    Ensure(seat.Shared == m.Attached, "Seats the shared clocks exactly when attached");
                    Ensure(
                        (model.Awaiting is Action.SeekDemux || tellsSeek is PausedFrameAnswerKind.Hit)
                            && before.WalkAction == ItemWalkAction.None
                            && model.Outstanding is { Kind: not ItemCommandKind.Step } reposition
                            && seat.Target == reposition.Target,
                        "Moves the position only as a command's reposition commits, and to its target"
                    );
                    m = m with
                    {
                        WallclockAhead = m.WallclockAhead && !seat.Shared,
                        RunStart = seat.Target,
                        Positioned = true,
                        Frame = null,
                        DetachedSeat = seat.Shared ? m.DetachedSeat : seat.Target,
                    };
                    break;
                case Action.SeatBaseline:
                    Ensure(m.Attached, Shared);
                    break;
                case Action.StartClocks:
                    Ensure(m.Attached, Shared);
                    m = m with
                    {
                        Clock = ClockModel.Running,
                        Wallclock = (m.Alive & ItemResources.Clock) != 0 ? ClockModel.Running : m.Wallclock,
                        WallclockAhead = false,
                    };
                    break;
                case Action.PauseClocks:
                    Ensure(m.Attached, Shared);
                    m = m with
                    {
                        Clock = m.Clock == ClockModel.Running ? ClockModel.Paused : m.Clock,
                        Wallclock = m.Wallclock == ClockModel.Running ? ClockModel.Paused : m.Wallclock,
                    };
                    break;
                case Action.ResumeClocks:
                    Ensure(m.Attached, Shared);
                    m = m with
                    {
                        Clock = m.Clock == ClockModel.Paused ? ClockModel.Running : m.Clock,
                        Wallclock = m.Wallclock == ClockModel.Paused ? ClockModel.Running : m.Wallclock,
                    };
                    break;
                case Action.StopClock:
                    Ensure(teardown && m.Attached, "Stops the position clock only in an attached runtime's teardown");
                    m = m with { Clock = ClockModel.Stopped };
                    break;
                case Action.AttachClocks attach:
                    Ensure(attachDue && !attached, "Seats the shared clocks once, at the attach");
                    Ensure(attach.Origin == m.DetachedSeat, "Seats the shared clocks where the detached runtime was positioned");
                    attached = true;
                    m = m with { Attached = true, WallclockAhead = false };
                    break;
                case Action.DeactivateAudio:
                    Ensure(teardown, "Deactivates the audio sink unawaited only in the teardown");
                    Ensure(m.Attached || m.Audio != AudioModel.Inactive, "Leaves the shared audio sink alone in a detached runtime that never activated it");
                    m = m with { Audio = AudioModel.Inactive };
                    break;
                case Action.ReleaseShared:
                    Ensure(teardown, "Lets go of what it shares only in the teardown");
                    Ensure(!m.SharedReleased, "Lets go of what it shares once");
                    Ensure((m.Alive & ItemResources.Pacer) == 0, "Lets go of what it shares once its pacer is freed");
                    Ensure(m.Working == ItemWork.None && m.Live is null, "Lets go of what it shares once no work of any run is pending");
                    Ensure(m.Audio == AudioModel.Inactive, "Lets go of what it shares once its audio is deactivated");
                    Ensure(!m.Attached || m.Clock == ClockModel.Stopped, "Lets go of what it shares once an attached runtime's clock is stopped");
                    m = m with { SharedReleased = true };
                    break;
                case Action.Free free:
                    Ensure(free.Resource == ItemResources.Pacer || m.SharedReleased, "Frees what is its own only after it lets go of what it shares");
                    Ensure(free.Resource is not ItemResources.None && (free.Resource & (free.Resource - 1)) == 0, "Frees one resource at a time");
                    Ensure((m.Alive & free.Resource) != 0, "Frees each resource exactly once");
                    Ensure((int)m.Alive < 2 * (int)free.Resource, "Frees in reverse allocation order");
                    Ensure(m.Working == ItemWork.None && m.Live is null, "Frees only once no work of any run is pending");
                    Ensure(teardown, "Frees only in the teardown");
                    m = m with
                    {
                        Alive = m.Alive & ~free.Resource,
                        Wallclock = free.Resource == ItemResources.Clock ? ClockModel.Stopped : m.Wallclock,
                    };
                    break;
                case Action.ReportFault report:
                    faults++;
                    Ensure(
                        input switch
                        {
                            Input.WorkEnded { Ending: ItemWorkEnding.Faulted } ended => ended.Run == report.Run
                                && ended.Work == report.Work
                                && ReferenceEquals(ended.Error, report.Error),
                            Input.Faulted faulted => report.Run == before.Run
                                && report.Work == ItemWork.None
                                && ReferenceEquals(faulted.Error, report.Error),
                            _ => false,
                        },
                        "Reports only the fault the work ended with, or the item's"
                    );
                    if (report.Work != ItemWork.Recovery)
                    {
                        Ensure(!m.Faulted, "Reports the item's fault once");
                        Ensure(
                            m.Awaiting is not null || step.Actions.Any(a => a is Action.CancelRun) || m.Live is null,
                            "Stops the live run with the item's fault, or once the action under way ends"
                        );
                        m = m with { Faulted = true };
                    }
                    break;
                case Action.ReportStillFailed failed:
                    Ensure(
                        input is Input.Performed { Outcome: ItemActionOutcome.Failed } broke
                            && ReferenceEquals(broke.Error, failed.Error)
                            && model.Outstanding is { Kind: ItemCommandKind.Pause, Target: not null, Cancelled: false },
                        "Reports a failure to show a pause's frame only as one of its actions fails"
                    );
                    stillFailed = true;
                    break;
                case Action.CutShort cut:
                    Ensure(m.Awaiting is not null && cut.Command == before.Command?.Id, "Cuts short only the action under way, of the command carrying it");
                    Ensure(after.DisposeRequested, "Cuts short an action only for a dispose");
                    break;
                case Action.RaiseEndOfStream end:
                    endsOfStream++;
                    Ensure(
                        endOfStreamDue,
                        "Raises the end of stream only when a run's graph, or its empty end, completes, or once the gates open over a run that was held at its end"
                    );
                    Ensure(end.Run == after.Run && m.Live == end.Run, "Raises the end of stream only of the current run, while it is live");
                    Ensure(!m.EndRaised, "Raises a run's end of stream once");
                    Ensure(!m.Faulted, "Raises no end of stream once the item's fault is reported (#824)");
                    m = m with { EndRaised = true };
                    break;
                case Action.CompleteCommand complete:
                    Ensure(owed.Remove(complete.Command, out var command), "Completes each command exactly once");
                    Ensure(
                        !command!.Cancelled || complete.Result.Outcome != ItemCommandOutcome.Ok,
                        "A command its caller cancelled never completes Ok"
                    );
                    Ensure(!m.SettleOwed || m.Awaiting is not null, "A command that started a run to settle settles it, or releases it, before it ends");
                    Ensure(!released || complete.Result.Outcome != ItemCommandOutcome.Ok, "A command that completes Ok settled the run it started to settle, rather than releasing it");
                    completed.Add((command, complete.Result));
                    break;
                case Action.CompleteDispose:
                    Ensure(!m.DisposeCompleted, "Completes the dispose once");
                    Ensure(m.SharedReleased, "Completes the dispose after it lets go of what it shares");
                    Ensure(
                        m.Alive == ItemResources.None && m.Working == ItemWork.None && m.Live is null,
                        "Completes the dispose once everything is freed and nothing runs"
                    );
                    Ensure(m.Audio == AudioModel.Inactive, "A dispose leaves no audio sink it activated active");
                    Ensure(!m.Attached || m.Clock == ClockModel.Stopped, "An attached runtime's dispose stops the position clock");
                    m = m with { DisposeCompleted = true };
                    break;
                default:
                    Ensure(false, $"{action} is not an immediate action");
                    break;
            }
        }
        Ensure(faults == (faultFed ? 1 : 0), "Reports every fault once");
        Ensure(endsOfStream == (endOfStreamDue ? 1 : 0), "Raises the end of stream of a live run that played to its end, once");
        Ensure(goesOn == goesOnDue, "A play goes on over a still run that is complete");
        Ensure(
            !goesOn
                || (
                    !shape.HasAudio ? step.Awaited is null && after.Command is null
                    : model.Played ? step.Awaited is Action.ResumeAudio
                    : step.Awaited is Action.ActivateAudio
                ),
            "A play over a complete still run is a resume from there, or the item's first play"
        );
        Ensure(attached == attachDue, "An attach seats the shared clocks of a detached runtime");
        Ensure(
            seated == (input is Input.StillFrameAnswered { Landing.Kind: StillFrameLandingKind.Shown } && model is { StillRun: true, Stepped: true }),
            "A step's frame takes the position with it as it lands"
        );

        if (step.Awaited is { } awaited)
        {
            Ensure(m.Awaiting is null, "Awaits one action at a time");
            var carrying = owed.Values.SingleOrDefault();
            var walksBack = after.WalkAction != ItemWalkAction.None;
            Ensure(
                walksBack ? carrying is null && after.Still is { GoingBack: true } : carrying is { Cancelled: false },
                "A command its caller cancelled goes no further, and none is under way as a still run walks back"
            );
            switch (awaited)
            {
                case Action.Open:
                    Ensure(before.Phase == ItemRuntimePhase.New && !m.Opened, "Opens only a new runtime");
                    break;
                case Action.StartRun start:
                    Ensure(m.Working == ItemWork.None && m.Live is null, "Starts a run only from a state with no work of any run pending");
                    var reads = start.Still?.Kept;
                    if (reads is { } index)
                    {
                        var isStep = carrying!.Kind == ItemCommandKind.Step;
                        m = m with
                        {
                            Stepped = isStep,
                            Wanted = isStep ? WantedBy(carrying, m.Frame) : StillFrameBound.Covering(carrying.Target!.Value),
                        };
                        Ensure(
                            (isStep ? aims : tellsSeek is PausedFrameAnswerKind.Hit)
                                && Kept(aimed, m.Wanted.Value) == new PausedFrameAnswer(PausedFrameAnswerKind.Hit, index),
                            "Starts a run over the kept frames only for a step, or a seek that waits, whose frame they have, and from that one"
                        );
                        Ensure(
                            isStep || step.Actions.Any(a => a is Action.SeatClocks),
                            "A seek to a kept frame moves the position to its target before its run starts"
                        );
                        Ensure(start is { Work: ItemWork.Graph, Graph: ItemGraphPolicy.Rebuild }, "Such a run is only its graph");
                    }
                    Ensure(m.Clean || reads is not null, "Starts a run that decodes only over decoders the open or a reset left clean (#714)");
                    Ensure(start.Run == after.Run, "Starts the run the state numbers");
                    Ensure(start.Work == ItemRuntimeProtocol.WorkOf(after), "Starts the work the item has");
                    Ensure(start.End is null || start.End > start.Floor, "A run stops at the item's end only when it starts before it");
                    Ensure(
                        !(m.Faulted && (start.Still is not null || after.Command?.Stage == ItemCommandStage.RepositionStartingRun)),
                        "A faulted item's reposition starts no run"
                    );
                    Ensure(
                        start.Still is { } still
                            ? after.Still is { } run
                                && still.Bound == m.Wanted
                                && start.Floor == m.Wanted?.Time
                                && run.Stepped == m.Stepped
                                && still.FromSourceStart == run.Walk.FromSourceStart
                                && !start.HoldForSettle
                                && still.Fills == (reads is null && (walksBack ? before.Still!.Fills : carrying!.Fills))
                            : after.Still is null,
                        "A still run wants the frame at the target, or the step's, wherever its walk begins, and a run that plays wants none"
                    );

                    // The shell starts the work now: a piece of it may end before the outcome.
                    m = m with
                    {
                        Working = start.Work,
                        WorkRun = start.Run,
                        Live = start.Run,
                        Clean = m.Clean && reads is not null,
                        ReadsKept = reads is not null,
                        Keeps = m.Keeps || start.Still is { Fills: true },
                        EndRaised = false,
                        SettleOwed = start.HoldForSettle,
                        StillRun = start.Still is not null,
                        StartedStill = start.Still is not null,
                        HoldsEnd = start.Still is not null,
                        EndHeld = false,
                        Shown = false,
                        WalkEnded = false,
                        AudioBlocks = false,
                        ForAPause = walksBack ? m.ForAPause : start.Still is not null && carrying?.Kind == ItemCommandKind.Pause,
                        RunStart = start.Floor,
                        Positioned = false,
                    };
                    Ensure(!m.AudioReleased, "Starts every run with its audio");
                    break;
                case Action.SeekDemux seek when walksBack:
                    Ensure(m.Working == ItemWork.None && m.Live is null, "Seeks the demuxer only from a state with no work of any run pending");
                    Ensure(before.Still?.Walk.Aim > seek.Target || after.Still!.Walk.Aim == seek.Target, "Each walk aims further back");
                    break;
                case Action.SeekDemux seek:
                    Ensure(m.Working == ItemWork.None && m.Live is null, "Seeks the demuxer only from a state with no work of any run pending");
                    var steps = carrying?.Kind == ItemCommandKind.Step;
                    Ensure(
                        !steps || !aims || m.Faulted || Kept(aimed, WantedBy(carrying!, m.Frame)).Kind == PausedFrameAnswerKind.Miss,
                        "Seeks for a step only when the kept frames do not have its frame"
                    );
                    Ensure(tellsSeek is null or PausedFrameAnswerKind.Miss, "Nor for a seek that waits");
                    m = m with
                    {
                        Stepped = steps,
                        Wanted = steps ? WantedBy(carrying!, m.Frame) : StillFrameBound.Covering(carrying!.Target!.Value),
                    };
                    Ensure(
                        seek.Target == (m.Wanted is { Kind: StillFrameBoundKind.Before } b ? b.Time - TimeSpan.FromTicks(1) : m.Wanted.Value.Time),
                        "Seeks the demuxer to the target of the command carrying the reposition, or to where a step's walk aims"
                    );
                    break;
                case Action.ReadShownFrame:
                    Ensure(
                        (carrying?.Kind == ItemCommandKind.Step && !model.Positioned || carrying is { Kind: ItemCommandKind.Seek, Fills: true, PlaysOn: false } && m.Keeps)
                            && step.Actions.Any(a => a is Action.FlushPacer),
                        "Reads what the last run left only for a step or a seek that waits, once the run can leave no more"
                    );
                    break;
                case Action.Settle:
                    Ensure(m.Live == after.Run && m.SettleOwed, "Settles the clocks only on the run it started to settle");
                    m = m with { SettleOwed = false };
                    break;
                case Action.DeactivateAudio when aims:
                    Ensure(m.Attached, Shared);
                    Ensure(
                        m.Faulted || Kept(aimed, WantedBy(carrying!, m.Frame)).Kind == PausedFrameAnswerKind.Miss,
                        "Touches the audio for a step only when the kept frames do not have its frame"
                    );
                    break;
                case Action.DeactivateAudio when tellsSeek is PausedFrameAnswerKind.Hit:
                    Ensure(false, "A seek to a kept frame leaves the audio alone");
                    break;
                case Action.ActivateAudio or Action.PauseAudio or Action.ResumeAudio or Action.DeactivateAudio:
                    Ensure(m.Attached, Shared);
                    break;
                default:
                    Ensure(false, $"{awaited} is not an awaited action");
                    break;
            }
            m = m with { Awaiting = awaited };
        }

        // The commands.
        Ensure(owed.Count <= 1, "Holds at most one command");
        var held = owed.Values.SingleOrDefault();
        Ensure(held?.Id == after.Command?.Id, "Owes an answer exactly to the command it is carrying out");
        m = m with { Outstanding = held };

        // The requests for a frame.
        Ensure(requests.Count <= 1, "Holds at most one request for a frame: a newer command ends the one before");
        m = m with { Request = requests.Count == 0 ? null : requests.Single() };
        Ensure(after.OpenRequest == m.Request, "The state names the request it owes an answer");
        Ensure(
            m.Request is null
                || m.Request == after.Command?.Id
                || after.Still is { Delivery: not null } or { GoingBack: true }
                || m.FirstPresent is not null
                || after.Command is { Kind: ItemCommandKind.Pause }
                || (after.Status == ItemRunStatus.Idle && m is { Played: true, Faulted: false }),
            "A request that is open has something under way that answers it, or a seek cut short that a newer command follows"
        );
        Ensure(after.FirstFrame == m.FirstPresent, "The state knows which first frame the pacer owes");
        Ensure(m.FirstPresent is null || (m.Request is not null && m.Live == after.Run && !m.StillRun), "A first frame is owed only by a run that plays, for an open request");
        Ensure(!leavesRequest || m.Faulted || m.FirstPresent == model.FirstPresent, "A pause after the frame leaves the answer as it was");

        if (
            newCommand is Input.Play or Input.Pause
            && !model.Attached
            && !(before.Phase is ItemRuntimePhase.Disposing or ItemRuntimePhase.Disposed || before.DisposeRequested)
        )
        {
            Ensure(
                step.Actions.SequenceEqual([new Action.CompleteCommand(newCommand.Command, ItemCommandResult.Refused(ItemRefusal.Detached))])
                    && step.Awaited is null
                    && after == before,
                "A detached runtime refuses a play and a pause, and changes nothing"
            );
        }

        if (newCommand is not null && (before.Phase is ItemRuntimePhase.Disposing or ItemRuntimePhase.Disposed || before.DisposeRequested))
        {
            Ensure(
                step.Actions.Where(a => a is not Action.LandStillFrame)
                    .SequenceEqual([new Action.CompleteCommand(newCommand.Command, ItemCommandResult.Refused(ItemRefusal.Disposed))])
                    && step.Awaited is null
                    && after == before,
                "A disposing or disposed runtime refuses every command and changes nothing"
            );
        }

        // What a command leaves when it completes Ok: a play, or a reposition that plays on, leaves a
        // run going.
        foreach (var (command, result) in completed)
        {
            if (result.Outcome != ItemCommandOutcome.Ok)
                continue;
            var playing =
                after.Status == ItemRunStatus.Running
                && m.Live == after.Run
                && m.Gates
                && m.Clock == ClockModel.Running
                && ((m.Alive & ItemResources.Clock) == 0 || m.Wallclock == ClockModel.Running)
                && (!shape.HasAudio || m.Audio == AudioModel.Playing)
                && !m.SettleOwed;
            switch (command.Kind)
            {
                case ItemCommandKind.Play when m.Opened:
                    Ensure(playing || m.Faulted, "A play leaves a run going, the gates open, the clocks running and the audio playing, unless the item faulted");
                    m = m with { Played = true };
                    break;
                case ItemCommandKind.Pause:
                    Ensure(
                        !m.Gates && m.Clock != ClockModel.Running && m.Audio != AudioModel.Playing,
                        "A pause leaves the audio's gate shut, the clock still and the audio silent"
                    );
                    Ensure(
                        command.Target is null
                            ? (after.Still is not null) == keepsStill && !stillFailed
                            : (after.Still is null) == (stillFailed || m.Faulted),
                        "A pause that owes a frame leaves a still run, unless it failed or the item faulted, and any other starts none"
                    );
                    Ensure(
                        !keepsStill || (step.Awaited is null && step.Actions is [Action.CompleteCommand] && after == before),
                        "A pause of an item that has a still run changes nothing"
                    );
                    break;
                case ItemCommandKind.Seek or ItemCommandKind.Rewind when m.Opened:
                    Ensure(
                        command.PlaysOn
                            ? playing || m.Faulted
                            : (
                                command.Kind == ItemCommandKind.Seek && m.Attached && shape.HasVideo && shape.HasPacer && !m.Faulted
                                    ? after.Still is not null
                                    : after.Still is null && (after.Status == ItemRunStatus.Idle || (m.Faulted && m.Live is null))
                            )
                                && !m.Gates
                                && m.Clock != ClockModel.Running
                                && m.Wallclock != ClockModel.Running,
                        "A reposition of an item that plays plays on from a run it started and settled, with the clocks running and the audio playing; any other holds positioned with the audio's gate shut and the clocks still (#739), and a seek of an attached item with video shows its frame"
                    );
                    break;
                case ItemCommandKind.Step when turnedAway is null:
                    Ensure(
                        after.Still is { Stepped: true } || m.Faulted || step.Actions.Any(a => a is Action.LandStillFrame { Landing.Kind: StillFrameLandingKind.None }),
                        "A step leaves a still run that shows its frame, unless there is none or the item faulted"
                    );
                    Ensure(!m.Gates && m.Clock != ClockModel.Running && m.Wallclock != ClockModel.Running, "A step leaves the item paused");
                    break;
                case ItemCommandKind.WarmUp when m.Opened && shape.HasVideo && !m.Played:
                    Ensure(after.Status == ItemRunStatus.Running || m.Faulted, "A warm-up leaves a run going, unless the item faulted");
                    break;
                case ItemCommandKind.Initialize:
                    Ensure(m.Opened && after.Status == ItemRunStatus.Idle, "An open leaves a runtime that may start a run");
                    break;
            }
        }

        m = Elapse(m);

        // The state and the shell agree.
        Ensure(
            m.Live is null && after.Status != ItemRunStatus.Idle || after.RunStart == m.RunStart,
            "The state knows where the current run started, or the next one will"
        );
        Ensure(after.ItemEnd == m.ItemEnd, "The state knows where the item's runs stop");
        var starting = after.IsStartingRun ? ItemRuntimeProtocol.WorkOf(after) & ~after.EndedBeforeStart : ItemWork.None;
        Ensure(after.Resources == m.Alive, "The state names what the shell holds");
        Ensure(m.Working == ItemWork.None || m.WorkRun == after.Run, "Only the current run has work pending");
        Ensure((after.Pending | starting) == m.Working, "The state names the work the shell runs");
        Ensure(m.Live is null || m.Live == after.Run, "Only the current run is live");
        Ensure(
            after.Run == before.Run
                || (
                    after.Run == before.Run + 1
                    && (
                        m is { Working: ItemWork.None, Live: null }
                        // The step that advances it starts the run too when nothing has to be positioned, and a
                        // start is checked above for the same.
                        || step.Awaited is Action.StartRun { Still.Kept: not null }
                    )
                ),
            "The run number advances by one, and only once no work of any run is pending"
        );
        Ensure(
            after.Status switch
            {
                ItemRunStatus.Running => m.Live == after.Run,
                _ when after.IsStartingRun => m.Live == after.Run,
                ItemRunStatus.Stopping => m.Live is null && m.Working != ItemWork.None,
                _ => m.Live is null && m.Working == ItemWork.None,
            },
            "The run status says what the shell runs"
        );
        Ensure(
            after.Status != ItemRunStatus.Idle || after.IsStartingRun || m.Clean,
            "A runtime that may start a run has clean decoders"
        );
        Ensure(after.IsBusy == (m.Awaiting is not null), "Busy exactly while an awaited action is under way");
        Ensure(!after.StopOwed || (after.Faulted && after.IsBusy), "A stop is owed only while a faulted item's action is under way");
        Ensure(
            !(after.Faulted && !model.Faulted && after.Command is null && !after.IsBusy && after.Phase == ItemRuntimePhase.Open) || m.Live is null,
            "The step that reports the item's fault, at rest, leaves no run live"
        );
        Ensure(after.KeepsFrames == m.Keeps, "The state knows whether frames may be kept");
        Ensure(
            !m.Keeps || !(m.Gates || (m.Faulted && !after.StopOwed) || after.Phase is ItemRuntimePhase.Disposing or ItemRuntimePhase.Disposed),
            "No frame is kept while the item plays, or once it has faulted or is disposed"
        );
        Ensure(after.AudioActive == (m.Audio != AudioModel.Inactive), "The state knows whether the audio sink is active");
        Ensure(after.Attached == m.Attached, "The state knows whether the runtime is attached");
        Ensure(after.Played == m.Played, "The state knows whether the runtime has played");
        Ensure(
            after.Gates
                == (
                    m.Gates ? ItemGates.Open
                    : m.AudioReleased ? ItemGates.StillWithoutAudio
                    : m.StillGates ? ItemGates.Still
                    : ItemGates.Closed
                ),
            "The state knows whether the gates are open"
        );
        Ensure(!m.StillGates || after.Still is not null, "The video's gate alone is open only in a still run");
        Ensure(after.Still is null || after.Still.Shown == m.Shown, "The state knows whether the still run's frame was shown");
        Ensure(after.ShownFrame == m.Frame, "The state knows which frame a step counts from");
        Ensure(
            !(input is Input.StillFrameAnswered { Landing.Kind: StillFrameLandingKind.None } or Input.StillWalkEnded && model is { StillRun: true, Stepped: true, Live: not null })
                || after.Still is { GoingBack: true }
                || after.IsStartingRun
                || (after.Still is null && m.Live is null),
            "A step that finds nothing ends its run, so what comes next starts from the frame shown"
        );
        Ensure(m.Live is null || (after.RunEnd != ItemRunEnd.Raised) == m.HoldsEnd, "The state knows whether the run's end would be held");
        Ensure(m.Live is null || m.Faulted || (after.RunEnd == ItemRunEnd.Owed) == m.EndHeld, "The state knows whether the run's end is held");
        Ensure(after.Still?.Delivery == m.Delivery, "The state knows which delivery the pacer owes");
        Ensure(
            !(m.Delivery is not null && m.AudioBlocks) || m.AudioReleased,
            "A frame that is asked for never waits behind audio that is held"
        );
        Ensure(after.Still is null || after.Still.AudioDropped == m.AudioReleased, "The state knows whether the still run has its audio");
        Ensure(
            after.Still is null
                || (
                    m.Clock != ClockModel.Running
                    && m.Wallclock != ClockModel.Running
                    && (m.Audio is AudioModel.Inactive or AudioModel.Paused || (m.Audio == AudioModel.Primed && !m.Played))
                    && !m.Gates
                ),
            "In a still run no clock runs and no audio plays"
        );
        Ensure(after.FirstFrameSeen == m.FirstFrame, "The state knows whether the first frame was decoded");
        Ensure(after.Floor == TimeSpan.Zero || after.Status == ItemRunStatus.Idle, "A run's start is pending only while a run may start");
        Ensure(after.Phase != ItemRuntimePhase.Disposing || after.Command is null, "No command runs while the runtime disposes");
        Ensure(after.Command is not { Stage: ItemCommandStage.Stopping } || after.Status == ItemRunStatus.Stopping, "A command waits for a stop only while one is under way");
        Ensure(
            after.Command is not { Stage: ItemCommandStage.WaitingForFirstFrame }
                || (after.Status == ItemRunStatus.Running && !m.FirstFrame && !m.AudioBlocks && (m.Working & (ItemWork.Pump | ItemWork.Graph)) != 0),
            "A warm-up waits only on a run that can still decode its first frame"
        );
        Ensure((after.Phase == ItemRuntimePhase.Opening) == (m.Awaiting is Action.Open), "Opening exactly while the open is under way");
        Ensure(!m.Played || after.Phase != ItemRuntimePhase.Open || m.Clock != ClockModel.Stopped, "A runtime that has played has started its clock");
        Ensure(
            !(after.Phase == ItemRuntimePhase.Open && m.Gates && m.Live is not null && (m.Working & ItemWork.Graph) != 0)
                || (m.Clock == ClockModel.Running && (!shape.HasAudio || m.Audio == AudioModel.Playing)),
            "Frames pass the gates of a run that is still delivering only while the clock runs and the audio plays"
        );
        Ensure(
            !(after.Phase == ItemRuntimePhase.Open && m.Gates && m.Live is not null && (m.Working & ItemWork.Graph) != 0)
                || !m.WallclockAhead,
            "Frames pass the gates of a run that is still delivering only while the runtime's wallclock reads with the position clock, not ahead of it (#739)"
        );
        Ensure(
            !(after.Phase == ItemRuntimePhase.Open && m.Audio == AudioModel.Playing) || m.Gates,
            "The audio sink plays only while frames pass the gates"
        );
        Ensure(
            !(after.Phase == ItemRuntimePhase.Open && after.Command is null && m.Live is not null && (m.Working & ItemWork.Graph) != 0 && !m.Gates)
                || m.Clock != ClockModel.Running,
            "At rest, a run held behind shut gates is held with its clock"
        );

        if (after.Phase == ItemRuntimePhase.Disposed)
        {
            Ensure(
                m is { Alive: ItemResources.None, Working: ItemWork.None, Live: null, DisposeCompleted: true, Awaiting: null, Outstanding: null, Request: null },
                "A disposed runtime holds nothing, runs nothing and owes nothing"
            );
        }
        else
        {
            Ensure(!m.DisposeCompleted, "Only a disposed runtime has completed its dispose");
        }

        return new Node(after, m);
    }

    // Where the still run a pause owes starts, or null when it owes none.
    private static TimeSpan? StillOfAPause(Shape shape, Model m, ItemRunProgress progress)
    {
        var shows = shape is { HasVideo: true, HasPacer: true, CanSeek: true } && m is { Attached: true, Opened: true, Played: true, Faulted: false };
        var nothingShown =
            m.Live is null
                ? m.Positioned
                : !progress.FrameShown && (m.Working & ItemWork.Graph) != 0;
        if (!shows || !nothingShown)
            return null;
        if ((m.Alive & ItemResources.Clock) != 0)
            return m.RunStart; // it runs whether or not anything plays

        var at = new[] { m.RunStart, progress.ClockPosition }.Max();
        return m.ItemEnd is { } end && m.RunStart < end && at >= end ? null : at;
    }

    // Time passes before the next event: a wallclock that runs while the position clock stands still
    // runs ahead of it.
    private static Model Elapse(Model m) =>
        m.Wallclock == ClockModel.Running && m.Clock != ClockModel.Running ? m with { WallclockAhead = true } : m;

    private static Owed Owe(Input.CommandInput command, Model m)
    {
        // What the shell sent: whether the clock was paused, against what the shell knows.
        var playsOn = m.Played && m.Clock != ClockModel.Paused;
        return command switch
        {
            Input.Initialize i => new(i.Command, ItemCommandKind.Initialize, i.Start, false, false),
            Input.WarmUp w => new(w.Command, ItemCommandKind.WarmUp, w.ClockPosition, false, false),
            Input.Play p => new(p.Command, ItemCommandKind.Play, p.ClockPosition, playsOn, false),
            Input.Pause p => new(p.Command, ItemCommandKind.Pause, null, false, false),
            Input.Seek s => new(s.Command, ItemCommandKind.Seek, s.Target, playsOn, false, Fills: s.WantsFrame),
            Input.Step s => new(s.Command, ItemCommandKind.Step, s.ClockPosition, playsOn, false, s.Direction, Fills: true),
            Input.Rewind r => new(r.Command, ItemCommandKind.Rewind, r.Position, playsOn, false),
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
    }

    // What an awaited action that succeeded did to what the shell holds. A run's work started when
    // the start was asked for.
    private static Model Succeeded(Model m, Action awaited) =>
        awaited switch
        {
            Action.ActivateAudio => m with { Audio = m.Gates && m.Live is not null ? AudioModel.Playing : AudioModel.Primed },
            Action.PauseAudio => m with { Audio = m.Audio == AudioModel.Inactive ? AudioModel.Inactive : AudioModel.Paused },
            Action.ResumeAudio => m with { Audio = m.Audio == AudioModel.Paused ? AudioModel.Playing : m.Audio },
            Action.DeactivateAudio => m with { Audio = AudioModel.Inactive },
            _ => m,
        };

    // What an awaited action that failed or was cancelled left: a start that fails started nothing.
    private static Model Failed(Model m, Action awaited) =>
        awaited is Action.StartRun
            ? m with { Working = ItemWork.None, Live = null, Clean = m.Clean || !m.ReadsKept, Positioned = !m.Stepped && !m.ReadsKept, SettleOwed = false }
            : m;
}

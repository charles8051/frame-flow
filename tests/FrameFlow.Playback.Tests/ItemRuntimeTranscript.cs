// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Playback.Core;
using Action = FrameFlow.Playback.Core.ItemRuntimeAction;
using Input = FrameFlow.Playback.Core.ItemRuntimeInput;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// Drives <see cref="ItemRuntimeProtocol"/> one input at a time and keeps what it asked for, so a
/// test reads as the shell would see it: the input, then the immediate actions, then the awaited
/// one.
/// </summary>
internal sealed class ItemRuntimeTranscript(ItemRuntimeState initial)
{
    /// <summary>Audio and video, a wallclock master and a pacer: every step of every path.</summary>
    public const ItemResources AudioAndVideo =
        ItemResources.Clock
        | ItemResources.Demux
        | ItemResources.VideoDecoder
        | ItemResources.AudioDecoder
        | ItemResources.Pipeline
        | ItemResources.Pacer;

    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(10);

    private readonly List<Action> _all = [];
    private int _nextCommand = 1;

    public ItemRuntimeTranscript()
        : this(ItemRuntimeState.Initial()) { }

    public ItemRuntimeState State { get; private set; } = initial;

    /// <summary>Every action asked for so far, in order, the awaited ones where they came.</summary>
    public IReadOnlyList<Action> All => _all;

    /// <summary>The last step.</summary>
    public ItemRuntimeStep Last { get; private set; } = new([], null);

    /// <summary>The last step's immediate actions.</summary>
    public Action[] Actions => [.. Last.Actions];

    /// <summary>The number the next command gets.</summary>
    public int NextCommand => _nextCommand;

    public ItemRuntimeStep Send(Input input)
    {
        (State, Last) = ItemRuntimeProtocol.Step(State, input);
        _all.AddRange(Last.Actions);
        if (Last.Awaited is { } awaited)
            _all.Add(awaited);
        return Last;
    }

    /// <summary>The actions from here on.</summary>
    public int Mark() => _all.Count;

    public IReadOnlyList<Action> Since(int mark) => _all.Skip(mark).ToArray();

    // ── Commands ────────────────────────────────────────────────────────────

    public int Initialize(TimeSpan start = default, TimeSpan? end = null) =>
        Command(id => new Input.Initialize(id, start, end));

    public int WarmUp(TimeSpan clock = default) => Command(id => new Input.WarmUp(id, clock));

    public int Play(TimeSpan clock = default, bool clockPaused = false) =>
        Command(id => new Input.Play(id, clock, clockPaused));

    /// <summary>
    /// Pauses. The run has shown the frame at <paramref name="clock"/>, where the clock stands, unless
    /// <paramref name="frameShown"/> is false.
    /// </summary>
    public int Pause(TimeSpan clock = default, bool frameShown = true) =>
        Command(id => new Input.Pause(id, new ItemRunProgress(clock, frameShown ? clock : null)));

    public int Seek(TimeSpan target, bool clockPaused = false, bool wantsFrame = false) =>
        Command(id => new Input.Seek(id, target, clockPaused, wantsFrame));

    /// <summary>Steps, with the clock at <paramref name="clock"/>, paused unless told otherwise.</summary>
    public int Step(StepDirection direction, TimeSpan clock = default, bool clockPaused = true) =>
        Command(id => new Input.Step(id, direction, clock, clockPaused) { Window = Window });

    /// <summary>The frames the item keeps, which a step finds. None by default.</summary>
    public PausedFrameWindow? Window { get; set; }

    public int Rewind(TimeSpan position = default, TimeSpan? end = null, bool clockPaused = false) =>
        Command(id => new Input.Rewind(id, position, end, clockPaused));

    public ItemRuntimeStep CallerCancels(int command) => Send(new Input.CallerCancelled(command));

    public ItemRuntimeStep Dispose() => Send(new Input.Dispose());

    public ItemRuntimeStep Attach() => Send(new Input.Attach());

    private int Command(Func<int, Input> make)
    {
        var id = _nextCommand++;
        Send(make(id));
        return id;
    }

    // ── Fed back ────────────────────────────────────────────────────────────

    public ItemRuntimeStep Opened(
        ItemResources resources = AudioAndVideo,
        bool movingVideo = true,
        bool canSeek = true
    ) =>
        Send(
            new Input.Opened(
                resources,
                Duration,
                movingVideo && (resources & ItemResources.VideoDecoder) != 0,
                canSeek
            )
        );

    public ItemRuntimeStep Ok() => Send(new Input.Performed(ItemActionOutcome.Ok));

    /// <summary>
    /// Feeds Ok to each awaited action, and says that the run left the frame at <paramref name="shown"/> on
    /// screen when a step asks, until a step awaits nothing.
    /// </summary>
    public void OkUntilIdle(TimeSpan? shown)
    {
        while (Last.Awaited is { } awaited)
            Send(
                new Input.Performed(ItemActionOutcome.Ok)
                {
                    Progress = awaited is Action.ReadShownFrame ? new ItemRunProgress(default, shown) : null,
                    Window = awaited is Action.ReadShownFrame ? Window : null,
                }
            );
    }

    public ItemRuntimeStep Fails(Exception error) => Send(new Input.Performed(ItemActionOutcome.Failed, error));

    public ItemRuntimeStep Cancelled() => Send(new Input.Performed(ItemActionOutcome.Cancelled));

    /// <summary>Feeds Ok to each awaited action until a step awaits nothing.</summary>
    public void OkUntilIdle()
    {
        while (Last.Awaited is not null)
            Ok();
    }

    public ItemRuntimeStep Ends(ItemWork work, ItemWorkEnding ending = ItemWorkEnding.Cancelled, Exception? error = null) =>
        Send(new Input.WorkEnded(State.Run, work, ending, error));

    public ItemRuntimeStep FirstFrame() => Send(new Input.FirstFrameDecoded());

    /// <summary>The walk of the current run found no frame.</summary>
    public ItemRuntimeStep WalkEnds(StillFrameOutcome outcome, bool onlyUntimed = false, int? run = null) =>
        Send(new Input.StillWalkEnded(run ?? State.Run, outcome, onlyUntimed));

    /// <summary>The pacer answers the last delivery it was asked for, or <paramref name="number"/>.</summary>
    public ItemRuntimeStep Answers(StillFrameLanding landing, long? number = null) =>
        Send(new Input.StillFrameAnswered(number ?? State.LastDelivery, landing));

    /// <summary>What each request for a frame was answered with, and which command's it was, in order.</summary>
    public IReadOnlyList<(int Command, StillFrameLanding Landing)> Landings =>
        _all.OfType<Action.LandStillFrame>().Select(l => (l.Command, l.Landing)).ToArray();

    // ── Scenes ──────────────────────────────────────────────────────────────

    /// <summary>Opened, warmed up and played: the run is going and the gates are open.</summary>
    public static ItemRuntimeTranscript Playing(
        ItemResources resources = AudioAndVideo,
        bool latenessRecovery = false,
        bool movingVideo = true,
        bool canSeek = true,
        TimeSpan? end = null
    )
    {
        var t = new ItemRuntimeTranscript(ItemRuntimeState.Initial(latenessRecovery: latenessRecovery));
        t.Initialize(end: end);
        t.Opened(resources, movingVideo, canSeek);
        t.WarmUp();
        t.OkUntilIdle();
        t.FirstFrame();
        t.Play();
        t.OkUntilIdle();
        Assert.Equal(ItemRunStatus.Running, t.State.Status);
        Assert.True(t.State.Played);
        Assert.Null(t.State.Command);
        return t;
    }

    /// <summary>
    /// Played, paused, and sought to <paramref name="target"/>: the still run is up, and the pacer
    /// has been asked for its frame.
    /// </summary>
    public static ItemRuntimeTranscript StillAt(TimeSpan target, out int seek)
    {
        var t = Playing();
        t.Pause();
        t.OkUntilIdle();
        seek = t.Seek(target, clockPaused: true);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();
        Assert.Equal(ItemGates.Still, t.State.Gates);
        Assert.NotNull(t.State.Still!.Delivery);
        return t;
    }

    /// <summary>
    /// Playing, and sought to <paramref name="target"/> by a caller that waits for the frame: the new run
    /// is going, and the pacer has been asked to answer with its first frame.
    /// </summary>
    public static ItemRuntimeTranscript AwaitingFirstFrame(TimeSpan target, out int seek, ItemResources resources = AudioAndVideo)
    {
        var t = Playing(resources);
        seek = t.Seek(target, wantsFrame: true);
        t.OkUntilIdle();
        t.RunEnds();
        t.OkUntilIdle();
        Assert.Equal(ItemGates.Open, t.State.Gates);
        Assert.NotNull(t.State.FirstFrame);
        return t;
    }

    /// <summary>The pump and the graph of the current run end, as they do once it is cancelled.</summary>
    public void RunEnds()
    {
        Ends(ItemWork.Pump);
        Ends(ItemWork.Graph);
    }

    /// <summary>
    /// Feeds what a reposition waits for until it waits for nothing: its actions go through, the work of
    /// the run it stopped ends, and that run left the frame at <paramref name="shown"/> on screen.
    /// </summary>
    public void RunEnds(TimeSpan? shown)
    {
        OkUntilIdle(shown);
        if (State.Status == ItemRunStatus.Stopping)
            RunEnds();
        OkUntilIdle(shown);
    }

    /// <summary>The results handed back for <paramref name="command"/>, in order.</summary>
    public IReadOnlyList<ItemCommandResult> ResultsOf(int command) =>
        _all.OfType<Action.CompleteCommand>().Where(c => c.Command == command).Select(c => c.Result).ToArray();

    public int Count<T>()
        where T : Action => _all.OfType<T>().Count();
}

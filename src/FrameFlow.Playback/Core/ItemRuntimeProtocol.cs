// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Immutable;

namespace FrameFlow.Playback.Core;

/// <summary>
/// The item runtime's decisions as a pure step function (ADR-0086, decision 2): a state and one
/// input give the next state and the actions the shell must perform. It owns no IO, no
/// <c>await</c>, no clock, no lock and no mutable state.
/// </summary>
/// <remarks>
/// <para>
/// <b>The rule it exists for.</b> Seeking the demuxer, resetting the decoders, starting a run and
/// freeing a resource are asked for only from a state in which no work of any run is pending. The
/// run number advances only once the stopped run's work has ended, so an end of stream a run raises
/// carries its own number. A run starts only over decoders the open or a reposition left clean, so
/// none decodes on codec state a cancellation interrupted (#714).
/// </para>
/// <para>
/// <b>The shell.</b> It steps one input at a time. It performs a step's immediate actions in order,
/// then its awaited action, if any, with the command's token, and feeds back how that finished:
/// <see cref="ItemRuntimeInput.Opened"/> for an open that succeeded, and otherwise
/// <see cref="ItemRuntimeInput.Performed"/>. It starts each run's work as one task per
/// <see cref="ItemWork"/> flag, holds each until it ends, and feeds back its end with the run's
/// number. A completion or a command may be stepped while an awaited action is under way: a
/// completion is taken in, a dispose waits for the action, and any other command is refused as
/// <see cref="ItemRefusal.Busy"/>. The caller serialises its commands, so none is refused in practice.
/// A run's work is under way from the moment the shell starts it, so a piece that ends before the
/// start's outcome is stepped, its fault or its end of stream with it, is taken in then.
/// </para>
/// <para>
/// <b>A reposition.</b> A seek, a rewind, and a play, warm-up or open that has to position first
/// close the gates and pause the audio sink of an item that has played, then stop the run and wait
/// for every piece of its work to end. Only then does the run number advance, the pacer flush, the
/// audio sink deactivate and the demuxer seek. Once the seek has succeeded the decoders are reset and the clocks seated, and
/// the reposition has committed. One on an item that is playing then relaunches: it activates the
/// audio sink, starts the next run, opens the gates, resumes the audio sink and settles the clocks
/// on the destination frame; one that ends before its settle releases the hold its run took on that
/// frame. One on an item that is paused, or has not played, holds, and leaves the
/// launch to the next play; one that holds an item that has played pauses the clocks with the
/// gates, as a pause does, so the runtime's own wallclock does not run on from the target while the
/// item waits (#739). A seek and a play build a fresh graph; a rewind runs the last one again
/// once one is built. Every path cancels a run that is still running and waits for its work: one
/// rule, where the runtime used to choose between cancelling a run and waiting for it to end.
/// </para>
/// <para>
/// <b>A still run.</b> A paused seek on an attached item with moving video holds, and then starts a
/// run that shows the frame at the target and nothing after it (<see cref="ItemStillRun"/>). The
/// video gate opens and the audio gate stays shut, the clocks and the audio sink stay as the hold
/// left them, the item is not marked as played, and no end of stream is raised. The pacer presents
/// only the delivery it is asked for, by number, and an answer with another number changes nothing.
/// The seek completes once the run has started. When the walk began too late to decode the frame,
/// the runtime goes further back by itself: it stops the run, seeks and starts the next one, each
/// with a run number of its own.
/// </para>
/// <para>
/// <b>What follows a still run.</b> A play over one that is complete keeps the run. The item has
/// played before, the frame has been shown, and the audio is still held. The run becomes a paused one
/// like any other as the play arrives, before anything of the play can fail, and the play resumes it
/// as it does after a pause: whatever cuts that short leaves what a pause leaves. An end of stream the
/// run reached is raised once the gates have opened. A pause changes nothing. Every other command that
/// is not refused, and a play over a run that is not complete, ends the still run and its walk. Such a
/// play repositions at the position clock, as after a seek cut short.
/// </para>
/// <para>
/// <b>A pause before the first frame.</b> A pause that finds a run, or a seek that has committed, whose
/// first frame has not been shown gives the item a still run once the audio, the gates and the clocks
/// are paused, by the steps a paused seek takes from there. It starts at the run's start where the
/// wallclock masters the item, and at the position clock where the audio sink does. The pause has gone
/// through by then, so a failure on the way to the frame is reported, and the pause completes.
/// </para>
/// <para>
/// <b>Its audio.</b> The one pump feeds both decoders, so the audio held at its gate can fill its
/// queue and keep the frame from being read. When it does (<see cref="HeldAudioBlock"/>) while a frame is asked
/// for, the gate releases the audio for the rest of the run, and none of it reaches the sink.
/// </para>
/// <para>
/// <b>A warm-up</b> starts the run behind shut gates and waits for its first frame. The audio held there
/// can keep that frame from being read as well, since a decoder may need packets from after it. The
/// warm-up then ends without the frame, and the first play goes on from the run, with all its audio.
/// </para>
/// <para>
/// <b>A request for a frame.</b> Every paused seek of an open item asks for its frame, and so does any
/// seek whose caller waits for it. Each gets one answer: shown, none, superseded or failed. A still run
/// answers with its frame, and a run that plays with the first it presents. A pause before that frame
/// takes the request with it to its still run, or answers it when it starts none. A seek cut short
/// answers at once if it had not committed. If it had, the request stays open for the command that cut
/// it short, which is the pause or one that takes its place. Every other command, a fault and a dispose
/// answer the request that is open.
/// </para>
/// <para>
/// <b>A step</b> shows the frame after the one shown, or the one before, on an item that is paused, and
/// changes nothing when it is refused or when a frame asked for before it has not landed. It counts from
/// the frame shown, whatever the position clock says. A still run that has shown its frame is asked for
/// one more. Otherwise a reposition takes the item there, by the steps of a paused seek, with three
/// differences: the demuxer seeks to the aim of the walk, the clocks are left alone, and one that is cut
/// short leaves its run stopped, since the decoders are not where the clocks are. The clocks move when
/// the frame lands. A step that finds no frame ends its still run, so the next step or play starts from
/// the frame shown. The run's audio is not kept: a play has to start it at that frame.
/// </para>
/// <para>
/// <b>Kept frames.</b> The frames that a step's still run decodes are kept, and those of a paused seek whose
/// caller waits. Both ask them first (<see cref="PausedFrameWindow.Ask"/>). Where they have its frame, the command
/// starts a still run that reads them: the graph is all of its work, and the demuxer, the decoders and the
/// audio sink stay as they are. The seek moves the clocks to its target before that, as one that decodes does. A
/// forward step in such a run asks again before it goes on in it. No play goes on over the run, and its end is not
/// the item's. Where they show that there is no such frame, the command is answered at once. Any other paused seek
/// decodes, so that a play can go on over its run. A play drops the frames as it begins. So do a fault, once the
/// run it stops can add no more, and a dispose.
/// </para>
/// <para>
/// <b>Superseding commands coalesce.</b> A command waiting for work, a stop or a first frame, is
/// superseded by the next command: it completes Cancelled, a seek's target is dropped, and the newer
/// command decides from the same stop. A scrub therefore costs one unwind of the old run and one seek
/// to the last target.
/// </para>
/// <para>
/// <b>A caller's cancellation is the caller's.</b> It ends the caller's command, Cancelled, and
/// leaves the stop going. A command cancelled while it waits for a stop ends at once, and the
/// runtime is <see cref="ItemRunStatus.Stopped"/> once the work has ended. One cancelled while an
/// action is under way goes no further, and ends when the action does, which the token passed to the
/// action bounds; so a caller that serialises its commands never finds an action under way. What
/// goes with that action still follows it, so the runtime rests playing, held behind the gates with
/// its clocks, or with its run stopped: a reposition cut after its audio pause stops its run, a
/// relaunch cut after its run started opens the gates over it, and a play cut after its run started
/// holds it with the clocks. The next play, or a warm-up, repositions at the position clock before
/// it starts a run (#714).
/// </para>
/// <para>
/// <b>The audio comes first.</b> A pause, and a reposition, pause the audio sink before they shut
/// the gates; a resume resumes it before it runs the clocks and opens the gates. So a call to the
/// sink that fails leaves the picture where the sound is, and one that goes through is followed by
/// the gates and the clocks that go with it, even when its command goes no further. An activation
/// needs nothing to follow it: the sink plays only what reaches it through the gates.
/// </para>
/// <para>
/// <b>A runtime prepared ahead</b> acts on nothing it shares with the item that is playing until it
/// is attached: it refuses a play and a pause, opens no gate, and seats only its own clock. It is
/// opened, positioned, warmed up and disposed.
/// </para>
/// <para>
/// <b>A fault ends the item.</b> A pump's or a graph's fault, and one from outside the run's work
/// (the pacer's delivery, or an immediate action that threw), are one input here (#824). The first
/// is reported, and the run is stopped with it; no later fault is reported, and no end of stream is
/// raised, so the owner hears the fault and never an end that follows it. The run stops at once, or,
/// while an action of the command in progress is under way, as soon as none is. The command goes on
/// as it would have: its caller hears how it went, and the owner hears of the fault. A
/// lateness-recovery walk's fault is not the item's: it is reported, and the run plays on.
/// </para>
/// <para>
/// <b>Disposal.</b> The dispose leaves the gates as they are, cancels the run and waits for its
/// work. Then it frees the pacer, deactivates the audio sink of an attached runtime or of
/// one that activated it, stops the position clock of an attached runtime, and frees the rest in
/// reverse allocation order. A command waiting for work completes Cancelled; one with an action
/// under way has it cut short, ends when the action does, and the dispose begins then. A disposing or disposed
/// runtime refuses every command.
/// </para>
/// </remarks>
internal static class ItemRuntimeProtocol
{
    /// <summary>Steps <paramref name="input"/>.</summary>
    public static (ItemRuntimeState State, ItemRuntimeStep Step) Step(ItemRuntimeState state, ItemRuntimeInput input)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(input);

        var stepper = new Stepper(state);
        stepper.Handle(input);
        stepper.StopIfOwed();
        return (stepper.State, stepper.Build());
    }

    /// <summary>The work a run of an item in <paramref name="state"/> is made of.</summary>
    public static ItemWork WorkOf(ItemRuntimeState state) =>
        // [[frame-cache-adr/D3]]
        state.ReadsWindow ? ItemWork.Graph
        : state.HasGraph
            ? ItemWork.Pump | ItemWork.Graph | (state.LatenessRecovery ? ItemWork.Recovery : ItemWork.None)
            : ItemWork.EmptyEnd;

    // The frees of a teardown after the pacer's, in reverse allocation order.
    private static readonly ItemResources[] FreedAfterThePacer =
    [
        ItemResources.Pipeline,
        ItemResources.AudioDecoder,
        ItemResources.VideoDecoder,
        ItemResources.Demux,
        ItemResources.Clock,
    ];

    /// <summary>
    /// Builds one step. Local to a single call of <see cref="Step"/>, so the function stays pure.
    /// </summary>
    private sealed class Stepper(ItemRuntimeState state)
    {
        private readonly ImmutableArray<ItemRuntimeAction>.Builder _actions =
            ImmutableArray.CreateBuilder<ItemRuntimeAction>();
        private ItemRuntimeAction? _awaited;

        public ItemRuntimeState State { get; private set; } = state;

        public ItemRuntimeStep Build() => new(_actions.ToImmutable(), _awaited);

        // The command in progress. Read only where one is.
        private ItemCommand Command => State.Command!;

        public void Handle(ItemRuntimeInput input)
        {
            switch (input)
            {
                case ItemRuntimeInput.CommandInput command:
                    OnCommand(command);
                    break;
                case ItemRuntimeInput.CallerCancelled cancelled:
                    OnCallerCancelled(cancelled.Command);
                    break;
                case ItemRuntimeInput.Attach:
                    OnAttach();
                    break;
                case ItemRuntimeInput.Dispose:
                    OnDispose();
                    break;
                case ItemRuntimeInput.Opened opened:
                    OnOutcome(ItemActionOutcome.Ok, null, opened, null, null);
                    break;
                case ItemRuntimeInput.Performed performed:
                    OnOutcome(performed.Outcome, performed.Error, null, performed.Progress, performed.Window);
                    break;
                case ItemRuntimeInput.WorkEnded ended:
                    OnWorkEnded(ended);
                    break;
                case ItemRuntimeInput.FirstFrameDecoded:
                    OnFirstFrame();
                    break;
                case ItemRuntimeInput.Faulted faulted:
                    OnItemFault(State.Run, ItemWork.None, faulted.Error);
                    break;
                case ItemRuntimeInput.StillWalkEnded ended:
                    OnStillWalkEnded(ended);
                    break;
                case ItemRuntimeInput.StillFrameAnswered answered:
                    OnStillFrameAnswered(answered);
                    break;
                case ItemRuntimeInput.AudioBlocks blocks:
                    OnAudioBlocks(blocks.Run);
                    break;
            }
        }

        // ── Commands ────────────────────────────────────────────────────────

        private void OnCommand(ItemRuntimeInput.CommandInput input)
        {
            if (State.Phase is ItemRuntimePhase.Disposing or ItemRuntimePhase.Disposed || State.DisposeRequested)
            {
                Complete(input.Command, ItemCommandResult.Refused(ItemRefusal.Disposed));
                AnswerUnopened(input, StillFrameLanding.Superseded);
                return;
            }

            if (input is ItemRuntimeInput.Step step)
            {
                OnStep(step);
                return;
            }

            // A play or a pause acts on the position clock and the audio sink, which a runtime
            // prepared ahead shares with the item that is playing until it is attached.
            if (input is ItemRuntimeInput.Play or ItemRuntimeInput.Pause && !State.Attached)
            {
                Complete(input.Command, ItemCommandResult.Refused(ItemRefusal.Detached));
                return;
            }

            if (State.Command is { IsWaiting: false })
            {
                Complete(input.Command, ItemCommandResult.Refused(ItemRefusal.Busy));
                AnswerUnopened(input, StillFrameLanding.Failed(null));
                return;
            }

            if (input is ItemRuntimeInput.Initialize && State.Phase != ItemRuntimePhase.New)
            {
                Complete(input.Command, ItemCommandResult.Refused(ItemRefusal.AlreadyOpen));
                return;
            }

            // Superseded while it waits for work. The stop it waited for goes on, and the newer
            // command decides from it.
            if (State.Command is { } waiting)
                End(waiting, ItemCommandResult.Cancelled);

            // The item is paused on its frame, or is about to be, and stays so. [[frame-step-adr/D7]]
            if (input is ItemRuntimeInput.Pause && State.Still is not null)
            {
                Complete(input.Command, ItemCommandResult.Ok);
                return;
            }

            if (input is ItemRuntimeInput.Play && PlaysStillRun)
                TurnStillIntoPausedRun();
            else
                EndStill(StillFrameLanding.Superseded);

            // A pause decides what becomes of a request once it knows whether the frame was shown.
            // [[frame-step-adr/D7]]
            if (input is not ItemRuntimeInput.Pause)
                EndRequest(StillFrameLanding.Superseded);

            // Every paused seek asks for its frame, from here, so whatever ends it answers. One that
            // plays on asks only when its caller waits. [[frame-step-adr/D6]]
            if (input is ItemRuntimeInput.Seek seek)
            {
                if (State.Phase != ItemRuntimePhase.Open)
                    AnswerUnopened(seek, StillFrameLanding.None);
                else if (seek.WantsFrame || !PlaysOn(seek.ClockPaused))
                    State = State with { OpenRequest = seek.Command };
            }

            // The walk's action is the runtime's own, so the command waits for it rather than being
            // refused: its caller has nothing under way.
            if (State.IsBusy)
            {
                Begin(new ItemCommand(input.Command, KindOf(input), ItemCommandStage.EndingWalk) { Deferred = input });
                return;
            }

            Carry(input);
        }

        private static ItemCommandKind KindOf(ItemRuntimeInput.CommandInput input) =>
            input switch
            {
                ItemRuntimeInput.WarmUp => ItemCommandKind.WarmUp,
                ItemRuntimeInput.Play => ItemCommandKind.Play,
                ItemRuntimeInput.Pause => ItemCommandKind.Pause,
                ItemRuntimeInput.Seek => ItemCommandKind.Seek,
                ItemRuntimeInput.Step => ItemCommandKind.Step,
                ItemRuntimeInput.Rewind => ItemCommandKind.Rewind,
                _ => ItemCommandKind.Initialize,
            };

        private void Carry(ItemRuntimeInput.CommandInput input)
        {
            switch (input)
            {
                case ItemRuntimeInput.Initialize initialize:
                    OnInitialize(initialize);
                    break;
                case ItemRuntimeInput.WarmUp warmUp:
                    OnWarmUp(warmUp);
                    break;
                case ItemRuntimeInput.Play play:
                    OnPlay(play);
                    break;
                case ItemRuntimeInput.Pause pause:
                    OnPause(pause);
                    break;
                case ItemRuntimeInput.Seek seek:
                    OnSeek(seek);
                    break;
                case ItemRuntimeInput.Step step:
                    BeginStep(step);
                    break;
                case ItemRuntimeInput.Rewind rewind:
                    OnRewind(rewind);
                    break;
            }
        }

        private void OnInitialize(ItemRuntimeInput.Initialize input)
        {
            State = State with { Phase = ItemRuntimePhase.Opening, ItemStart = input.Start, ItemEnd = input.End };
            Begin(new ItemCommand(input.Command, ItemCommandKind.Initialize, ItemCommandStage.Opening) { Start = input.Start });
            Await(ItemCommandStage.Opening, new ItemRuntimeAction.Open());
        }

        private void OnWarmUp(ItemRuntimeInput.WarmUp input)
        {
            if (State.Phase != ItemRuntimePhase.Open)
            {
                Complete(input.Command, ItemCommandResult.Ok);
                return;
            }

            Begin(
                new ItemCommand(input.Command, ItemCommandKind.WarmUp, ItemCommandStage.StartingRun)
                {
                    ClockPosition = input.ClockPosition,
                }
            );
            ContinueWarmUp();
        }

        private void OnPlay(ItemRuntimeInput.Play input)
        {
            if (State.Phase != ItemRuntimePhase.Open)
            {
                Complete(input.Command, ItemCommandResult.Ok);
                return;
            }

            Begin(
                new ItemCommand(input.Command, ItemCommandKind.Play, ItemCommandStage.StartingRun)
                {
                    ClockPosition = input.ClockPosition,
                    ClockPaused = input.ClockPaused,
                }
            );
            DropKeptFrames();
            ContinuePlay();
        }

        private void OnPause(ItemRuntimeInput.Pause input)
        {
            Begin(
                new ItemCommand(input.Command, ItemCommandKind.Pause, ItemCommandStage.PausingAudio)
                {
                    Progress = input.Progress,
                }
            );

            // The audio first, so the pause is heard at once.
            if (State.HasAudio)
                Await(ItemCommandStage.PausingAudio, new ItemRuntimeAction.PauseAudio());
            else
                FinishPause();
        }

        private void FinishPause()
        {
            FollowAudio(ItemCommandStage.PausingAudio);
            if (StillOfPause() is not { } start)
            {
                // A frame that has reached the sink answers a request that is open. One that has not is
                // held behind the gate for as long as the pause lasts, so the request is not left to it.
                if (State.FirstFrame is null || !Command.Progress.FrameShown)
                    EndRequest(StillFrameLanding.Superseded);
                Finish();
                return;
            }

            // The run is given up, and an open request goes on to the still run. [[frame-step-adr/D7]]
            RetireFirstFrame();

            // The item is paused. What is left is what a paused seek does once its audio is, so the frame
            // comes the same way, and the next play treats it as one. [[frame-step-adr/D7]]
            State = State with
            {
                Command = Command with
                {
                    Reposition = new ItemReposition(start, ItemGraphPolicy.Rebuild, Relaunch: false, Still: true),
                },
            };
            RepositionStop();
        }

        // Where the still run of a pause starts, or null for a pause that leaves the run it found. A
        // run that has shown a frame is paused on it. One that has not would hold its frame behind the
        // gate, with the picture from before it on screen. A seek the pause cut before it committed has
        // left the run stopped, at the old position and the old picture, which agree.
        // [[frame-step-adr/D7]]
        private TimeSpan? StillOfPause()
        {
            var showsNothing =
                State.Status == ItemRunStatus.Idle
                || (
                    State.Status == ItemRunStatus.Running
                    && (State.Pending & ItemWork.Graph) != 0
                    && !Command.Progress.FrameShown
                );
            if (State is not { Phase: ItemRuntimePhase.Open, Played: true, CanSeek: true } || !State.ShowsStills || !showsNothing)
                return null;

            // A wallclock runs on through the walk to the first frame, and nothing was played meanwhile.
            // An audio sink that masters the clock does not: the position has moved because sound was
            // heard, which can go on for long where the video has a gap or has ended. Going back to the
            // run's start would play that sound again.
            if (WallclockMasters)
                return State.RunStart;

            var at = Command.Progress.ClockPosition > State.RunStart ? Command.Progress.ClockPosition : State.RunStart;

            // The run stops at the item's end, and one started there would play on past it. This one is
            // as good as over, and raises its end as it is.
            return State.ItemEnd is { } end && State.RunStart < end && at >= end ? null : at;
        }

        private void OnSeek(ItemRuntimeInput.Seek input)
        {
            if (State.Phase != ItemRuntimePhase.Open)
            {
                Complete(input.Command, ItemCommandResult.Ok);
                return;
            }

            var command = new ItemCommand(input.Command, ItemCommandKind.Seek, ItemCommandStage.RepositionPausingAudio);
            Begin(command);
            var playsOn = PlaysOn(input.ClockPaused);
            BeginReposition(
                new ItemReposition(input.Target, ItemGraphPolicy.Rebuild, Relaunch: playsOn, Still: !playsOn)
                {
                    // [[frame-cache-adr/D5]]
                    Fills = !playsOn && input.WantsFrame,
                }
            );
        }

        // Unlike the other commands, one that cannot be done leaves alone what it finds: it comes from a
        // caller who can be told to wait. The landing says why. The command itself has not failed, as a
        // seek that fails has, after which the item cannot play. [[frame-step-adr/D9]]
        private void OnStep(ItemRuntimeInput.Step input)
        {
            var refusal = PlaysOn(input.ClockPaused) ? ItemRefusal.CannotStep : State.StepRefusal;
            if (refusal != ItemRefusal.None || AwaitsFrame)
            {
                Complete(input.Command, ItemCommandResult.Ok);
                AnswerUnopened(
                    input,
                    refusal != ItemRefusal.None ? StillFrameLanding.Refused(refusal) : StillFrameLanding.Busy
                );
                return;
            }

            // A run that reads the kept frames ends with the newest of them, which its pacer cannot tell from
            // the end of the item. So it is asked only for a frame it has. [[frame-cache-adr/D3]]
            var goesOn = GoesOnInStillRun(input.Direction);
            if (goesOn && State.ReadsWindow)
            {
                var answer = Ask(StillFrameBound.After(State.ShownFrame!.Value), input.Window);
                if (answer.Kind != PausedFrameAnswerKind.Miss)
                    Count(answer, input.Window);
                if (answer.Kind == PausedFrameAnswerKind.None)
                {
                    Complete(input.Command, ItemCommandResult.Ok);
                    AnswerUnopened(input, StillFrameLanding.None);
                    return;
                }
                goesOn = answer.Kind == PausedFrameAnswerKind.Hit;
            }

            if (State.Command is { } warmUp)
                End(warmUp, ItemCommandResult.Cancelled);
            if (!goesOn)
                EndStill(StillFrameLanding.Superseded);
            State = State with { OpenRequest = input.Command };

            // As for any command, the action of a walk that has been given up is waited for.
            if (State.IsBusy)
            {
                Begin(new ItemCommand(input.Command, ItemCommandKind.Step, ItemCommandStage.EndingWalk) { Deferred = input });
                return;
            }

            BeginStep(input);
        }

        // Whether a frame that was asked for has not landed, or a command that may ask for one is under
        // way. A warm-up shows none.
        private bool AwaitsFrame =>
            State.OpenRequest is not null
            || State.FirstFrame is not null
            || State.Still is { Delivery: not null } or { GoingBack: true }
            || State.Command is { } command && command is not { Kind: ItemCommandKind.WarmUp, IsWaiting: true };

        // Whether the next frame of the still run is the one a step wants. A seek past the item's end can
        // show a frame from inside it over a run with no end, and a step from that frame has one.
        // [[frame-step-adr/D9]]
        private bool GoesOnInStillRun(StepDirection direction) =>
            direction == StepDirection.Forward
            && State is { Status: ItemRunStatus.Running, Still: { Shown: true } still, ShownFrame: { } from }
            && EndOfRunFrom(still.Target) == EndOfRunFrom(from);

        private void BeginStep(ItemRuntimeInput.Step input)
        {
            Begin(
                new ItemCommand(input.Command, ItemCommandKind.Step, ItemCommandStage.RepositionPausingAudio)
                {
                    ClockPosition = input.ClockPosition,
                    Window = input.Window,
                }
            );
            if (!GoesOnInStillRun(input.Direction))
            {
                BeginReposition(
                    new ItemReposition(
                        input.ClockPosition,
                        ItemGraphPolicy.Rebuild,
                        Relaunch: false,
                        Still: true,
                        Step: input.Direction
                    )
                    {
                        Fills = true,
                    }
                );
                return;
            }

            State = State with { Still = State.Still! with { Stepped = true, Shown = false } };
            Finish();
            ReleaseStepAudio();
            AskForFrame(after: State.ShownFrame);
        }

        // The step's run has ended, and its frames have been flushed, so the frame on screen stays until the
        // step's own. [[frame-step-adr/D5]] [[frame-step-adr/D9]]
        private void AimStep(TimeSpan? shownByRun)
        {
            var from = shownByRun ?? State.ShownFrame;
            var reposition = Command.Reposition!.Value;
            var bound =
                from is not { } shown ? StillFrameBound.Covering(Command.ClockPosition)
                : reposition.Step == StepDirection.Backward ? StillFrameBound.Before(shown)
                : StillFrameBound.After(shown);
            var window = Command.Window;
            State = State with
            {
                ShownFrame = from,
                Command = Command with
                {
                    Reposition = reposition with { Target = bound.Time, Bound = bound },
                    Window = null,
                },
            };

            var answer = AskForReposition(bound, window);
            switch (answer.Kind)
            {
                case PausedFrameAnswerKind.Hit:
                    ReadFromWindow(bound, answer.Index, stepped: true);
                    break;
                case PausedFrameAnswerKind.None:
                    Finish();
                    break;
                default:
                    RepositionDeactivate();
                    break;
            }
        }

        // The run before the seek has ended, so the kept frames are the ones it left. Where they answer, the seek
        // commits here. [[frame-cache-adr/D6]]
        private void AimSeek(PausedFrameWindow? window)
        {
            var target = Command.Reposition!.Value.Target;
            var bound = StillFrameBound.Covering(target);
            State = State with { Command = Command with { Window = null } };

            var answer = AskForReposition(bound, window);
            if (answer.Kind == PausedFrameAnswerKind.Miss)
            {
                RepositionDeactivate();
                return;
            }

            SeatOnTarget(target);
            if (answer.Kind == PausedFrameAnswerKind.Hit)
                ReadFromWindow(bound, answer.Index, stepped: false);
            else
                Finish();
        }

        // An item that has faulted since shows nothing, and the reposition says so.
        private PausedFrameAnswer AskForReposition(StillFrameBound bound, PausedFrameWindow? window)
        {
            if (!State.ShowsStills)
                return default;

            var answer = Ask(bound, window);
            Count(answer, window);
            return answer;
        }

        // What the kept frames say to a request, whose run would stop where a walk's would.
        // [[frame-cache-adr/D2]]
        private PausedFrameAnswer Ask(StillFrameBound bound, PausedFrameWindow? window) =>
            window?.Ask(bound, ItemStartOrNone, EndOfRunFrom(bound.Time)) ?? default;

        private void Count(PausedFrameAnswer answer, PausedFrameWindow? window)
        {
            var counts = State.FrameCounts;
            State = State with
            {
                FrameCounts =
                    answer.Kind != PausedFrameAnswerKind.Miss ? counts with { Hits = counts.Hits + 1 }
                    : window is { Count: > 0 } ? counts with { MissesInWindow = counts.MissesInWindow + 1 }
                    : counts with { MissesWithoutWindow = counts.MissesWithoutWindow + 1 },
            };
        }

        // The run starts from where the last one stopped, with nothing positioned for it. So the item stays
        // stopped, and whatever decodes next repositions first. [[frame-cache-adr/D3]]
        private void ReadFromWindow(StillFrameBound bound, int index, bool stepped)
        {
            State = State with
            {
                Still = new ItemStillRun(bound.Time, bound, StillFrameWalk.Toward(bound)) { Stepped = stepped, Kept = index },
            };
            Await(ItemCommandStage.RepositionStartingStill, StartOfRun(ItemGraphPolicy.Rebuild, holdForSettle: false, bound.Time));
        }

        // [[frame-cache-adr/D5]]
        private void DropKeptFrames()
        {
            if (!State.KeepsFrames)
                return;

            State = State with { KeepsFrames = false };
            Emit(new ItemRuntimeAction.DropKeptFrames());
        }

        private void OnRewind(ItemRuntimeInput.Rewind input)
        {
            if (State.Phase != ItemRuntimePhase.Open)
            {
                Complete(input.Command, ItemCommandResult.Ok);
                return;
            }

            // The runs that follow stop at the new item's end, even when the rewind is refused: the
            // playlist then rebuilds the item, and the rebuilt one fails to start.
            State = State with { ItemStart = input.Position, ItemEnd = input.End };
            if (input.Position > TimeSpan.Zero && IsPastTheEnd(input.Position))
            {
                Complete(input.Command, ItemCommandResult.Refused(ItemRefusal.PastTheEnd));
                return;
            }

            Begin(new ItemCommand(input.Command, ItemCommandKind.Rewind, ItemCommandStage.RepositionPausingAudio));
            BeginReposition(
                new ItemReposition(
                    input.Position,
                    State.GraphBuilt ? ItemGraphPolicy.Reuse : ItemGraphPolicy.Rebuild,
                    Relaunch: PlaysOn(input.ClockPaused)
                )
            );
        }

        // A reposition plays on only on an item that is playing: one that has played, with its
        // position clock running.
        private bool PlaysOn(bool clockPaused) => State.Played && !clockPaused;

        // The reposition in progress holds an item that has played: its position clock was read
        // paused. It leaves the item as a pause does, with the clocks paused, so the next play runs
        // both from the target. The controller freezes the position clock by itself at the end of
        // the stream, which leaves the runtime's own wallclock running, and a wallclock seated on
        // the target while it runs is ahead of the frames by the time the play comes (#739).
        private bool Holds => State.Played && Command.Reposition is { Relaunch: false };

        private bool IsPastTheEnd(TimeSpan start) => State.Duration > TimeSpan.Zero && start >= State.Duration;

        private void OnCallerCancelled(int id)
        {
            if (State.Command is not { } command || command.Id != id)
                return;

            // Waiting for a stop: the caller's command ends, and the stop goes on.
            if (command.IsWaiting)
            {
                End(command, ItemCommandResult.Cancelled);
                return;
            }

            // An action is under way, and the shell has passed the caller's token to it. The command
            // ends when the action does, whatever its outcome, so the caller's next command finds
            // nothing under way.
            State = State with { Command = command with { Abandoned = true } };
        }

        private void OnAttach()
        {
            if (State.Phase is ItemRuntimePhase.Disposing or ItemRuntimePhase.Disposed || State.Attached)
                return;

            State = State with { Attached = true };
            Emit(new ItemRuntimeAction.AttachClocks(State.DetachedOrigin));
        }

        private void OnDispose()
        {
            if (State.Phase is ItemRuntimePhase.Disposing or ItemRuntimePhase.Disposed || State.DisposeRequested)
                return;

            // An action under way is cut short, and the dispose begins once it has ended.
            if (State.Command is { IsWaiting: false } command)
            {
                State = State with { DisposeRequested = true };
                Emit(new ItemRuntimeAction.CutShort(command.Id));
                return;
            }

            if (State.Command is { } waiting)
                End(waiting, ItemCommandResult.Cancelled);

            EndStill(StillFrameLanding.Superseded);
            if (State.IsBusy)
                State = State with { DisposeRequested = true };
            else
                BeginDispose();
        }

        // ── An awaited action's outcome ─────────────────────────────────────

        private void OnOutcome(
            ItemActionOutcome outcome,
            Exception? error,
            ItemRuntimeInput.Opened? opened,
            ItemRunProgress? progress,
            PausedFrameWindow? window
        )
        {
            if (State.WalkAction != ItemWalkAction.None)
            {
                if (opened is null)
                    OnWalkOutcome(outcome, error);
                return;
            }

            // Nothing is awaited: a stray outcome changes nothing. Only Opened is an open's success.
            if (State.Command is not { IsWaiting: false } awaiting)
                return;
            if ((opened is not null) != (awaiting.Stage == ItemCommandStage.Opening && outcome == ItemActionOutcome.Ok))
                return;

            var ok = outcome == ItemActionOutcome.Ok;
            if (progress is { } read)
                State = State with { Command = awaiting = awaiting with { Progress = read } };
            if (awaiting.Stage == ItemCommandStage.RepositionReadingFrame)
                State = State with { Command = awaiting = awaiting with { Window = window } };
            TakeEffect(awaiting, ok, opened);
            var command = Command;

            if (!ok)
            {
                // A resume whose audio did not resume, behind shut gates, holds its run with the
                // clocks, which a reposition that failed before it may have left running.
                if (command.Stage == ItemCommandStage.ResumingAudio && State.Gates != ItemGates.Open)
                    Emit(new ItemRuntimeAction.PauseClocks());

                // The pause itself went through before its reposition began, and it is what the caller
                // asked for. [[frame-step-adr/D7]]
                if (
                    command is { Kind: ItemCommandKind.Pause, Reposition: not null, Abandoned: false }
                    && outcome == ItemActionOutcome.Failed
                    && !State.DisposeRequested
                )
                {
                    Emit(new ItemRuntimeAction.ReportStillFailed(error));
                    Land(StillFrameLanding.Failed(error));
                    Finish();
                    return;
                }
                End(
                    command,
                    outcome == ItemActionOutcome.Cancelled ? ItemCommandResult.Cancelled : ItemCommandResult.Failed(error)
                );
                return;
            }

            // A command whose caller has gone, or that a dispose is waiting for, goes no further. The
            // action that went through still gets what goes with it at once, so the runtime rests
            // playing, held with its clock, or with its run stopped.
            if (command.Abandoned || State.DisposeRequested)
            {
                FollowCutShort(command);
                End(command, ItemCommandResult.Cancelled);

                // The seek had committed and its run is up, so its picture still follows it, as the
                // position has. A dispose has ended the still run.
                if (command.Stage == ItemCommandStage.RepositionStartingStill)
                    StillStarted();
                return;
            }

            Continue();
        }

        // What the awaited action did to the state, whether or not the command goes on.
        private void TakeEffect(ItemCommand command, bool ok, ItemRuntimeInput.Opened? opened)
        {
            switch (command.Stage)
            {
                case ItemCommandStage.Opening:
                    State = ok
                        ? State with
                        {
                            Phase = ItemRuntimePhase.Open,
                            Resources = opened?.Resources ?? State.Resources,
                            Duration = opened?.Duration ?? TimeSpan.Zero,
                            HasMovingVideo = opened?.HasMovingVideo ?? false,
                            CanSeek = opened?.CanSeek ?? false,
                        }
                        : State with { Phase = ItemRuntimePhase.New };
                    break;

                case ItemCommandStage.StartingRun
                    or ItemCommandStage.RepositionStartingRun
                    or ItemCommandStage.RepositionStartingStill when ok:
                    var relaunch = command.Stage == ItemCommandStage.RepositionStartingRun;
                    RunStarted(relaunch ? command.Reposition!.Value.Graph : ItemGraphPolicy.Rebuild);
                    State = State with { Command = command with { SettleHeld = relaunch && Settles } };
                    break;

                case ItemCommandStage.StartingRun
                    or ItemCommandStage.RepositionStartingRun
                    or ItemCommandStage.RepositionStartingStill:
                    // A start that fails starts nothing.
                    State = State with { EndedBeforeStart = ItemWork.None, Still = null };
                    break;

                case ItemCommandStage.ActivatingAudio
                    or ItemCommandStage.ResumingAudio
                    or ItemCommandStage.RepositionActivatingAudio when ok:
                    State = State with { AudioActive = true };
                    break;

                case ItemCommandStage.RepositionDeactivatingAudio when ok:
                    State = State with { AudioActive = false };
                    break;
            }
        }

        // The run's work started with the action, and some of it may have ended already.
        private void RunStarted(ItemGraphPolicy graph) =>
            State = State with
            {
                Status = ItemRunStatus.Running,
                Pending = WorkOf(State) & ~State.EndedBeforeStart,
                EndedBeforeStart = ItemWork.None,
                Floor = TimeSpan.Zero,
                GraphBuilt = State.GraphBuilt || (graph == ItemGraphPolicy.Rebuild && State.HasGraph),
            };

        // What follows a pause or a resume of the audio sink at once: the gates and the clocks, and
        // for a reposition the stop of its run, with the clocks when it holds. An activation needs
        // nothing, since an activated sink plays only what reaches it through the gates, and nothing
        // does until they open.
        private void FollowAudio(ItemCommandStage stage)
        {
            switch (stage)
            {
                case ItemCommandStage.PausingAudio:
                    SetGates(ItemGates.Closed);
                    Emit(new ItemRuntimeAction.PauseClocks());
                    break;
                case ItemCommandStage.RepositionPausingAudio:
                    SetGates(ItemGates.Closed);
                    if (Holds)
                        Emit(new ItemRuntimeAction.PauseClocks());
                    StopRun();
                    break;
                case ItemCommandStage.ResumingAudio:
                    Emit(new ItemRuntimeAction.ResumeClocks());
                    SetGates(ItemGates.Open);
                    RaiseOwedEnd();
                    break;
            }
        }

        // What a command cut short still does after the action that went through. A reposition cut
        // after its audio pause stops its run, as its stop would have, and the next play repositions
        // where the clock stands (#714). A relaunch cut after its run started opens the gates over the
        // sink it activated, with the clock running. A play cut after its run started holds the run
        // behind the gates with the clocks paused, as a pause does, for the next play to resume. A
        // dispose that waits for the action opens no gate: what is held there would race the
        // cancellation to the sinks.
        private void FollowCutShort(ItemCommand command)
        {
            switch (command.Stage)
            {
                case ItemCommandStage.RepositionStartingRun or ItemCommandStage.ResumingAudio
                    when State.DisposeRequested:
                    break;
                case ItemCommandStage.RepositionStartingRun:
                    RequestFirstFrame();
                    SetGates(ItemGates.Open);
                    break;
                case ItemCommandStage.StartingRun when command.Kind == ItemCommandKind.Play:
                    Emit(new ItemRuntimeAction.PauseClocks());
                    break;
                default:
                    FollowAudio(command.Stage);
                    break;
            }
        }

        private void Continue()
        {
            switch (Command.Stage)
            {
                case ItemCommandStage.Opening:
                    AfterOpen();
                    break;
                case ItemCommandStage.PausingAudio:
                    FinishPause();
                    break;
                case ItemCommandStage.ActivatingAudio:
                    AfterFirstPlayActivation();
                    break;
                case ItemCommandStage.StartingRun:
                    if (Command.Kind == ItemCommandKind.WarmUp)
                        WaitForFirstFrame();
                    else if (State.Played)
                        ResumeOverRun();
                    else
                        FinishFirstPlay();
                    break;
                case ItemCommandStage.ResumingAudio:
                    FinishResume();
                    break;
                case ItemCommandStage.RepositionPausingAudio:
                    RepositionCloseAndStop();
                    break;
                case ItemCommandStage.RepositionReadingFrame:
                    if (Command.Reposition is { Step: null })
                        AimSeek(Command.Window);
                    else
                        AimStep(Command.Progress.ShownAt);
                    break;
                case ItemCommandStage.RepositionDeactivatingAudio:
                    RepositionSeek();
                    break;
                case ItemCommandStage.RepositionSeekingDemux:
                    RepositionCommit();
                    break;
                case ItemCommandStage.RepositionActivatingAudio:
                    if (Relaunches)
                        RepositionLaunch();
                    else
                        Await(ItemCommandStage.RepositionPausingAgain, new ItemRuntimeAction.PauseAudio());
                    break;
                case ItemCommandStage.RepositionPausingAgain:
                    RepositionHeld();
                    break;
                case ItemCommandStage.RepositionStartingStill:
                    Finish();
                    StillStarted();
                    break;
                case ItemCommandStage.RepositionStartingRun:
                    // The sink was activated before the run started, and an activated sink plays, so
                    // the gates open over sound whatever the resume below does.
                    RequestFirstFrame();
                    SetGates(ItemGates.Open);
                    if (State.HasAudio)
                        Await(ItemCommandStage.RepositionResumingAudio, new ItemRuntimeAction.ResumeAudio());
                    else
                        RepositionSettle();
                    break;
                case ItemCommandStage.RepositionResumingAudio:
                    RepositionSettle();
                    break;
                case ItemCommandStage.RepositionSettling:
                    RepositionDone();
                    break;
            }
        }

        // ── Open ────────────────────────────────────────────────────────────

        private void AfterOpen()
        {
            var start = Command.Start;
            if (start <= TimeSpan.Zero)
            {
                Finish();
                return;
            }

            // The item would open with nothing in it and end at once.
            if (IsPastTheEnd(start))
            {
                End(Command, ItemCommandResult.Refused(ItemRefusal.PastTheEnd));
                return;
            }

            // Before the first play a reposition holds: the warm-up that follows decodes from the
            // start (#639).
            BeginReposition(new ItemReposition(start, ItemGraphPolicy.Rebuild, Relaunch: false));
        }

        // ── Warm-up ─────────────────────────────────────────────────────────

        private void ContinueWarmUp()
        {
            // Only video has a cold start worth warming up, and only before the first play.
            if (State.Played || !State.HasVideo)
            {
                Finish();
                return;
            }

            switch (State.Status)
            {
                case ItemRunStatus.Stopping or ItemRunStatus.Stopped:
                    BeginReposition(new ItemReposition(Command.ClockPosition, ItemGraphPolicy.Rebuild, Relaunch: false));
                    break;
                case ItemRunStatus.Idle:
                    AwaitStartRun(ItemCommandStage.StartingRun, ItemGraphPolicy.Rebuild, holdForSettle: false);
                    break;
                default:
                    WaitForFirstFrame();
                    break;
            }
        }

        // The warm-up is over once a frame is waiting at the gate, or the run's pump or graph has
        // ended, a fault among them, so a run that will never decode one does not hold it. Nor does one
        // that the held audio blocks: no more video is read until the first play opens the gates,
        // and that play goes on from the run as it is (#885).
        private void WaitForFirstFrame()
        {
            if (State.FirstFrameSeen || State.AudioBlocks || (State.Pending & (ItemWork.Pump | ItemWork.Graph)) == ItemWork.None)
            {
                Finish();
                return;
            }

            SetStage(ItemCommandStage.WaitingForFirstFrame);
        }

        // ── Play ────────────────────────────────────────────────────────────

        private void ContinuePlay()
        {
            var command = Command;

            // A seek cut short left the run stopped. A play repositions where the clock stands
            // before it starts one (#714).
            if (State.Status is ItemRunStatus.Stopping or ItemRunStatus.Stopped)
            {
                BeginReposition(
                    new ItemReposition(command.ClockPosition, ItemGraphPolicy.Rebuild, Relaunch: PlaysOn(command.ClockPaused))
                );
                return;
            }

            if (!State.Played)
            {
                // The master clock's origin is seated before the audio sink activates, so an
                // audio-mastered clock does not rediscover it from the first buffer.
                Emit(new ItemRuntimeAction.SeatBaseline(command.ClockPosition));
                if (State.HasAudio)
                    Await(ItemCommandStage.ActivatingAudio, new ItemRuntimeAction.ActivateAudio());
                else
                    AfterFirstPlayActivation();
                return;
            }

            if (State.Status == ItemRunStatus.Idle)
            {
                AwaitStartRun(ItemCommandStage.StartingRun, ItemGraphPolicy.Rebuild, holdForSettle: false);
                return;
            }

            ResumeOverRun();
        }

        private void AfterFirstPlayActivation()
        {
            // A run the warm-up started is already behind the gates. One started here starts before
            // the clocks, so a play that ends before its run has started leaves them still.
            if (State.Status == ItemRunStatus.Idle)
            {
                State = State with { Floor = Command.ClockPosition };
                AwaitStartRun(ItemCommandStage.StartingRun, ItemGraphPolicy.Rebuild, holdForSettle: false);
                return;
            }

            FinishFirstPlay();
        }

        private void FinishFirstPlay()
        {
            Emit(new ItemRuntimeAction.StartClocks(Command.ClockPosition));
            SetGates(ItemGates.Open);
            State = State with { Played = true };
            // A still run that the play goes on over may have reached its end. [[frame-step-adr/D8]]
            RaiseOwedEnd();
            Finish();
        }

        // The audio sink first, as a pause pauses it first: a resume whose audio fails leaves the
        // clocks still and the gates shut, rather than the picture moving in silence.
        private void ResumeOverRun()
        {
            if (!State.HasAudio)
            {
                FinishResume();
                return;
            }

            // A reposition that failed after deactivating the sink left it inactive, and resuming
            // an inactive sink plays nothing.
            Await(
                ItemCommandStage.ResumingAudio,
                State.AudioActive ? new ItemRuntimeAction.ResumeAudio() : new ItemRuntimeAction.ActivateAudio()
            );
        }

        private void FinishResume()
        {
            FollowAudio(ItemCommandStage.ResumingAudio);
            Finish();
        }

        // ── Reposition ──────────────────────────────────────────────────────

        private void BeginReposition(ItemReposition reposition)
        {
            State = State with { Command = Command with { Reposition = reposition } };

            // No audio from before the break is heard, and then no frame reaches a sink. The audio
            // first, so a pause that fails leaves the item playing as it was.
            if (State.HasAudio && State.Played)
                Await(ItemCommandStage.RepositionPausingAudio, new ItemRuntimeAction.PauseAudio());
            else
                RepositionCloseAndStop();
        }

        private void RepositionCloseAndStop()
        {
            FollowAudio(ItemCommandStage.RepositionPausingAudio);
            RepositionStop();
        }

        private void RepositionStop()
        {
            StopRun();
            if (State.Pending != ItemWork.None)
            {
                SetStage(ItemCommandStage.Stopping);
                return;
            }

            RepositionAfterStop();
        }

        // Nothing of any run is pending from here until the next run starts.
        private void RepositionAfterStop()
        {
            // Nothing has been shown since the item was positioned if no run has begun since.
            var hasRun = State.Status != ItemRunStatus.Idle;
            State = State with
            {
                Run = State.Run + 1,
                Status = ItemRunStatus.Stopped,
                Floor = TimeSpan.Zero,
            };

            if ((State.Resources & ItemResources.Pacer) != 0)
                Emit(new ItemRuntimeAction.FlushPacer());

            switch (Command.Reposition)
            {
                case { Step: not null }:
                    if (hasRun)
                        Await(ItemCommandStage.RepositionReadingFrame, new ItemRuntimeAction.ReadShownFrame());
                    else
                        AimStep(shownByRun: null);
                    break;

                // A seek whose caller waits. [[frame-cache-adr/D6]]
                case { Fills: true }:
                    if (State.KeepsFrames)
                        Await(ItemCommandStage.RepositionReadingFrame, new ItemRuntimeAction.ReadShownFrame());
                    else
                        AimSeek(window: null);
                    break;
                default:
                    RepositionDeactivate();
                    break;
            }
        }

        private void RepositionDeactivate()
        {
            if (State.HasAudio && State.Played)
                Await(ItemCommandStage.RepositionDeactivatingAudio, new ItemRuntimeAction.DeactivateAudio());
            else
                RepositionSeek();
        }

        private void RepositionSeek()
        {
            var reposition = Command.Reposition!.Value;
            var target = reposition.Bound is { } bound ? StillFrameWalk.Toward(bound).Aim : reposition.Target;
            Await(ItemCommandStage.RepositionSeekingDemux, new ItemRuntimeAction.SeekDemux(target));
        }

        private void RepositionCommit()
        {
            var reposition = Command.Reposition!.Value;
            Emit(new ItemRuntimeAction.ResetDecoders());
            State = State with { Status = ItemRunStatus.Idle, Floor = reposition.Target, RunStart = reposition.Target };

            // A step moves the position when its frame lands, and not before. [[frame-step-adr/D5]]
            if (reposition.Step is null)
                SeatOnTarget(reposition.Target);

            // Only an item that has played activated the sink, and only one that has played plays on.
            if (State.HasAudio && State.Played)
                Await(ItemCommandStage.RepositionActivatingAudio, new ItemRuntimeAction.ActivateAudio());
            else if (Relaunches)
                RepositionLaunch();
            else
                RepositionHeld();
        }

        // The item is at the target from here, with nothing shown there yet.
        private void SeatOnTarget(TimeSpan target)
        {
            Emit(new ItemRuntimeAction.SeatClocks(target, Shared: State.Attached));
            State = State with
            {
                ShownFrame = null,
                DetachedOrigin = State.Attached ? State.DetachedOrigin : target,
            };
        }

        // The item is held at the target, its clocks and its audio sink still. A paused seek goes on
        // to show its frame, if the item has one it can show.
        private void RepositionHeld()
        {
            if (Command.Reposition is not { Still: true } reposition || !State.ShowsStills)
            {
                RepositionDone();
                return;
            }

            var bound = reposition.Bound ?? StillFrameBound.Covering(reposition.Target);
            State = State with
            {
                Still = new ItemStillRun(reposition.Target, bound, StillFrameWalk.Toward(bound))
                {
                    Stepped = reposition.Step is not null,
                    Fills = reposition.Fills,
                },
            };
            AwaitStartRun(ItemCommandStage.RepositionStartingStill, ItemGraphPolicy.Rebuild, holdForSettle: false);
        }

        // A reposition that would play on starts no run once the item has faulted: it holds, and
        // the owner ends the item. A run started here would decode into the pacer that failed.
        private bool Relaunches => Command.Reposition!.Value.Relaunch && !State.Faulted;

        private void RepositionLaunch() =>
            AwaitStartRun(
                ItemCommandStage.RepositionStartingRun,
                Command.Reposition!.Value.Graph,
                holdForSettle: Settles
            );

        private void RepositionSettle()
        {
            if (!Settles)
            {
                RepositionDone();
                return;
            }

            // The settle releases the hold however it ends.
            State = State with { Command = Command with { SettleHeld = false } };
            Await(ItemCommandStage.RepositionSettling, new ItemRuntimeAction.Settle());
        }

        // Only a wallclock master advances while the decoder walks to the target, so only it is
        // reseated on the destination frame, and only the pacer can hold that frame.
        private bool Settles => WallclockMasters && (State.Resources & ItemResources.Pacer) != 0;

        // The runtime owns a wallclock only where the audio sink does not master the item's clock.
        private bool WallclockMasters => (State.Resources & ItemResources.Clock) != 0;

        private void RepositionDone()
        {
            // Ended with its reposition, which says that the decoders are not where the clocks are.
            if (Command.Kind == ItemCommandKind.Step)
            {
                Finish();
                return;
            }

            State = State with { Command = Command with { Reposition = null } };
            switch (Command.Kind)
            {
                case ItemCommandKind.Play:
                    ContinuePlay();
                    break;
                case ItemCommandKind.WarmUp:
                    ContinueWarmUp();
                    break;
                default:
                    Finish();
                    break;
            }
        }

        // ── A still run ─────────────────────────────────────────────────────

        // The run of a walk is up. Its video passes to the pacer, which presents what it is asked
        // for and nothing else. [[frame-step-adr/D1]]
        private void StillStarted()
        {
            if (State.Still is not { } still)
                return;

            SetGates(ItemGates.Still);
            if (still.EndedBeforeStart is { } ended)
            {
                State = State with { Still = still with { EndedBeforeStart = null } };
                WalkFoundNothing(ended);
                return;
            }

            ReleaseStepAudio();
            AskForFrame(after: null);
        }

        // [[frame-step-adr/D4]]
        private void AskForFrame(TimeSpan? after)
        {
            var number = State.LastDelivery + 1;
            State = State with { LastDelivery = number, Still = State.Still! with { Delivery = number } };
            Emit(new ItemRuntimeAction.RequestStillFrame(new StillFrameRequest(number, after)));
            DropAudioThatBlocks();
        }

        // After a step a play has to start the audio at the frame shown, which is not where the run has it
        // from, so none of it is held. Held at its gate it would also keep the run from ending, and the
        // pacer from knowing that no frame is left for a forward step. [[frame-step-adr/D8]]
        private void ReleaseStepAudio()
        {
            if (State.Still is not { Stepped: true, AudioDropped: false } still || !State.HasAudio)
                return;

            State = State with { Still = still with { AudioDropped = true } };
            SetGates(ItemGates.StillWithoutAudio);
        }

        // The one pump feeds both decoders, so audio held at its gate can fill its queue and keep the
        // video behind it from being read.
        private void OnAudioBlocks(int run)
        {
            // A run that was stopped, or replaced by another, says nothing about this one.
            if (run != State.Run || !(State.IsStartingRun || State.Status == ItemRunStatus.Running))
                return;

            // Behind open gates the audio plays, and the wait ends by itself.
            if (State.Gates == ItemGates.Open)
                return;

            State = State with { AudioBlocks = true };
            DropAudioThatBlocks();
            if (State.Command is { Stage: ItemCommandStage.WaitingForFirstFrame })
                Finish();
        }

        // Only a frame that is asked for is worth the audio: with none outstanding the audio is held,
        // for the play that resumes with it. [[frame-step-adr/D2]]
        private void DropAudioThatBlocks()
        {
            if (!State.AudioBlocks || State.Still is not { AudioDropped: false, Delivery: not null } still)
                return;

            State = State with { Still = still with { AudioDropped = true } };
            SetGates(ItemGates.StillWithoutAudio);
        }

        private void OnStillWalkEnded(ItemRuntimeInput.StillWalkEnded ended)
        {
            // A run that was stopped, or replaced by one further back, says nothing about this one.
            if (State.Still is not { } still || ended.Run != State.Run)
                return;

            var outcome = ended.OnlyUntimed ? StillFrameOutcome.None : ended.Outcome;
            if (State.IsStartingRun)
                State = State with { Still = still with { EndedBeforeStart = outcome } };
            else if (State.Status == ItemRunStatus.Running)
                WalkFoundNothing(outcome);
        }

        private void WalkFoundNothing(StillFrameOutcome outcome)
        {
            var still = State.Still!;
            State = State with { Still = still with { Delivery = null } };
            if (outcome != StillFrameOutcome.BeganTooLate || still.Walk.FromSourceStart)
            {
                LandNoFrame();
                return;
            }

            // The aim alone moves. The bound, the audio's start and the clocks stay on the target.
            // [[frame-step-adr/D3]]
            State = State with
            {
                Still = State.Still! with
                {
                    Walk = still.Walk.Back(),
                    GoingBack = true,
                    AudioDropped = false,
                },
            };

            // The next run has its audio again, and the gate holds it from the first of it.
            if (State.Gates != ItemGates.Still)
                SetGates(ItemGates.Still);
            StopRun();
            if (State.Pending == ItemWork.None)
                WalkAfterStop();
        }

        // The picture a step found nothing past is still on screen, and the run is no longer at it, so the
        // next step or play starts one. [[frame-step-adr/D9]]
        private void LandNoFrame()
        {
            if (State.Still is { Stepped: true })
                EndStill(StillFrameLanding.None);
            else
                Land(StillFrameLanding.None);
        }

        // Nothing of any run is pending from here until the next walk's run starts.
        private void WalkAfterStop()
        {
            State = State with { Run = State.Run + 1, Status = ItemRunStatus.Stopped };
            Emit(new ItemRuntimeAction.FlushPacer());
            AwaitWalk(ItemWalkAction.SeekingDemux, new ItemRuntimeAction.SeekDemux(State.Still!.Walk.Aim));
        }

        private void OnWalkOutcome(ItemActionOutcome outcome, Exception? error)
        {
            var action = State.WalkAction;
            var ok = outcome == ItemActionOutcome.Ok;
            State = State with { WalkAction = ItemWalkAction.None };
            if (action == ItemWalkAction.StartingRun)
            {
                if (ok)
                    RunStarted(ItemGraphPolicy.Rebuild);
                else
                    State = State with { EndedBeforeStart = ItemWork.None };
            }

            if (State.Still is not { } still)
            {
                // Something ended the still run while the action was under way, and has waited for it.
                StopRun();
                if (State.DisposeRequested)
                {
                    BeginDispose();
                }
                else if (State.Command is { Deferred: { } deferred })
                {
                    State = State with { Command = null };
                    Carry(deferred);
                }
                return;
            }

            if (!ok)
            {
                EndStill(StillFrameLanding.Failed(error));
                return;
            }

            if (action == ItemWalkAction.StartingRun)
            {
                State = State with { Still = still with { GoingBack = false } };
                StillStarted();
                return;
            }

            Emit(new ItemRuntimeAction.ResetDecoders());
            State = State with { Status = ItemRunStatus.Idle, Floor = still.Target };
            AwaitWalk(ItemWalkAction.StartingRun, StartOfRun(ItemGraphPolicy.Rebuild, holdForSettle: false, still.Target));
        }

        private void OnStillFrameAnswered(ItemRuntimeInput.StillFrameAnswered answered)
        {
            // [[frame-step-adr/D4]]
            if (State.FirstFrame == answered.Number)
            {
                State = State with { FirstFrame = null };
                Land(answered.Landing);
                return;
            }

            if (State.Still is not { } still || still.Delivery != answered.Number)
                return;

            var landing = answered.Landing;
            State = State with { Still = still with { Delivery = null, Shown = landing.Kind == StillFrameLandingKind.Shown } };
            switch (landing.Kind)
            {
                case StillFrameLandingKind.Shown:
                    State = State with { ShownFrame = landing.Time };

                    // After a seek the clocks stay on the target, whatever the frame's own time.
                    // [[frame-step-adr/D5]]
                    if (still.Stepped)
                        Emit(new ItemRuntimeAction.SeatClocks(landing.Time, Shared: State.Attached));
                    Land(landing);
                    break;
                case StillFrameLandingKind.None:
                    LandNoFrame();
                    break;
                default:
                    Land(landing);
                    break;
            }
        }

        // Ends the still run, if there is one: its open request is answered, its run is stopped, and
        // an action of its walk is cut short. The run it leaves is stopped, so the next play
        // repositions at the position clock (#714).
        private void EndStill(StillFrameLanding landing)
        {
            if (State.Still is not { } still)
                return;

            Land(landing);
            State = State with { Still = null };
            if (still.Delivery is not null)
                Emit(new ItemRuntimeAction.RetireStillFrame());
            if (State.Gates is ItemGates.Still or ItemGates.StillWithoutAudio)
                SetGates(ItemGates.Closed);
            if (State.WalkAction != ItemWalkAction.None)
                Emit(new ItemRuntimeAction.CutWalkShort());
            if (still.Stepped)
                LeaveTheAim();
            StopRun();
        }

        // A step moves the decoders to its aim, and the clocks only once its frame lands. One that ends
        // before a run has started there leaves no place a run may start from: what comes next has to
        // reposition. A start that is under way and succeeds has its run stopped. [[frame-step-adr/D9]]
        private void LeaveTheAim()
        {
            if (State.Status == ItemRunStatus.Idle)
                State = State with { Status = ItemRunStatus.Stopped, Floor = TimeSpan.Zero };
        }

        // Whether a play can go on over the still run rather than reposition. A run whose frame has not
        // been shown has nothing to go on from, and one that has released its audio, as one that was stepped
        // has, would play on in silence. A step can also come back into the item over a run that has no end,
        // and that run would play on past it. One that reads the kept frames has nothing to play. The first
        // play of an item goes on too, by its own start-up, as it does over the run of a warm-up.
        // [[frame-step-adr/D8]] [[frame-cache-adr/D3]]
        private bool PlaysStillRun =>
            State
                is {
                    Phase: ItemRuntimePhase.Open,
                    Status: ItemRunStatus.Running,
                    Still: { Shown: true, AudioDropped: false } still,
                    ShownFrame: { } shown,
                    ReadsWindow: false
                }
            && (!still.Stepped || EndOfRunFrom(still.Target) == EndOfRunFrom(shown));

        // Everything a still run sets goes back in this one step, before the play awaits anything. From
        // here the item is paused as a pause leaves it, over a run whose first frame has been shown, so
        // the resume, and whatever cuts it short, needs no case of its own. An item that has not played is
        // left as its warm-up leaves it, with its frame shown. [[frame-step-adr/D8]]
        private void TurnStillIntoPausedRun()
        {
            State = State with { Still = null };
            SetGates(ItemGates.Closed);
            Emit(new ItemRuntimeAction.PlayStillRun());
        }

        // ── The request of a run that plays ─────────────────────────────────

        // The run a seek relaunched is up, and its gates are still shut, so nothing of it has reached
        // the pacer. An item with no moving video, or no pacer, has no frame to wait for, and the end of
        // the seek says so. [[frame-step-adr/D6]]
        private void RequestFirstFrame()
        {
            if (State.OpenRequest is null || !State.ShowsStills)
                return;

            // [[frame-step-adr/D4]]
            var number = State.LastDelivery + 1;
            State = State with { LastDelivery = number, FirstFrame = number };
            Emit(new ItemRuntimeAction.RequestFirstFrame(number));
        }

        private void RetireFirstFrame()
        {
            if (State.FirstFrame is null)
                return;

            State = State with { FirstFrame = null };
            Emit(new ItemRuntimeAction.RetireStillFrame());
        }

        // Ends the request that is open, if there is one, whatever run was to answer it.
        private void EndRequest(StillFrameLanding landing)
        {
            RetireFirstFrame();
            Land(landing);
        }

        // Answers a seek or a step whose request never opened, and leaves the one that is open alone.
        private void AnswerUnopened(ItemRuntimeInput.CommandInput input, StillFrameLanding landing)
        {
            if (input is ItemRuntimeInput.Seek { WantsFrame: true } or ItemRuntimeInput.Step)
                Emit(new ItemRuntimeAction.LandStillFrame(input.Command, landing));
        }

        // Answers the open request, if there is one. [[frame-step-adr/D6]]
        private void Land(StillFrameLanding landing)
        {
            if (State.OpenRequest is not { } asked)
                return;

            State = State with { OpenRequest = null };
            Emit(new ItemRuntimeAction.LandStillFrame(asked, landing));
        }

        // ── Work ────────────────────────────────────────────────────────────

        // The current run has played to its end. A still run's end is held: the player is paused on a
        // frame of it. The play that goes on over the run raises it, and any other command replaces the
        // run, whose successor meets an end of its own. [[frame-step-adr/D1]]
        private void OnRunEnd(int run)
        {
            if (State.RunEnd == ItemRunEnd.Raised)
                Emit(new ItemRuntimeAction.RaiseEndOfStream(run));
            else
                State = State with { RunEnd = ItemRunEnd.Owed };
        }

        // The run that was still plays. [[frame-step-adr/D8]]
        private void RaiseOwedEnd()
        {
            var owed = State.RunEnd == ItemRunEnd.Owed && State.Status == ItemRunStatus.Running && !State.Faulted;
            State = State with { RunEnd = ItemRunEnd.Raised };
            if (owed)
                Emit(new ItemRuntimeAction.RaiseEndOfStream(State.Run));
        }

        private void OnWorkEnded(ItemRuntimeInput.WorkEnded ended)
        {
            // Only the current run has work pending. Anything else is not work this runtime holds.
            if (
                ended.Run != State.Run
                || ended.Work is not (ItemWork.Pump or ItemWork.Graph or ItemWork.Recovery or ItemWork.EmptyEnd)
            )
            {
                return;
            }

            if (State.IsStartingRun)
            {
                if ((WorkOf(State) & ~State.EndedBeforeStart & ended.Work) != ItemWork.None)
                    OnWorkEndedBeforeStart(ended);
                return;
            }

            if ((State.Pending & ended.Work) == ItemWork.None)
                return;

            State = State with { Pending = State.Pending & ~ended.Work };

            if (ended.Ending == ItemWorkEnding.Faulted)
                OnWorkFault(ended);

            // A run that played to its end, and that nothing has stopped, has ended. One a stop
            // overtook is not reported: the stop is replacing it. Nor is one of an item that has
            // faulted: its owner is ending it.
            if (
                ended.Work is ItemWork.Graph or ItemWork.EmptyEnd
                && ended.Ending == ItemWorkEnding.Completed
                && State.Status == ItemRunStatus.Running
                && !State.Faulted
            )
            {
                OnRunEnd(ended.Run);
            }

            if (State.Command is { Stage: ItemCommandStage.WaitingForFirstFrame } && ended.Work is ItemWork.Pump or ItemWork.Graph)
                Finish();

            if (State.Pending != ItemWork.None || State.Status != ItemRunStatus.Stopping)
                return;

            State = State with { Status = ItemRunStatus.Stopped };
            if (State.Phase == ItemRuntimePhase.Disposing)
                FinishDispose();
            else if (State.Command is { Stage: ItemCommandStage.Stopping })
                RepositionAfterStop();
            else if (State.Still is { GoingBack: true })
                WalkAfterStop();
        }

        // Work of a run whose start is still under way has ended. The run is live and nothing has
        // stopped it, so its fault and its end of stream are reported now, as for a running run; the
        // start's outcome takes the work off what is pending.
        private void OnWorkEndedBeforeStart(ItemRuntimeInput.WorkEnded ended)
        {
            State = State with { EndedBeforeStart = State.EndedBeforeStart | ended.Work };

            if (ended.Ending == ItemWorkEnding.Faulted)
                OnWorkFault(ended);
            if (
                ended.Work is ItemWork.Graph or ItemWork.EmptyEnd
                && ended.Ending == ItemWorkEnding.Completed
                && !State.Faulted
            )
            {
                OnRunEnd(ended.Run);
            }
        }

        // A lateness-recovery walk's fault is recoverable: the walk is an optimisation, and the run
        // plays on. Any other piece's is the item's.
        private void OnWorkFault(ItemRuntimeInput.WorkEnded ended)
        {
            if (ended.Work == ItemWork.Recovery)
                Emit(new ItemRuntimeAction.ReportFault(ended.Run, ended.Work, ended.Error));
            else
                OnItemFault(ended.Run, ended.Work, ended.Error);
        }

        // The item has faulted. Its first fault is reported, and no end of stream follows it (#824).
        // Its run is stopped, so a pump parked on a full queue that a faulted graph no longer
        // drains ends (#713): at once, or, while an action of the command in progress is under way,
        // as soon as none is. The command goes on as it would have, and its caller hears how it
        // went; the owner hears of the fault.
        private void OnItemFault(int run, ItemWork work, Exception? error)
        {
            if (State.Phase == ItemRuntimePhase.Disposed || State.Faulted)
                return;

            State = State with { Faulted = true, StopOwed = true };
            Emit(new ItemRuntimeAction.ReportFault(run, work, error));
            EndRequest(StillFrameLanding.Failed(error));
            EndStill(StillFrameLanding.Failed(error));
        }

        // Stops the run a fault stopped, once no action is under way. A warm-up waiting for a first
        // frame the stopped run will not decode is over, as when the run ends before one.
        public void StopIfOwed()
        {
            if (!State.StopOwed || State.IsBusy)
                return;

            // After the stop, so no start that was under way can keep a frame past it.
            State = State with { StopOwed = false };
            StopRun();
            DropKeptFrames();
            if (State.Command is { Stage: ItemCommandStage.WaitingForFirstFrame })
                Finish();
        }

        private void OnFirstFrame()
        {
            State = State with { FirstFrameSeen = true };
            if (State.Command is { Stage: ItemCommandStage.WaitingForFirstFrame })
                Finish();
        }

        // Cancels the current run, once: its work goes on until it observes the cancellation.
        private void StopRun()
        {
            if (State.Status != ItemRunStatus.Running)
                return;

            Emit(new ItemRuntimeAction.CancelRun(State.Run));
            State = State with
            {
                Status = State.Pending == ItemWork.None ? ItemRunStatus.Stopped : ItemRunStatus.Stopping,
                AudioBlocks = false,
            };
        }

        private void AwaitStartRun(ItemCommandStage stage, ItemGraphPolicy graph, bool holdForSettle) =>
            Await(stage, StartOfRun(graph, holdForSettle, State.Floor));

        private ItemRuntimeAction.StartRun StartOfRun(ItemGraphPolicy graph, bool holdForSettle, TimeSpan floor)
        {
            StillRunStart? still = State.Still is { } run
                ? new(run.Bound, ItemStartOrNone, run.Walk.FromSourceStart) { Fills = run.Fills, Kept = run.Kept }
                : null;
            State = State with
            {
                RunEnd = still is null ? ItemRunEnd.Raised : ItemRunEnd.Held,
                RunStart = floor,
                AudioBlocks = false,
                ReadsWindow = still?.Kept is not null,
                KeepsFrames = State.KeepsFrames || still is { Fills: true },
            };
            return new(State.Run, WorkOf(State), graph, floor, EndOfRunFrom(floor), holdForSettle, still);
        }

        private TimeSpan? ItemStartOrNone => State.ItemStart > TimeSpan.Zero ? State.ItemStart : null;

        // A run that starts at or past the item's end, after a seek, plays to the end of the source.
        private TimeSpan? EndOfRunFrom(TimeSpan start) => State.ItemEnd is { } end && start < end ? end : null;

        // ── Disposal ────────────────────────────────────────────────────────

        private void BeginDispose()
        {
            State = State with { Phase = ItemRuntimePhase.Disposing, DisposeRequested = false };
            EndStill(StillFrameLanding.Superseded);
            EndRequest(StillFrameLanding.Superseded);

            // The gates stay as they are. The cancellation ends a wait at a shut one, and opening it
            // would race with that: what waits there could reach the sinks of an item that is paused.
            StopRun();
            DropKeptFrames();
            if (State.Pending == ItemWork.None)
                FinishDispose();
        }

        private void FinishDispose()
        {
            var resources = State.Resources;

            // The pacer first, now that nothing delivers into it, then what the item shares, then the
            // rest in reverse allocation order.
            if ((resources & ItemResources.Pacer) != 0)
                Emit(new ItemRuntimeAction.Free(ItemResources.Pacer));
            if (State.HasAudio && (State.Attached || State.AudioActive))
                Emit(new ItemRuntimeAction.DeactivateAudio());
            if (State.Attached)
                Emit(new ItemRuntimeAction.StopClock());
            // The rest is the runtime's own, so the playlist need not wait for it to go on (#780).
            Emit(new ItemRuntimeAction.ReleaseShared());
            foreach (var resource in FreedAfterThePacer)
            {
                if ((resources & resource) != 0)
                    Emit(new ItemRuntimeAction.Free(resource));
            }

            State = State with
            {
                Phase = ItemRuntimePhase.Disposed,
                Resources = ItemResources.None,
                AudioActive = false,
            };
            Emit(new ItemRuntimeAction.CompleteDispose());
        }

        // ── Helpers ─────────────────────────────────────────────────────────

        private void Begin(ItemCommand command) => State = State with { Command = command };

        private void SetStage(ItemCommandStage stage) =>
            State = State with { Command = Command with { Stage = stage } };

        private void Await(ItemCommandStage stage, ItemRuntimeAction action)
        {
            SetStage(stage);
            _awaited = action;
        }

        private void AwaitWalk(ItemWalkAction stage, ItemRuntimeAction action)
        {
            State = State with { WalkAction = stage };
            _awaited = action;
        }

        private void Emit(ItemRuntimeAction action) => _actions.Add(action);

        private void SetGates(ItemGates gates)
        {
            Emit(new ItemRuntimeAction.SetGates(gates));
            State = State with { Gates = gates, AudioBlocks = State.AudioBlocks && gates != ItemGates.Open };
        }

        private void Complete(int command, ItemCommandResult result) =>
            Emit(new ItemRuntimeAction.CompleteCommand(command, result));

        private void Finish() => End(Command, ItemCommandResult.Ok);

        // Ends a command, handing its caller the result. A run it started to settle, and did not,
        // would hold its destination frame until the pacer's backstop gave up on it.
        private void End(ItemCommand command, ItemCommandResult result)
        {
            if (command.SettleHeld)
                Emit(new ItemRuntimeAction.ReleaseSettle());
            Complete(command.Id, result);
            State = State with { Command = null };

            if (command.Reposition is { Bound: not null })
                LeaveTheAim();

            // A seek or a step whose request no run is to answer has its answer in how it ended, and so has
            // the pause that took a request over.
            if (
                State is { OpenRequest: { } request, Still: null, FirstFrame: null }
                && (request == command.Id || command.Kind == ItemCommandKind.Pause)
                && !AwaitsWhatCutItShort(command, result)
            )
            {
                Land(
                    result.Outcome switch
                    {
                        ItemCommandOutcome.Ok when !State.Faulted => StillFrameLanding.None,
                        ItemCommandOutcome.Cancelled => StillFrameLanding.Superseded,
                        _ => StillFrameLanding.Failed(result.Error),
                    }
                );
            }
            StopIfOwed();
            if (State.DisposeRequested)
                BeginDispose();
        }

        // A seek that was to play on, or a pause that took its request over, cut short once it had
        // committed and before its run was up: the item is at the target with nothing shown. What cut it
        // short is on its way, and if that is a pause its still run shows the frame. [[frame-step-adr/D7]]
        private bool AwaitsWhatCutItShort(ItemCommand command, ItemCommandResult result) =>
            result.Outcome == ItemCommandOutcome.Cancelled
            && command is { Kind: ItemCommandKind.Pause } or { Reposition.Relaunch: true }
            && State is { Played: true, Status: ItemRunStatus.Idle, DisposeRequested: false, ShowsStills: true };
    }
}

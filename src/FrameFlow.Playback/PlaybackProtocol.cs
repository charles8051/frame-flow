// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback;

/// <summary>
/// The side-effect vocabulary of the primary playback state machine — the Mealy
/// output of <see cref="PlaybackProtocol"/>. Each value names <b>one</b> thing the
/// imperative shell must do on a transition; the shell (the dispatch loop in
/// <see cref="PlaybackControllerCore"/>) owns the IO, the session, the clock, the
/// ticker, and the sub-machines, and performs the effect each action names.
/// </summary>
/// <remarks>
/// <para>
/// The set is derived from what the playback machine's per-state effects historically
/// <i>did</i> (when they were Stateless <c>OnEntry</c>/<c>OnExit</c>/<c>InternalTransition</c>
/// handlers, before this core became the executor): create/initialize/dispose the session,
/// warm the decoder, play or pause it, start/stop the position ticker, freeze the clock at
/// end-of-stream, and the auto-chain "fire the next loading trigger."
/// The shell's interpreter (<see cref="PlaybackControllerCore"/>'s <c>RunPlaybackAsync</c>)
/// performs each. Keeping the session ABI and timing out of the core (mirroring ADR-0055's
/// decode protocol) is what lets the whole transition table be asserted from a scripted
/// transcript with nothing plugged in — no FFmpeg, no clock, no session.
/// </para>
/// <para>
/// <b>Auto-chain actions.</b> The loading substates auto-advance: <c>Initializing</c>
/// fires <c>HeadersReceived</c>, <c>Preparing</c> fires <c>MetadataParsed</c>,
/// <c>InitialBuffering</c> fires <c>BufferReady</c>. The core surfaces each as a
/// <see cref="FireTrigger"/> action carrying the trigger to re-enter
/// <see cref="PlaybackProtocol.Advance"/> with, so the chain is data in the transcript
/// rather than a re-entrant <c>FireAsync</c> buried in an entry handler.
/// </para>
/// </remarks>
internal enum PlaybackActionKind
{
    /// <summary>
    /// Create a fresh session via the factory (wired with the controller's callback
    /// channel). Carries no payload — the source rides the triggering
    /// <see cref="PlaybackTrigger.Load"/>, which the shell already holds.
    /// </summary>
    CreateSession,

    /// <summary>
    /// <c>await session.InitializeAsync(source)</c>, then capture the loaded
    /// <see cref="MediaInfo"/> / duration snapshot. Faults route to
    /// <see cref="PlaybackTrigger.FatalError"/> as a load failure (the shell records
    /// the pending load failure so <c>LoadAsync</c> returns it).
    /// </summary>
    InitializeSession,

    /// <summary>
    /// <c>await session.WarmUpAsync()</c> — pre-roll a video frame to the gate before
    /// Play opens it. A no-op for audio-only sources. Faults route to
    /// <see cref="PlaybackTrigger.FatalError"/> as an initial-buffering failure.
    /// </summary>
    WarmUp,

    /// <summary><c>await session.PlayAsync()</c> — start or resume forward playback.</summary>
    PlaySession,

    /// <summary><c>await session.PauseAsync()</c> — suspend the session at the current position.</summary>
    PauseSession,

    /// <summary>Start the position ticker worker (it samples the clock on a cadence).</summary>
    StartTicker,

    /// <summary>Stop the position ticker worker.</summary>
    StopTicker,

    /// <summary>
    /// Freeze the clock at end-of-stream so reported position stops climbing past
    /// duration. The documented ADR-0028 §1 exception to session-only clock mutation.
    /// </summary>
    FreezeClock,

    /// <summary>Dispose the session and clear the loaded-media snapshot.</summary>
    DisposeSession,

    /// <summary>
    /// Raise the <c>ErrorOccurred</c> observable with the error carried by the
    /// triggering <see cref="PlaybackTrigger.FatalError"/>.
    /// </summary>
    RaiseError,

    /// <summary>
    /// Auto-chain: re-enter <see cref="PlaybackProtocol.Advance"/> with the carried
    /// follow-up trigger. Models the loading substates' self-firing transitions without
    /// a re-entrant <c>FireAsync</c> in an entry handler.
    /// </summary>
    FireTrigger,
}

/// <summary>
/// One element of a <see cref="PlaybackDecision"/>'s ordered action list: the
/// <see cref="PlaybackActionKind"/> plus the single optional payload an action may
/// carry (today only <see cref="PlaybackActionKind.FireTrigger"/> carries one — the
/// follow-up trigger).
/// </summary>
/// <remarks>
/// Kept a single value type rather than a class hierarchy so the whole decision is a
/// plain comparable value an assertion can match cell-by-cell. Most actions carry no
/// payload; <see cref="FollowUp"/> is non-null exactly for <see cref="PlaybackActionKind.FireTrigger"/>.
/// </remarks>
internal readonly record struct PlaybackAction(PlaybackActionKind Kind, PlaybackTrigger? FollowUp = null)
{
    /// <summary>An action with no payload.</summary>
    public static PlaybackAction Of(PlaybackActionKind kind) => new(kind);

    /// <summary>
    /// A <see cref="PlaybackActionKind.FireTrigger"/> action carrying the auto-chain
    /// follow-up trigger the shell must re-enter <see cref="PlaybackProtocol.Advance"/> with.
    /// </summary>
    public static PlaybackAction Fire(PlaybackTrigger followUp) =>
        new(PlaybackActionKind.FireTrigger, followUp);
}

/// <summary>
/// One step of the playback Mealy machine: the destination state paired with the
/// ordered list of side-effect actions the shell must perform for the transition.
/// </summary>
/// <param name="Handled">
/// <see langword="false"/> when the trigger is not permitted from <paramref name="NextState"/>'s
/// source state under the current guard inputs — the shell preserves its existing
/// behavior (drop a stale internal trigger, or fail a user command with
/// <see cref="ErrorCategory.InvalidOperation"/>). When <see langword="false"/>,
/// <see cref="NextState"/> equals the source state and <see cref="Actions"/> is empty.
/// </param>
/// <param name="NextState">The state the machine moves to (equals the source when not handled).</param>
/// <param name="Actions">The ordered effects (source <c>OnExit</c> then destination <c>OnEntry</c>, plus any auto-chain actions).</param>
internal readonly record struct PlaybackDecision(
    bool Handled,
    InternalPlaybackState NextState,
    IReadOnlyList<PlaybackAction> Actions
)
{
    private static readonly IReadOnlyList<PlaybackAction> NoActions = [];

    /// <summary>A handled transition to <paramref name="next"/> with the given ordered actions.</summary>
    public static PlaybackDecision To(InternalPlaybackState next, params PlaybackAction[] actions) =>
        new(Handled: true, NextState: next, Actions: actions.Length == 0 ? NoActions : actions);

    /// <summary>The trigger is not permitted from <paramref name="current"/>; the shell drops or fails it.</summary>
    public static PlaybackDecision NotHandled(InternalPlaybackState current) =>
        new(Handled: false, NextState: current, Actions: NoActions);
}

/// <summary>
/// The guard input the playback transition table reads that is <b>not</b> part of the
/// <c>(state, trigger)</c> pair: whether a live session/source exists. The repeat mode is
/// not one — the session runs it. Passed as an immutable value so
/// <see cref="PlaybackProtocol.Advance"/> stays a total function of its arguments with
/// no hidden reads.
/// </summary>
/// <param name="HasSession">
/// Whether a session (and loaded source) currently exists. Gates the replay-from-Ended
/// path — a <see cref="PlaybackTrigger.Play"/> from <see cref="InternalPlaybackState.Ended"/>
/// with no session is an invalid operation, not a replay.
/// </param>
internal readonly record struct PlaybackInputs(bool HasSession = true);

/// <summary>
/// Which session, and which run of it, raised an internal trigger, or which is current when the
/// dispatch loop handles it.
/// </summary>
/// <param name="Generation">The generation the session was published under.</param>
/// <param name="Run">
/// The session's run number, as <see cref="IPlaybackSession.RunNumber"/> reports it.
/// </param>
internal readonly record struct TriggerOrigin(int Generation, int Run);

/// <summary>Whether an internal trigger still applies when the dispatch loop handles it.</summary>
internal enum TriggerFreshness
{
    /// <summary>Raised by the current run of the current session.</summary>
    Current,

    /// <summary>Raised by a session the controller has disposed since.</summary>
    StaleSession,

    /// <summary>
    /// An end-of-stream raised by a run a seek or rewind has replaced since, on the current
    /// session.
    /// </summary>
    StaleRun,
}

/// <summary>
/// The primary playback state machine expressed as a pure Mealy core:
/// <c>δ : (state, trigger, inputs) → (state', action[])</c>. This is the "sibling pattern
/// one layer up" ADR-0055 names — the 522-LOC transition table at the centre of the repo's
/// churn, lifted out of the Stateless <c>OnEntry</c>/<c>OnExit</c>/<c>InternalTransition</c>
/// callbacks into one total function so the table is asserted from a scripted transcript
/// (see <c>PlaybackProtocolTests</c>) with no FFmpeg, no session, no clock.
/// </summary>
/// <remarks>
/// <para>
/// <b>What stays in the shell.</b> Per ADR-0023 the channel-dispatch shell is unchanged —
/// this purifies only <i>what</i> it dispatches. The core owns no IO, no <c>await</c>, no
/// clock, no <c>Task</c>, and no mutable state across calls; every effect (create/dispose
/// the session, warm/play/pause it, start/stop the ticker, freeze the clock, raise
/// observables) is named as a <see cref="PlaybackAction"/> the shell performs.
/// </para>
/// <para>
/// <b>The load-bearing branches the review names (§2.1)</b> are each one cell here:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>end-of-stream:</b> <c>Playing</c>, <c>Paused</c> and <c>Rebuffering × LastFrameRendered</c>
/// all go to <c>Ended</c>. The session runs the repeat mode, so an end-of-stream it reports
/// means it has finished.
/// </description></item>
/// <item><description>
/// <b>error routing:</b> <c>FatalError</c> from any non-terminal state routes to
/// <c>Error</c> with <see cref="PlaybackActionKind.DisposeSession"/> + <see cref="PlaybackActionKind.RaiseError"/>.
/// <c>Error</c> accepts <c>Reset</c>, and <c>Load</c>, which resets and then loads.
/// <c>NothingToPlay</c> routes <c>Initializing</c> to <c>Ended</c> with no session: a reload that
/// found no item it could open, after the player had started one (#857).
/// </description></item>
/// <item><description>
/// <b>replay-from-Ended:</b> handled by the shell's higher-level <c>Play</c>-from-<c>Ended</c>
/// recovery (unload + reload + play); the protocol exposes the <c>Ended × Play</c> cell and
/// the <see cref="PlaybackInputs.HasSession"/> guard it consults. See
/// <see cref="PlaybackControllerCore.TryHandleReplayFromEndedAsync"/>.
/// </description></item>
/// <item><description>
/// <b>stale-trigger drop:</b> any unpermitted <c>(state, trigger)</c> returns
/// <see cref="PlaybackDecision.NotHandled"/>; the shell drops a stale internal trigger
/// silently and fails a user command with <see cref="ErrorCategory.InvalidOperation"/>,
/// exactly as before.
/// </description></item>
/// </list>
/// <para>
/// The error trigger is special-cased in the shell: it always fires (it carries exception
/// context that must reach <c>Error</c> regardless of the current state). The core reflects
/// that by handling <c>FatalError</c> from every state that permits it.
/// </para>
/// </remarks>
internal static class PlaybackProtocol
{
    /// <summary>
    /// Compute the transition for <paramref name="trigger"/> from <paramref name="state"/>
    /// under <paramref name="inputs"/>. Total function: every <c>(state, trigger)</c> pair
    /// resolves to a handled transition or <see cref="PlaybackDecision.NotHandled"/>; nothing
    /// throws for an unpermitted pair (that is the shell's stale-trigger/invalid-op surface).
    /// </summary>
    public static PlaybackDecision Advance(
        InternalPlaybackState state,
        PlaybackTrigger trigger,
        PlaybackInputs inputs
    )
    {
        // FatalError is permitted from every non-terminal state and always routes to Error
        // with the same teardown. Handle it uniformly up front so each state's switch below
        // only enumerates its non-error triggers (mirrors the shell special-case where the
        // error trigger fires regardless of current state).
        if (trigger == PlaybackTrigger.FatalError)
            return PermitsFatalError(state)
                ? PlaybackDecision.To(
                    InternalPlaybackState.Error,
                    PlaybackAction.Of(PlaybackActionKind.DisposeSession),
                    PlaybackAction.Of(PlaybackActionKind.RaiseError)
                )
                : PlaybackDecision.NotHandled(state);

        return state switch
        {
            InternalPlaybackState.Idle => trigger switch
            {
                // Load: enter Initializing. The entry creates+initializes the session,
                // captures the media snapshot, then auto-chains HeadersReceived.
                PlaybackTrigger.Load => PlaybackDecision.To(
                    InternalPlaybackState.Initializing,
                    PlaybackAction.Of(PlaybackActionKind.CreateSession),
                    PlaybackAction.Of(PlaybackActionKind.InitializeSession),
                    PlaybackAction.Fire(PlaybackTrigger.HeadersReceived)
                ),
                _ => PlaybackDecision.NotHandled(state),
            },

            InternalPlaybackState.Initializing => trigger switch
            {
                // Preparing entry has no IO — it immediately auto-chains MetadataParsed.
                PlaybackTrigger.HeadersReceived => PlaybackDecision.To(
                    InternalPlaybackState.Preparing,
                    PlaybackAction.Fire(PlaybackTrigger.MetadataParsed)
                ),
                // A reload of a player that has started an item found nothing it could open. It
                // ends as a live session ends at the same failure, with no session (#857).
                PlaybackTrigger.NothingToPlay => PlaybackDecision.To(
                    InternalPlaybackState.Ended,
                    PlaybackAction.Of(PlaybackActionKind.DisposeSession)
                ),
                PlaybackTrigger.Unload => ToUnloaded(),
                _ => PlaybackDecision.NotHandled(state),
            },

            InternalPlaybackState.Preparing => trigger switch
            {
                // InitialBuffering entry warms the decoder, then auto-chains BufferReady.
                PlaybackTrigger.MetadataParsed => PlaybackDecision.To(
                    InternalPlaybackState.InitialBuffering,
                    PlaybackAction.Of(PlaybackActionKind.WarmUp),
                    PlaybackAction.Fire(PlaybackTrigger.BufferReady)
                ),
                PlaybackTrigger.Unload => ToUnloaded(),
                _ => PlaybackDecision.NotHandled(state),
            },

            InternalPlaybackState.InitialBuffering => trigger switch
            {
                // BufferReady → Paused: the session hasn't started playing, so no pause
                // is issued (the OnEntryFrom(BufferReady) handler only logs).
                PlaybackTrigger.BufferReady => PlaybackDecision.To(InternalPlaybackState.Paused),
                // Play straight from buffering → Playing (start ticker + play session).
                PlaybackTrigger.Play => ToPlayingFromPlay(),
                PlaybackTrigger.Unload => ToUnloaded(),
                _ => PlaybackDecision.NotHandled(state),
            },

            InternalPlaybackState.Paused => trigger switch
            {
                PlaybackTrigger.Play => ToPlayingFromPlay(),
                // End-of-stream while paused: a skip on the last item (#182), or an end-of-stream
                // posted just before the pause was dispatched. The session runs the repeat mode
                // itself, so an end-of-stream it reports means it has finished whatever the mode.
                // End; the ticker already stopped on the way into Paused.
                PlaybackTrigger.LastFrameRendered => PlaybackDecision.To(
                    InternalPlaybackState.Ended,
                    PlaybackAction.Of(PlaybackActionKind.FreezeClock)
                ),
                PlaybackTrigger.Unload => ToUnloaded(),
                _ => PlaybackDecision.NotHandled(state),
            },

            InternalPlaybackState.Playing => trigger switch
            {
                PlaybackTrigger.Play => PlaybackDecision.To(InternalPlaybackState.Playing),
                // End-of-stream: the session has finished. A loop never reaches here — the
                // session rewinds its item in place and reports the loop instead (the
                // one-player-type record, decision 5).
                // Playing OnExit stops the ticker; Ended OnEntry freezes the clock.
                PlaybackTrigger.LastFrameRendered => PlaybackDecision.To(
                    InternalPlaybackState.Ended,
                    PlaybackAction.Of(PlaybackActionKind.StopTicker),
                    PlaybackAction.Of(PlaybackActionKind.FreezeClock)
                ),
                // Pause: Playing OnExit stops the ticker; Paused OnEntry(Pause) pauses the session.
                PlaybackTrigger.Pause => PlaybackDecision.To(
                    InternalPlaybackState.Paused,
                    PlaybackAction.Of(PlaybackActionKind.StopTicker),
                    PlaybackAction.Of(PlaybackActionKind.PauseSession)
                ),
                // BufferUnderrun → Rebuffering: ticker stops on exit; Rebuffering entry only logs.
                PlaybackTrigger.BufferUnderrun => PlaybackDecision.To(
                    InternalPlaybackState.Rebuffering,
                    PlaybackAction.Of(PlaybackActionKind.StopTicker)
                ),
                // Unload: ticker stops on exit, then Unloaded entry disposes the session.
                PlaybackTrigger.Unload => PlaybackDecision.To(
                    InternalPlaybackState.Unloaded,
                    PlaybackAction.Of(PlaybackActionKind.StopTicker),
                    PlaybackAction.Of(PlaybackActionKind.DisposeSession)
                ),
                _ => PlaybackDecision.NotHandled(state),
            },

            InternalPlaybackState.Rebuffering => trigger switch
            {
                // End-of-stream while rebuffering: the input ran out rather than resuming. The
                // ticker already stopped on the way in; Ended OnEntry freezes the clock (#547).
                PlaybackTrigger.LastFrameRendered => PlaybackDecision.To(
                    InternalPlaybackState.Ended,
                    PlaybackAction.Of(PlaybackActionKind.FreezeClock)
                ),
                // BufferReady → Playing: Playing OnEntry starts the ticker. This is NOT
                // the Play trigger, so EnterPlayingFromPlay (play the session) does not run.
                PlaybackTrigger.BufferReady => PlaybackDecision.To(
                    InternalPlaybackState.Playing,
                    PlaybackAction.Of(PlaybackActionKind.StartTicker)
                ),
                PlaybackTrigger.Pause => PlaybackDecision.To(
                    InternalPlaybackState.Paused,
                    PlaybackAction.Of(PlaybackActionKind.PauseSession)
                ),
                PlaybackTrigger.Unload => ToUnloaded(),
                _ => PlaybackDecision.NotHandled(state),
            },

            InternalPlaybackState.Ended => trigger switch
            {
                // Seek out of Ended → InitialBuffering. The InitialBuffering entry warms
                // and auto-chains BufferReady, same as the load path. (The shell routes the
                // Ended-seek through the playback machine, then drives the seek sub-machine.)
                PlaybackTrigger.Seek => PlaybackDecision.To(
                    InternalPlaybackState.InitialBuffering,
                    PlaybackAction.Of(PlaybackActionKind.WarmUp),
                    PlaybackAction.Fire(PlaybackTrigger.BufferReady)
                ),
                // Play from Ended is the replay-from-Ended path (handled by the shell's
                // higher-level recovery when a session exists). With no session it is an
                // invalid operation. The raw Stateless cell here is Ended → Playing.
                PlaybackTrigger.Play => inputs.HasSession
                    ? ToPlayingFromPlay()
                    : PlaybackDecision.NotHandled(state),
                PlaybackTrigger.Unload => ToUnloaded(),
                _ => PlaybackDecision.NotHandled(state),
            },

            InternalPlaybackState.Unloaded => trigger switch
            {
                PlaybackTrigger.Load => PlaybackDecision.To(
                    InternalPlaybackState.Initializing,
                    PlaybackAction.Of(PlaybackActionKind.CreateSession),
                    PlaybackAction.Of(PlaybackActionKind.InitializeSession),
                    PlaybackAction.Fire(PlaybackTrigger.HeadersReceived)
                ),
                PlaybackTrigger.Reset => PlaybackDecision.To(InternalPlaybackState.Idle),
                _ => PlaybackDecision.NotHandled(state),
            },

            InternalPlaybackState.Error => trigger switch
            {
                PlaybackTrigger.Reset => PlaybackDecision.To(InternalPlaybackState.Idle),
                // A load recovers from Error: it resets and then loads, in one step (#758).
                // The session was disposed on the way in, so the reset has no work of its own.
                PlaybackTrigger.Load => Advance(
                    Advance(state, PlaybackTrigger.Reset, inputs).NextState,
                    trigger,
                    inputs
                ),
                _ => PlaybackDecision.NotHandled(state),
            },

            _ => PlaybackDecision.NotHandled(state),
        };

        // ── Shared cells (states that share an identical destination + action list) ──

        // Unload from a state whose only exit work is "dispose the session" on the
        // Unloaded entry (the source state has no OnExit). Playing's Unload is NOT this —
        // it stops the ticker first — so it is spelled out inline above.
        static PlaybackDecision ToUnloaded() =>
            PlaybackDecision.To(
                InternalPlaybackState.Unloaded,
                PlaybackAction.Of(PlaybackActionKind.DisposeSession)
            );

        // Enter Playing via the Play trigger: Playing OnEntry starts the ticker AND the
        // OnEntryFrom(Play) handler plays the session. Order matches Stateless: the
        // unparameterised OnEntry (StartTicker) runs before the from-trigger OnEntry
        // (PlaySession).
        static PlaybackDecision ToPlayingFromPlay() =>
            PlaybackDecision.To(
                InternalPlaybackState.Playing,
                PlaybackAction.Of(PlaybackActionKind.StartTicker),
                PlaybackAction.Of(PlaybackActionKind.PlaySession)
            );
    }

    /// <summary>
    /// Whether an internal trigger raised by <paramref name="raisedBy"/> still applies once the
    /// dispatch loop handles it under <paramref name="current"/>.
    /// </summary>
    /// <remarks>
    /// A trigger from another session generation is stale. A seek does not replace the session,
    /// so the generation cannot tell an end-of-stream raised before a seek from one raised after
    /// it (#195). <see cref="PlaybackTrigger.LastFrameRendered"/> is also compared by run: one
    /// from a run the seek has replaced is stale. Other triggers report on the session, not the
    /// run, and are compared by generation only.
    /// </remarks>
    public static TriggerFreshness Freshness(
        PlaybackTrigger trigger,
        TriggerOrigin raisedBy,
        TriggerOrigin current
    )
    {
        if (raisedBy.Generation != current.Generation)
        {
            return TriggerFreshness.StaleSession;
        }

        return trigger == PlaybackTrigger.LastFrameRendered && raisedBy.Run != current.Run
            ? TriggerFreshness.StaleRun
            : TriggerFreshness.Current;
    }

    /// <summary>What becomes of a step the controller takes in <paramref name="state"/>.</summary>
    /// <param name="state">The controller's state.</param>
    /// <param name="direction">Which way.</param>
    /// <param name="hasSession">Whether there is a session.</param>
    /// <param name="refusal">
    /// What the session says keeps its media from being stepped, or that it holds none.
    /// </param>
    // [[frame-step-adr/D9]]
    internal static StepRoute RouteStep(
        InternalPlaybackState state,
        StepDirection direction,
        bool hasSession,
        ItemRefusal refusal
    ) =>
        state switch
        {
            // Paused can be on its way to another item, so the session decides once it gets there.
            InternalPlaybackState.Paused when hasSession => StepRoute.Session,
            InternalPlaybackState.Ended when hasSession => refusal != ItemRefusal.None ? StepRoute.Refused
                : direction == StepDirection.Forward ? StepRoute.NoFrame
                : StepRoute.SessionOutOfEnded,
            _ => StepRoute.InvalidState,
        };

    /// <summary>
    /// Whether <see cref="PlaybackTrigger.FatalError"/> is permitted from
    /// <paramref name="state"/>. Permitted from the loading substates, the Ready substates,
    /// and <c>Ended</c> — but not <c>Idle</c>, <c>Unloaded</c>, or <c>Error</c> (a fault
    /// there is a stale trigger the shell drops rather than a route to the error state).
    /// </summary>
    private static bool PermitsFatalError(InternalPlaybackState state) =>
        state
            is InternalPlaybackState.Initializing
                or InternalPlaybackState.Preparing
                or InternalPlaybackState.InitialBuffering
                or InternalPlaybackState.Paused
                or InternalPlaybackState.Playing
                or InternalPlaybackState.Rebuffering
                or InternalPlaybackState.Ended;
}

/// <summary>What the controller does with a step.</summary>
internal enum StepRoute
{
    /// <summary>It cannot be taken in this state, or there is nothing to step.</summary>
    InvalidState,

    /// <summary>The media cannot be stepped. The player stays where it is.</summary>
    Refused,

    /// <summary>There is no later frame. The player stays at its end.</summary>
    NoFrame,

    /// <summary>The session carries it out, or says why it does not.</summary>
    Session,

    /// <summary>The player leaves its end for Paused first, and then the session carries it out.</summary>
    SessionOutOfEnded,
}

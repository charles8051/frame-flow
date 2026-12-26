using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Core;
using Xunit;

namespace FrameFlow.Playback.Tests;

/// <summary>
/// Exhaustive, FFmpeg-free tests of the pure <see cref="PlaybackProtocol"/> Mealy core —
/// the playback transition table lifted out of the Stateless
/// <c>OnEntry</c>/<c>OnExit</c>/<c>InternalTransition</c> callbacks (ADR-0055's "sibling
/// pattern one layer up"; architecture review §2.1). Every transition cell is asserted
/// here from a scripted <c>(state, trigger, inputs)</c> transcript with nothing plugged in:
/// no session, no clock, no corpus media. This is the isolated test surface the review
/// found missing — before this, a repo-wide grep of <c>tests/</c> for the transition
/// machinery returned zero files and every transition was exercised only end-to-end under
/// <c>[RequiresFfmpegAndCorpusFact]</c>.
///
/// Style mirrors <see cref="LoopStallEvaluatorTests"/>: small pure values folded by hand,
/// asserting the next state and the ordered action list directly.
/// </summary>
public class PlaybackProtocolTests
{
    private static readonly PlaybackInputs Default = new(HasSession: true);
    private static readonly PlaybackInputs NoSession = new(HasSession: false);

    private static PlaybackDecision Advance(
        InternalPlaybackState state,
        PlaybackTrigger trigger,
        PlaybackInputs? inputs = null
    ) => PlaybackProtocol.Advance(state, trigger, inputs ?? Default);

    private static void AssertActions(
        PlaybackDecision decision,
        params PlaybackActionKind[] expected
    )
    {
        Assert.Equal(expected, decision.Actions.Select(a => a.Kind).ToArray());
    }

    // NOTE on test shape: the state/trigger/action enums are `internal` (visible here via
    // InternalsVisibleTo). xUnit requires public [Theory] methods, but a public method may
    // not take a less-accessible parameter type (CS0051) — so cases that vary over an
    // internal enum are written as a [Fact] iterating an in-body array rather than
    // [Theory]/[InlineData] over the enum. Cases that vary only over public types or ints
    // still use [Theory].

    // ─────────────────────────────────────────────────────────────────────
    // Idle
    // ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Idle_Load_EntersInitializing_CreatesAndInitializesThenChainsHeaders()
    {
        var d = Advance(InternalPlaybackState.Idle, PlaybackTrigger.Load);

        Assert.True(d.Handled);
        Assert.Equal(InternalPlaybackState.Initializing, d.NextState);
        AssertActions(
            d,
            PlaybackActionKind.CreateSession,
            PlaybackActionKind.InitializeSession,
            PlaybackActionKind.FireTrigger
        );
        // The auto-chain follow-up is HeadersReceived.
        Assert.Equal(PlaybackTrigger.HeadersReceived, d.Actions[^1].FollowUp);
    }

    [Fact]
    public void AStep_IsForTheSessionWhilePaused_AndIsSettledAtTheEnd_AndIsInvalidAnywhereElse()
    {
        foreach (var state in Enum.GetValues<InternalPlaybackState>())
        foreach (var direction in Enum.GetValues<StepDirection>())
        foreach (var refusal in new[] { ItemRefusal.None, ItemRefusal.CannotStep, ItemRefusal.CannotSeek })
        {
            var route = PlaybackProtocol.RouteStep(state, direction, hasSession: true, refusal);
            var expected = state switch
            {
                InternalPlaybackState.Paused => StepRoute.Session,
                InternalPlaybackState.Ended when refusal != ItemRefusal.None => StepRoute.Refused,
                InternalPlaybackState.Ended when direction == StepDirection.Forward => StepRoute.NoFrame,
                InternalPlaybackState.Ended => StepRoute.SessionOutOfEnded,
                _ => StepRoute.InvalidState,
            };
            Assert.Equal(expected, route);
            Assert.Equal(StepRoute.InvalidState, PlaybackProtocol.RouteStep(state, direction, hasSession: false, refusal));
        }
    }

    [Fact]
    public void Idle_RejectsEverythingButLoad()
    {
        // (Theory-style cases iterated in-body so the internal PlaybackTrigger enum never
        // appears in a public test signature — see the note above AssertActions.)
        PlaybackTrigger[] rejected =
        [
            PlaybackTrigger.Play,
            PlaybackTrigger.Pause,
            PlaybackTrigger.Seek,
            PlaybackTrigger.Unload,
            PlaybackTrigger.LastFrameRendered,
            PlaybackTrigger.BufferReady,
            PlaybackTrigger.FatalError,
        ];

        foreach (var trigger in rejected)
        {
            var d = Advance(InternalPlaybackState.Idle, trigger);
            Assert.False(d.Handled, $"Idle should reject {trigger}");
            Assert.Equal(InternalPlaybackState.Idle, d.NextState);
            Assert.Empty(d.Actions);
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Loading substages — the auto-chain
    // ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Initializing_HeadersReceived_EntersPreparing_ChainsMetadataParsed()
    {
        var d = Advance(InternalPlaybackState.Initializing, PlaybackTrigger.HeadersReceived);

        Assert.Equal(InternalPlaybackState.Preparing, d.NextState);
        AssertActions(d, PlaybackActionKind.FireTrigger);
        Assert.Equal(PlaybackTrigger.MetadataParsed, d.Actions[0].FollowUp);
    }

    [Fact]
    public void Initializing_NothingToPlay_EndsWithNoSession_AndRaisesNoError()
    {
        // A reload that found no item it could open ends the player, as a live session does at
        // the same failure (#857). No Error, no ErrorOccurred.
        var d = Advance(InternalPlaybackState.Initializing, PlaybackTrigger.NothingToPlay);

        Assert.Equal(InternalPlaybackState.Ended, d.NextState);
        AssertActions(d, PlaybackActionKind.DisposeSession);
    }

    [Fact]
    public void Preparing_MetadataParsed_EntersInitialBuffering_WarmsThenChainsBufferReady()
    {
        var d = Advance(InternalPlaybackState.Preparing, PlaybackTrigger.MetadataParsed);

        Assert.Equal(InternalPlaybackState.InitialBuffering, d.NextState);
        AssertActions(d, PlaybackActionKind.WarmUp, PlaybackActionKind.FireTrigger);
        Assert.Equal(PlaybackTrigger.BufferReady, d.Actions[^1].FollowUp);
    }

    [Fact]
    public void InitialBuffering_BufferReady_EntersPaused_NoSessionPauseIssued()
    {
        // From InitialBuffering the session has not started playing, so the
        // OnEntryFrom(BufferReady) handler only logs — no PauseSession action.
        var d = Advance(InternalPlaybackState.InitialBuffering, PlaybackTrigger.BufferReady);

        Assert.Equal(InternalPlaybackState.Paused, d.NextState);
        Assert.Empty(d.Actions);
    }

    [Fact]
    public void InitialBuffering_Play_EntersPlaying_StartsTickerThenPlays()
    {
        var d = Advance(InternalPlaybackState.InitialBuffering, PlaybackTrigger.Play);

        Assert.Equal(InternalPlaybackState.Playing, d.NextState);
        AssertActions(d, PlaybackActionKind.StartTicker, PlaybackActionKind.PlaySession);
    }

    [Fact]
    public void LoadingSubstages_Unload_DisposeSession()
    {
        InternalPlaybackState[] loading =
        [
            InternalPlaybackState.Initializing,
            InternalPlaybackState.Preparing,
            InternalPlaybackState.InitialBuffering,
        ];

        foreach (var from in loading)
        {
            var d = Advance(from, PlaybackTrigger.Unload);
            Assert.Equal(InternalPlaybackState.Unloaded, d.NextState);
            AssertActions(d, PlaybackActionKind.DisposeSession);
        }
    }

    [Fact]
    public void LoadingSubstages_FatalError_RouteToError_DisposeThenRaise()
    {
        InternalPlaybackState[] loading =
        [
            InternalPlaybackState.Initializing,
            InternalPlaybackState.Preparing,
            InternalPlaybackState.InitialBuffering,
        ];

        foreach (var from in loading)
        {
            var d = Advance(from, PlaybackTrigger.FatalError);
            Assert.Equal(InternalPlaybackState.Error, d.NextState);
            AssertActions(d, PlaybackActionKind.DisposeSession, PlaybackActionKind.RaiseError);
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Paused
    // ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Paused_Play_EntersPlaying_StartsTickerThenPlays()
    {
        var d = Advance(InternalPlaybackState.Paused, PlaybackTrigger.Play);

        Assert.Equal(InternalPlaybackState.Playing, d.NextState);
        AssertActions(d, PlaybackActionKind.StartTicker, PlaybackActionKind.PlaySession);
    }

    [Fact]
    public void Paused_Unload_DisposeSession()
    {
        var d = Advance(InternalPlaybackState.Paused, PlaybackTrigger.Unload);

        Assert.Equal(InternalPlaybackState.Unloaded, d.NextState);
        AssertActions(d, PlaybackActionKind.DisposeSession);
    }

    [Fact]
    public void Paused_RejectsUnpermitted()
    {
        PlaybackTrigger[] rejected =
        [
            PlaybackTrigger.Pause,
            PlaybackTrigger.Seek,
            PlaybackTrigger.BufferReady,
        ];

        foreach (var trigger in rejected)
        {
            var d = Advance(InternalPlaybackState.Paused, trigger);
            Assert.False(d.Handled, $"Paused should reject {trigger}");
            Assert.Equal(InternalPlaybackState.Paused, d.NextState);
        }
    }

    [Fact]
    public void Paused_LastFrameRendered_EntersEnded_FreezesClock()
    {
        // An end-of-stream can reach a paused controller: a playlist skip on its last item
        // while paused (#182), or an end-of-stream posted just before a pause was dispatched.
        // Dropping it left the player Paused with the stream already over. The ticker is
        // already stopped in Paused, so only the clock is frozen.
        var d = Advance(InternalPlaybackState.Paused, PlaybackTrigger.LastFrameRendered);

        Assert.True(d.Handled);
        Assert.Equal(InternalPlaybackState.Ended, d.NextState);
        AssertActions(d, PlaybackActionKind.FreezeClock);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Playing — the marquee loop-vs-end branch
    // ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Playing_LastFrameRendered_RepeatOff_EntersEnded_StopsTickerAndFreezesClock()
    {
        var d = Advance(InternalPlaybackState.Playing, PlaybackTrigger.LastFrameRendered, Default);

        Assert.True(d.Handled);
        Assert.Equal(InternalPlaybackState.Ended, d.NextState);
        AssertActions(d, PlaybackActionKind.StopTicker, PlaybackActionKind.FreezeClock);
    }

    [Fact]
    public void Playing_LastFrameRendered_EntersEnded_WhateverTheRepeatMode()
    {
        // The session runs the repeat mode, so an end-of-stream it reports means it has
        // finished. The table has no repeat input to read, and no loop cell (the
        // one-player-type record, decision 5).
        var d = Advance(InternalPlaybackState.Playing, PlaybackTrigger.LastFrameRendered);

        Assert.True(d.Handled);
        Assert.Equal(InternalPlaybackState.Ended, d.NextState);
        AssertActions(d, PlaybackActionKind.StopTicker, PlaybackActionKind.FreezeClock);
    }

    [Fact]
    public void Playing_Pause_EntersPaused_StopsTickerThenPausesSession()
    {
        var d = Advance(InternalPlaybackState.Playing, PlaybackTrigger.Pause);

        Assert.Equal(InternalPlaybackState.Paused, d.NextState);
        // OnExit(Playing) stops the ticker, then OnEntryFrom(Pause) pauses the session.
        AssertActions(d, PlaybackActionKind.StopTicker, PlaybackActionKind.PauseSession);
    }

    [Fact]
    public void Playing_BufferUnderrun_EntersRebuffering_StopsTicker()
    {
        var d = Advance(InternalPlaybackState.Playing, PlaybackTrigger.BufferUnderrun);

        Assert.Equal(InternalPlaybackState.Rebuffering, d.NextState);
        AssertActions(d, PlaybackActionKind.StopTicker);
    }

    [Fact]
    public void Playing_Unload_StopsTickerThenDisposes()
    {
        var d = Advance(InternalPlaybackState.Playing, PlaybackTrigger.Unload);

        Assert.Equal(InternalPlaybackState.Unloaded, d.NextState);
        // Unlike the other Unload cells, Playing stops the ticker (its OnExit) first.
        AssertActions(d, PlaybackActionKind.StopTicker, PlaybackActionKind.DisposeSession);
    }

    [Fact]
    public void Playing_FatalError_RouteToError()
    {
        var d = Advance(InternalPlaybackState.Playing, PlaybackTrigger.FatalError);

        Assert.Equal(InternalPlaybackState.Error, d.NextState);
        AssertActions(d, PlaybackActionKind.DisposeSession, PlaybackActionKind.RaiseError);
    }

    [Fact]
    public void Playing_RejectsUnpermitted()
    {
        PlaybackTrigger[] rejected =
        [
            PlaybackTrigger.Seek,
            PlaybackTrigger.BufferReady,
            PlaybackTrigger.HeadersReceived,
        ];

        foreach (var trigger in rejected)
        {
            var d = Advance(InternalPlaybackState.Playing, trigger);
            Assert.False(d.Handled, $"Playing should reject {trigger}");
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Rebuffering — note BufferReady→Playing must NOT play the session
    // ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Rebuffering_BufferReady_EntersPlaying_StartsTicker_DoesNotPlaySession()
    {
        // BufferReady is not the Play trigger, so EnterPlayingFromPlay (PlaySession)
        // does not run — only the unparameterised Playing OnEntry (StartTicker).
        var d = Advance(InternalPlaybackState.Rebuffering, PlaybackTrigger.BufferReady);

        Assert.Equal(InternalPlaybackState.Playing, d.NextState);
        AssertActions(d, PlaybackActionKind.StartTicker);
        Assert.DoesNotContain(d.Actions, a => a.Kind == PlaybackActionKind.PlaySession);
    }

    [Fact]
    public void Rebuffering_Pause_EntersPaused_PausesSession()
    {
        // Rebuffering has no OnExit (no ticker to stop — it was stopped entering
        // Rebuffering), so Pause only pauses the session via OnEntryFrom(Pause).
        var d = Advance(InternalPlaybackState.Rebuffering, PlaybackTrigger.Pause);

        Assert.Equal(InternalPlaybackState.Paused, d.NextState);
        AssertActions(d, PlaybackActionKind.PauseSession);
        Assert.DoesNotContain(d.Actions, a => a.Kind == PlaybackActionKind.StopTicker);
    }

    [Fact]
    public void Rebuffering_Unload_DisposeSession()
    {
        var d = Advance(InternalPlaybackState.Rebuffering, PlaybackTrigger.Unload);

        Assert.Equal(InternalPlaybackState.Unloaded, d.NextState);
        AssertActions(d, PlaybackActionKind.DisposeSession);
    }

    [Fact]
    public void Rebuffering_LastFrameRendered_EntersEnded_FreezesClock()
    {
        // The input can run out while the pacer is starved (#547). Dropping the end-of-stream
        // here would leave the player Rebuffering with nothing left to play. The ticker
        // stopped on the way into Rebuffering, so only the clock is frozen.
        var d = Advance(InternalPlaybackState.Rebuffering, PlaybackTrigger.LastFrameRendered);

        Assert.True(d.Handled);
        Assert.Equal(InternalPlaybackState.Ended, d.NextState);
        AssertActions(d, PlaybackActionKind.FreezeClock);
    }

    [Fact]
    public void Rebuffering_FatalError_RouteToError()
    {
        var d = Advance(InternalPlaybackState.Rebuffering, PlaybackTrigger.FatalError);
        Assert.Equal(InternalPlaybackState.Error, d.NextState);
        AssertActions(d, PlaybackActionKind.DisposeSession, PlaybackActionKind.RaiseError);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Ended — seek-out, replay-from-Ended, end terminal-ish behaviour
    // ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Ended_Seek_EntersInitialBuffering_WarmsThenChainsBufferReady()
    {
        var d = Advance(InternalPlaybackState.Ended, PlaybackTrigger.Seek);

        Assert.Equal(InternalPlaybackState.InitialBuffering, d.NextState);
        AssertActions(d, PlaybackActionKind.WarmUp, PlaybackActionKind.FireTrigger);
        Assert.Equal(PlaybackTrigger.BufferReady, d.Actions[^1].FollowUp);
    }

    [Fact]
    public void Ended_Play_WithSession_EntersPlaying()
    {
        // The raw Stateless cell is Ended → Playing. (The shell intercepts this and runs
        // the unload+reload+play replay recovery before firing; with a session present the
        // protocol still exposes the underlying permitted transition.)
        var d = Advance(InternalPlaybackState.Ended, PlaybackTrigger.Play, Default);

        Assert.True(d.Handled);
        Assert.Equal(InternalPlaybackState.Playing, d.NextState);
        AssertActions(d, PlaybackActionKind.StartTicker, PlaybackActionKind.PlaySession);
    }

    [Fact]
    public void Ended_Play_NoSession_IsInvalidOperation()
    {
        // replay-from-Ended guard: Play from Ended with no session/source is rejected
        // (the shell fails it with InvalidOperation rather than replaying).
        var d = Advance(InternalPlaybackState.Ended, PlaybackTrigger.Play, NoSession);

        Assert.False(d.Handled);
        Assert.Equal(InternalPlaybackState.Ended, d.NextState);
        Assert.Empty(d.Actions);
    }

    [Fact]
    public void Ended_Unload_DisposeSession()
    {
        var d = Advance(InternalPlaybackState.Ended, PlaybackTrigger.Unload);
        Assert.Equal(InternalPlaybackState.Unloaded, d.NextState);
        AssertActions(d, PlaybackActionKind.DisposeSession);
    }

    [Fact]
    public void Ended_FatalError_RouteToError()
    {
        // Ended DOES permit FatalError (a seek/replay launched from Ended can fault).
        var d = Advance(InternalPlaybackState.Ended, PlaybackTrigger.FatalError);
        Assert.Equal(InternalPlaybackState.Error, d.NextState);
        AssertActions(d, PlaybackActionKind.DisposeSession, PlaybackActionKind.RaiseError);
    }

    [Fact]
    public void Ended_RejectsUnpermitted()
    {
        PlaybackTrigger[] rejected =
        [
            PlaybackTrigger.Pause,
            PlaybackTrigger.BufferReady,
            PlaybackTrigger.LastFrameRendered,
            PlaybackTrigger.BufferUnderrun,
        ];

        foreach (var trigger in rejected)
        {
            var d = Advance(InternalPlaybackState.Ended, trigger);
            Assert.False(d.Handled, $"Ended should reject {trigger}");
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Unloaded — reload and reset
    // ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Unloaded_Load_EntersInitializing_SameAsIdleLoad()
    {
        var d = Advance(InternalPlaybackState.Unloaded, PlaybackTrigger.Load);

        Assert.Equal(InternalPlaybackState.Initializing, d.NextState);
        AssertActions(
            d,
            PlaybackActionKind.CreateSession,
            PlaybackActionKind.InitializeSession,
            PlaybackActionKind.FireTrigger
        );
        Assert.Equal(PlaybackTrigger.HeadersReceived, d.Actions[^1].FollowUp);
    }

    [Fact]
    public void Unloaded_Reset_EntersIdle_NoActions()
    {
        var d = Advance(InternalPlaybackState.Unloaded, PlaybackTrigger.Reset);
        Assert.Equal(InternalPlaybackState.Idle, d.NextState);
        Assert.Empty(d.Actions);
    }

    [Fact]
    public void Unloaded_RejectsUnpermitted()
    {
        PlaybackTrigger[] rejected =
        [
            PlaybackTrigger.Play,
            PlaybackTrigger.Pause,
            PlaybackTrigger.Seek,
            PlaybackTrigger.FatalError,
        ];

        foreach (var trigger in rejected)
        {
            var d = Advance(InternalPlaybackState.Unloaded, trigger);
            Assert.False(d.Handled, $"Unloaded should reject {trigger}");
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Error — reset, and load (#758)
    // ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Error_Reset_EntersIdle()
    {
        var d = Advance(InternalPlaybackState.Error, PlaybackTrigger.Reset);
        Assert.Equal(InternalPlaybackState.Idle, d.NextState);
        Assert.Empty(d.Actions);
    }

    [Fact]
    public void Error_Load_ResetsThenLoads()
    {
        // A load is how a caller leaves Error. It does what a reset followed by a load does.
        var reset = Advance(InternalPlaybackState.Error, PlaybackTrigger.Reset);
        var resetThenLoad = Advance(reset.NextState, PlaybackTrigger.Load);

        var d = Advance(InternalPlaybackState.Error, PlaybackTrigger.Load);

        Assert.Equal(InternalPlaybackState.Initializing, d.NextState);
        Assert.Equal(resetThenLoad.NextState, d.NextState);
        Assert.Equal([.. reset.Actions, .. resetThenLoad.Actions], d.Actions);
        AssertActions(
            d,
            PlaybackActionKind.CreateSession,
            PlaybackActionKind.InitializeSession,
            PlaybackActionKind.FireTrigger
        );
        Assert.Equal(PlaybackTrigger.HeadersReceived, d.Actions[^1].FollowUp);
    }

    [Fact]
    public void Error_RejectsEverythingButResetAndLoad()
    {
        PlaybackTrigger[] rejected =
        [
            PlaybackTrigger.Play,
            PlaybackTrigger.Unload,
            PlaybackTrigger.FatalError, // already in Error — a second fault is dropped
        ];

        foreach (var trigger in rejected)
        {
            var d = Advance(InternalPlaybackState.Error, trigger);
            Assert.False(d.Handled, $"Error should reject {trigger}");
            Assert.Equal(InternalPlaybackState.Error, d.NextState);
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // FatalError routing — exhaustive over every state (error routing branch)
    // ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void FatalError_RoutesToError_ExactlyFromPermittingStates()
    {
        // Exhaustive over every internal state: FatalError routes to Error from exactly
        // the seven states whose Stateless config carries Permit(FatalError, Error), and
        // is a dropped stale trigger from Idle / Unloaded / Error.
        (InternalPlaybackState From, bool ShouldRoute)[] cases =
        [
            (InternalPlaybackState.Initializing, true),
            (InternalPlaybackState.Preparing, true),
            (InternalPlaybackState.InitialBuffering, true),
            (InternalPlaybackState.Paused, true),
            (InternalPlaybackState.Playing, true),
            (InternalPlaybackState.Rebuffering, true),
            (InternalPlaybackState.Ended, true),
            (InternalPlaybackState.Idle, false),
            (InternalPlaybackState.Unloaded, false),
            (InternalPlaybackState.Error, false),
        ];

        foreach (var (from, shouldRoute) in cases)
        {
            var d = Advance(from, PlaybackTrigger.FatalError);

            Assert.Equal(shouldRoute, d.Handled);
            if (shouldRoute)
            {
                Assert.Equal(InternalPlaybackState.Error, d.NextState);
                AssertActions(
                    d,
                    PlaybackActionKind.DisposeSession,
                    PlaybackActionKind.RaiseError
                );
            }
            else
            {
                Assert.Equal(from, d.NextState);
                Assert.Empty(d.Actions);
            }
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // The whole table — every (state, trigger, inputs) cell
    // ─────────────────────────────────────────────────────────────────────

    private static readonly PlaybackInputs[] AllInputs =
    [
        new(HasSession: true),
        new(HasSession: false),
    ];

    private static bool Always(PlaybackInputs inputs) => true;

    /// <summary>
    /// The cells the table handles, each with the inputs it is handled under. The tests above
    /// assert what each does. Every other cell is not handled.
    /// </summary>
    private static readonly Dictionary<
        (InternalPlaybackState State, PlaybackTrigger Trigger),
        Func<PlaybackInputs, bool>
    > HandledCells = new()
    {
        [(InternalPlaybackState.Idle, PlaybackTrigger.Load)] = Always,

        [(InternalPlaybackState.Initializing, PlaybackTrigger.HeadersReceived)] = Always,
        [(InternalPlaybackState.Initializing, PlaybackTrigger.Unload)] = Always,
        [(InternalPlaybackState.Initializing, PlaybackTrigger.FatalError)] = Always,
        [(InternalPlaybackState.Initializing, PlaybackTrigger.NothingToPlay)] = Always,

        [(InternalPlaybackState.Preparing, PlaybackTrigger.MetadataParsed)] = Always,
        [(InternalPlaybackState.Preparing, PlaybackTrigger.Unload)] = Always,
        [(InternalPlaybackState.Preparing, PlaybackTrigger.FatalError)] = Always,

        [(InternalPlaybackState.InitialBuffering, PlaybackTrigger.BufferReady)] = Always,
        [(InternalPlaybackState.InitialBuffering, PlaybackTrigger.Play)] = Always,
        [(InternalPlaybackState.InitialBuffering, PlaybackTrigger.Unload)] = Always,
        [(InternalPlaybackState.InitialBuffering, PlaybackTrigger.FatalError)] = Always,

        [(InternalPlaybackState.Paused, PlaybackTrigger.Play)] = Always,
        [(InternalPlaybackState.Paused, PlaybackTrigger.LastFrameRendered)] = Always,
        [(InternalPlaybackState.Paused, PlaybackTrigger.Unload)] = Always,
        [(InternalPlaybackState.Paused, PlaybackTrigger.FatalError)] = Always,

        [(InternalPlaybackState.Playing, PlaybackTrigger.Play)] = Always,
        [(InternalPlaybackState.Playing, PlaybackTrigger.LastFrameRendered)] = Always,
        [(InternalPlaybackState.Playing, PlaybackTrigger.Pause)] = Always,
        [(InternalPlaybackState.Playing, PlaybackTrigger.BufferUnderrun)] = Always,
        [(InternalPlaybackState.Playing, PlaybackTrigger.Unload)] = Always,
        [(InternalPlaybackState.Playing, PlaybackTrigger.FatalError)] = Always,

        [(InternalPlaybackState.Rebuffering, PlaybackTrigger.BufferReady)] = Always,
        [(InternalPlaybackState.Rebuffering, PlaybackTrigger.LastFrameRendered)] = Always,
        [(InternalPlaybackState.Rebuffering, PlaybackTrigger.Pause)] = Always,
        [(InternalPlaybackState.Rebuffering, PlaybackTrigger.Unload)] = Always,
        [(InternalPlaybackState.Rebuffering, PlaybackTrigger.FatalError)] = Always,

        [(InternalPlaybackState.Ended, PlaybackTrigger.Seek)] = Always,
        [(InternalPlaybackState.Ended, PlaybackTrigger.Play)] = i => i.HasSession,
        [(InternalPlaybackState.Ended, PlaybackTrigger.Unload)] = Always,
        [(InternalPlaybackState.Ended, PlaybackTrigger.FatalError)] = Always,

        [(InternalPlaybackState.Unloaded, PlaybackTrigger.Load)] = Always,
        [(InternalPlaybackState.Unloaded, PlaybackTrigger.Reset)] = Always,

        [(InternalPlaybackState.Error, PlaybackTrigger.Reset)] = Always,
        [(InternalPlaybackState.Error, PlaybackTrigger.Load)] = Always,
    };

    [Fact]
    public void EveryCellOutsideTheTable_IsNotHandled_AndLeavesTheStateAlone()
    {
        // Every state, trigger and guard input. The shell drops a stale trigger and fails a
        // command on a cell that is not handled, so a cell handled by mistake would act on both.
        foreach (var state in Enum.GetValues<InternalPlaybackState>())
        foreach (var trigger in Enum.GetValues<PlaybackTrigger>())
        foreach (var inputs in AllInputs)
        {
            var expected = HandledCells.TryGetValue((state, trigger), out var when) && when(inputs);
            var d = PlaybackProtocol.Advance(state, trigger, inputs);

            Assert.True(expected == d.Handled, $"{state} × {trigger} under {inputs}: handled is {d.Handled}");
            if (!d.Handled)
            {
                Assert.Equal(state, d.NextState);
                Assert.Empty(d.Actions);
            }
        }

        // The function is total: a state outside the enum is not handled either, and does not throw.
        var unknown = (InternalPlaybackState)(-1);
        foreach (var trigger in Enum.GetValues<PlaybackTrigger>())
        {
            var d = PlaybackProtocol.Advance(unknown, trigger, Default);
            Assert.False(d.Handled);
            Assert.Equal(unknown, d.NextState);
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // End-to-end transcripts — drive the machine through whole flows by
    // following the FireTrigger auto-chain, the way the shell does.
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Drives a single externally-fired trigger to a settled state by following every
    /// <see cref="PlaybackActionKind.FireTrigger"/> auto-chain action, collecting the
    /// non-chain actions in order. This is exactly the shell's loop: perform the actions,
    /// and when one says "fire trigger X", re-enter Advance with X.
    /// </summary>
    private static (InternalPlaybackState Final, List<PlaybackActionKind> Effects) Drive(
        InternalPlaybackState start,
        PlaybackTrigger trigger,
        PlaybackInputs inputs
    )
    {
        var effects = new List<PlaybackActionKind>();
        var state = start;
        var pending = new Queue<PlaybackTrigger>();
        pending.Enqueue(trigger);

        var guard = 0;
        while (pending.Count > 0)
        {
            Assert.True(++guard < 100, "Auto-chain did not settle — possible cycle.");
            var t = pending.Dequeue();
            var d = PlaybackProtocol.Advance(state, t, inputs);
            if (!d.Handled)
                continue;
            state = d.NextState;
            foreach (var action in d.Actions)
            {
                if (action.Kind == PlaybackActionKind.FireTrigger)
                    pending.Enqueue(action.FollowUp!.Value);
                else
                    effects.Add(action.Kind);
            }
        }

        return (state, effects);
    }

    [Fact]
    public void Transcript_IdleToPaused_LoadAutoChainsThroughLoadingToPaused()
    {
        // Load fired from Idle should auto-chain Initializing → Preparing →
        // InitialBuffering → Paused, performing exactly: create, initialize, warm.
        var (final, effects) = Drive(InternalPlaybackState.Idle, PlaybackTrigger.Load, Default);

        Assert.Equal(InternalPlaybackState.Paused, final);
        Assert.Equal(
            new[]
            {
                PlaybackActionKind.CreateSession,
                PlaybackActionKind.InitializeSession,
                PlaybackActionKind.WarmUp,
            },
            effects.ToArray()
        );
    }

    [Fact]
    public void Transcript_PausedToEnded_PlayThenLastFrame_RepeatOff()
    {
        // From Paused: Play → Playing (start ticker, play). Then LastFrameRendered with
        // repeat Off → Ended (stop ticker, freeze clock).
        var (afterPlay, playEffects) = Drive(
            InternalPlaybackState.Paused,
            PlaybackTrigger.Play,
            Default
        );
        Assert.Equal(InternalPlaybackState.Playing, afterPlay);
        Assert.Equal(
            new[] { PlaybackActionKind.StartTicker, PlaybackActionKind.PlaySession },
            playEffects.ToArray()
        );

        var (afterEnd, endEffects) = Drive(
            afterPlay,
            PlaybackTrigger.LastFrameRendered,
            Default
        );
        Assert.Equal(InternalPlaybackState.Ended, afterEnd);
        Assert.Equal(
            new[] { PlaybackActionKind.StopTicker, PlaybackActionKind.FreezeClock },
            endEffects.ToArray()
        );
    }

    [Fact]
    public void Transcript_EndOfStreamWhilePaused_EndsWithoutStoppingTheTickerAgain()
    {
        // The ticker stopped on the way into Paused, so ending from there only freezes the
        // clock. A looping player never reaches this cell: its session rewinds instead of
        // reporting the end.
        var (final, effects) = Drive(
            InternalPlaybackState.Paused,
            PlaybackTrigger.LastFrameRendered,
            Default
        );

        Assert.Equal(InternalPlaybackState.Ended, final);
        Assert.Equal(new[] { PlaybackActionKind.FreezeClock }, effects.ToArray());
    }

    [Fact]
    public void Transcript_EndedSeek_ReturnsToPausedViaInitialBuffering()
    {
        // Seek out of Ended re-warms and settles back at Paused (ready to resume),
        // mirroring the load path's tail.
        var (final, effects) = Drive(InternalPlaybackState.Ended, PlaybackTrigger.Seek, Default);

        Assert.Equal(InternalPlaybackState.Paused, final);
        Assert.Equal(new[] { PlaybackActionKind.WarmUp }, effects.ToArray());
    }

    [Fact]
    public void Transcript_UnloadFromPlaying_StopsTickerAndDisposes_SettlesUnloaded()
    {
        var (final, effects) = Drive(
            InternalPlaybackState.Playing,
            PlaybackTrigger.Unload,
            Default
        );

        Assert.Equal(InternalPlaybackState.Unloaded, final);
        Assert.Equal(
            new[] { PlaybackActionKind.StopTicker, PlaybackActionKind.DisposeSession },
            effects.ToArray()
        );
    }

    [Fact]
    public void Advance_IsPure_SameInputsSameDecision()
    {
        // Determinism: identical (state, trigger, inputs) yields an equal decision every
        // time, with no carried state between calls.
        var a = Advance(InternalPlaybackState.Playing, PlaybackTrigger.LastFrameRendered, Default);
        var b = Advance(InternalPlaybackState.Playing, PlaybackTrigger.LastFrameRendered, Default);

        Assert.Equal(a.Handled, b.Handled);
        Assert.Equal(a.NextState, b.NextState);
        Assert.Equal(a.Actions.Select(x => x.Kind), b.Actions.Select(x => x.Kind));
    }

    // ── Trigger freshness (#195) ────────────────────────────────────────────

    [Fact]
    public void Freshness_EndOfStreamFromARunASeekReplaced_IsStale()
    {
        // A seek keeps the session and starts a new run. An end-of-stream the old run raised
        // must not end playback at the position the seek moved to.
        var freshness = PlaybackProtocol.Freshness(
            PlaybackTrigger.LastFrameRendered,
            raisedBy: new TriggerOrigin(Generation: 1, Run: 1),
            current: new TriggerOrigin(Generation: 1, Run: 2)
        );

        Assert.Equal(TriggerFreshness.StaleRun, freshness);
    }

    [Fact]
    public void Freshness_EndOfStreamFromTheCurrentRun_IsCurrent()
    {
        var freshness = PlaybackProtocol.Freshness(
            PlaybackTrigger.LastFrameRendered,
            raisedBy: new TriggerOrigin(Generation: 1, Run: 2),
            current: new TriggerOrigin(Generation: 1, Run: 2)
        );

        Assert.Equal(TriggerFreshness.Current, freshness);
    }

    [Fact]
    public void Freshness_TriggerFromAnotherSession_IsStaleSession()
    {
        foreach (
            var trigger in new[]
            {
                PlaybackTrigger.LastFrameRendered,
                PlaybackTrigger.FatalError,
                PlaybackTrigger.BufferUnderrun,
            }
        )
        {
            var freshness = PlaybackProtocol.Freshness(
                trigger,
                raisedBy: new TriggerOrigin(Generation: 1, Run: 2),
                current: new TriggerOrigin(Generation: 2, Run: 2)
            );

            Assert.Equal(TriggerFreshness.StaleSession, freshness);
        }
    }

    [Fact]
    public void Freshness_OtherTriggersFromAnEarlierRun_AreCurrent()
    {
        // A fault or buffering report is about the session, which the seek kept.
        foreach (
            var trigger in new[]
            {
                PlaybackTrigger.FatalError,
                PlaybackTrigger.BufferUnderrun,
                PlaybackTrigger.BufferReady,
            }
        )
        {
            var freshness = PlaybackProtocol.Freshness(
                trigger,
                raisedBy: new TriggerOrigin(Generation: 1, Run: 1),
                current: new TriggerOrigin(Generation: 1, Run: 2)
            );

            Assert.Equal(TriggerFreshness.Current, freshness);
        }
    }
}

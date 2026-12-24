namespace FrameFlow.Playback.Tests;

/// <summary>What a modelled runtime has of a still run, which shows one frame of a paused item.</summary>
internal enum StillRunModel
{
    /// <summary>The current run is not a still one.</summary>
    None,

    /// <summary>It is, and may yet have to start again further back.</summary>
    Showing,

    /// <summary>It is, and has started again further back.</summary>
    ShowingFurtherBack,

    /// <summary>It is, and its frame has landed, so a play goes on over it.</summary>
    Shown,
}

/// <summary>
/// A model of what a <see cref="SubstrateSession"/> does with its runs, shared by the rig's fake
/// item runtimes and the ordering explorer.
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><description>
///   A run launches at the first play, and at a seek or rewind that is not paused. Before its first
///   play a runtime is held as a paused one is, so a seek or rewind then does not launch a run (#639).
///   </description></item>
///   <item><description>
///   A paused rewind advances the run without launching. A paused seek starts a still run, which
///   raises no end-of-stream and can advance the run by itself as it goes further back. The next play
///   goes on over it once its frame has landed, and raises the end it reached meanwhile. A play before
///   that replaces it.
///   </description></item>
///   <item><description>
///   A pause leaves the run as it is, or, when that run has shown no frame, replaces it with a still one.
///   A runtime that has a still run is paused already.
///   </description></item>
///   <item><description>
///   A step does nothing while the runtime plays, or while a frame has not landed. Otherwise it starts a
///   still run, or asks one whose frame has landed for the next. One that finds no frame is modelled as
///   one whose frame never lands: neither raises an end, and a play over either starts a new run.
///   </description></item>
///   <item><description>
///   An end-of-stream comes only from a launched run that has not been stopped, once per run.
///   </description></item>
///   <item><description>
///   A seek or rewind can be cancelled before the run advances, which leaves the run as it was, or
///   after, which leaves the new run stopped.
///   </description></item>
/// </list>
/// </remarks>
/// <param name="Run">The run number, as <c>RunNumber</c> reports it.</param>
/// <param name="Launched">Whether the current run is running.</param>
/// <param name="Paused">Whether the runtime is paused, or has not played yet.</param>
/// <param name="EndRaised">Whether the current run has raised its end-of-stream.</param>
/// <param name="Disposed">Whether the runtime has been disposed.</param>
/// <param name="Still">What it has of a still run.</param>
/// <param name="EndHeld">Whether the current run reached its end while it was still, and has not raised it.</param>
internal sealed record PlaylistItemModel(
    int Run,
    bool Launched,
    bool Paused,
    bool EndRaised,
    bool Disposed,
    StillRunModel Still = StillRunModel.None,
    bool EndHeld = false
)
{
    /// <summary>A runtime that has opened and not played. It is held until its first play.</summary>
    public static PlaylistItemModel Opened { get; } = new(0, false, true, false, false);

    /// <summary>Whether the runtime can raise an end-of-stream now.</summary>
    public bool CanRaiseEndOfStream => Launched && !EndRaised && !Disposed;

    /// <summary>Whether a still run may start again further back now, with no command asking it to.</summary>
    public bool CanGoFurtherBack => Still == StillRunModel.Showing && !Disposed;

    /// <summary>Whether a still run's frame may land now.</summary>
    public bool CanLand => Still is StillRunModel.Showing or StillRunModel.ShowingFurtherBack && !Disposed;

    /// <summary>Whether a still run that a play would go on over may reach its end now, and hold it.</summary>
    public bool CanReachAnEndItHolds => Still == StillRunModel.Shown && !EndHeld && !Disposed;

    /// <summary>
    /// A play that succeeded: the run launches, or resumes, as one over a still run that is complete
    /// does. One over any other still run is a new run. A run that holds its end raises it now.
    /// </summary>
    public PlaylistItemModel Played() =>
        (Still is StillRunModel.None or StillRunModel.Shown ? this : RunAdvanced()) with
        {
            Launched = true,
            Paused = false,
            Still = StillRunModel.None,
        };

    /// <summary>
    /// A play that failed or was cancelled. Over a complete still run it leaves the run paused, which the
    /// next play resumes.
    /// </summary>
    public PlaylistItemModel PlayCutShort() =>
        Still == StillRunModel.Shown ? this with { Still = StillRunModel.None } : this;

    /// <summary>A pause that succeeded, and left the run it found.</summary>
    public PlaylistItemModel PausedNow() => this with { Paused = true };

    /// <summary>
    /// Whether a pause may find that the run has shown no frame: one that is going, or one a seek cut
    /// short left without a launch. A run that has ended is left as it is.
    /// </summary>
    public bool CanPauseBeforeItsFirstFrame => !Paused && !EndRaised && !Disposed;

    /// <summary>A pause that succeeded before the first frame: a new run, which shows it.</summary>
    public PlaylistItemModel PausedBeforeItsFirstFrame() =>
        RunAdvanced() with { Paused = true, Still = StillRunModel.Showing };

    /// <summary>A rewind that succeeded: a new run, launched unless paused.</summary>
    public PlaylistItemModel Repositioned() => RunAdvanced().Relaunched();

    /// <summary>A seek that succeeded: a new run, launched unless paused, and then a still one.</summary>
    public PlaylistItemModel Sought() => RunAdvanced().RelaunchedAfterASeek();

    /// <summary>Whether a step does anything.</summary>
    public bool CanStep => Paused && !CanLand && !Disposed;

    /// <summary>Whether a step may go on in the still run that is there.</summary>
    public bool CanStepOn => Still == StillRunModel.Shown && !Disposed;

    /// <summary>A step that seeks: a new run, which is a still one.</summary>
    public PlaylistItemModel Stepped() => RunAdvanced() with { Still = StillRunModel.Showing };

    /// <summary>A forward step over a still run whose frame has landed: the same run, for one frame more.</summary>
    public PlaylistItemModel SteppedOn() => this with { Still = StillRunModel.ShowingFurtherBack };

    /// <summary>A still run's frame has landed.</summary>
    public PlaylistItemModel Landed() => this with { Still = StillRunModel.Shown };

    /// <summary>A complete still run reached its end, which it holds.</summary>
    public PlaylistItemModel ReachedAnEndItHolds() => this with { EndHeld = true };

    /// <summary>A still run has started again further back.</summary>
    public PlaylistItemModel WentFurtherBack() => RunAdvanced() with { Still = StillRunModel.ShowingFurtherBack };

    /// <summary>
    /// A seek or rewind has stopped the run it interrupts and advanced the run number, and has not
    /// relaunched. A seek or rewind cancelled at this point leaves the new run stopped.
    /// </summary>
    public PlaylistItemModel RunAdvanced() =>
        this with
        {
            Run = Run + 1,
            Launched = false,
            EndRaised = false,
            Still = StillRunModel.None,
            EndHeld = false,
        };

    /// <summary>A rewind that had advanced the run finishes: it launches unless paused.</summary>
    public PlaylistItemModel Relaunched() => this with { Launched = !Paused };

    /// <summary>A seek that had advanced the run finishes: it launches, or, paused, starts a still run.</summary>
    public PlaylistItemModel RelaunchedAfterASeek() =>
        Relaunched() with { Still = Paused ? StillRunModel.Showing : StillRunModel.None };

    /// <summary>A seek or rewind cancelled after the run advanced: the new run is stopped.</summary>
    public PlaylistItemModel CancelledAfterTheRunAdvanced() => RunAdvanced();

    /// <summary>The current run raised its end-of-stream.</summary>
    public PlaylistItemModel RaisedEndOfStream() => this with { EndRaised = true, EndHeld = false };

    /// <summary>The runtime was disposed.</summary>
    public PlaylistItemModel DisposedNow() => this with { Launched = false, Disposed = true };
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.ExceptionServices;
using FrameFlow.Avalonia.Core;
using FrameFlow.Media;

namespace FrameFlow.Avalonia;

/// <summary>The outcome of running one <see cref="SurfaceLifecycle"/> transition.</summary>
/// <param name="Teardown">
/// Async teardown work started by <see cref="SurfaceWork.StopPresenting"/>, or
/// <see cref="Task.CompletedTask"/> when the step started none.
/// </param>
/// <param name="Fault">
/// What the synchronous steps threw, collapsed into a single exception or an
/// <see cref="AggregateException"/>, or <see langword="null"/> when none threw.
/// </param>
internal readonly record struct SurfaceTransitionResult(Task Teardown, Exception? Fault);

/// <summary>Per-step callbacks supplied to <see cref="SurfaceLifecycleShell.Apply"/>.</summary>
internal readonly record struct SurfaceWorkHandlers(
    Action? TakeOffScreen = null,
    Action<SurfaceLifecycle>? PublishState = null,
    Action? Unbind = null,
    Func<Task>? StopPresenting = null,
    Action<bool>? AfterStopPresenting = null,
    Action? BeforeReleaseTarget = null,
    Action? DisposeTarget = null,
    Action? ForgetTarget = null,
    Action? Create = null,
    Action? Borrow = null,
    Action? Bind = null,
    Action? StartPresenting = null,
    Action<SurfaceLifecycle>? AfterTransition = null
);

/// <summary>
/// Shared imperative shell over <see cref="SurfaceLifecycle"/> (ADR-0085): executes
/// <see cref="SurfaceWork"/> strictly in the core's order, runs every step even when an earlier
/// one throws, combines async teardown faults with step faults, and shares outgoing-sink claiming
/// and synchronous sink disposal across views and chrome controls.
/// </summary>
internal static class SurfaceLifecycleShell
{
    /// <summary>
    /// Executes <paramref name="transition"/>'s work in <see cref="SurfaceWork"/>'s order.
    /// Every step runs even when an earlier step throws because the core has already moved on.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The core refused the transition.</exception>
    public static SurfaceTransitionResult Apply(
        object owner,
        SurfaceTransition transition,
        in SurfaceWorkHandlers handlers,
        Predicate<Exception>? ignoreFault = null
    )
    {
        ObjectDisposedException.ThrowIf(transition.Refused, owner);

        var work = transition.Work;
        var teardown = Task.CompletedTask;
        List<Exception>? faults = null;

        if (work.HasFlag(SurfaceWork.TakeOffScreen) && handlers.TakeOffScreen is { } takeOffScreen)
            Run(takeOffScreen, ref faults);

        if (work.HasFlag(SurfaceWork.PublishState) && handlers.PublishState is { } publishState)
            Run(() => publishState(transition.Next), ref faults);

        if (work.HasFlag(SurfaceWork.Unbind) && handlers.Unbind is { } unbind)
            Run(unbind, ref faults);

        if (work.HasFlag(SurfaceWork.StopPresenting))
        {
            if (handlers.StopPresenting is { } stopPresenting)
            {
                try
                {
                    teardown = stopPresenting();
                }
                catch (Exception ex)
                {
                    teardown = Task.FromException(ex);
                }
            }

            if (handlers.AfterStopPresenting is { } afterStopPresenting)
            {
                var keepsTarget = (work & (SurfaceWork.DisposeTarget | SurfaceWork.ForgetTarget)) == 0;
                Run(() => afterStopPresenting(keepsTarget), ref faults);
            }
        }

        var releasesTarget = work.HasFlag(SurfaceWork.DisposeTarget) || work.HasFlag(SurfaceWork.ForgetTarget);
        if (releasesTarget && handlers.BeforeReleaseTarget is { } beforeReleaseTarget)
            Run(beforeReleaseTarget, ref faults);

        if (work.HasFlag(SurfaceWork.DisposeTarget) && handlers.DisposeTarget is { } disposeTarget)
            Run(disposeTarget, ref faults);

        if (work.HasFlag(SurfaceWork.ForgetTarget) && handlers.ForgetTarget is { } forgetTarget)
            Run(forgetTarget, ref faults);

        if (work.HasFlag(SurfaceWork.Create) && handlers.Create is { } create)
            Run(create, ref faults);

        if (work.HasFlag(SurfaceWork.Borrow) && handlers.Borrow is { } borrow)
            Run(borrow, ref faults);

        if (work.HasFlag(SurfaceWork.Bind) && handlers.Bind is { } bind)
            Run(bind, ref faults);

        if (work.HasFlag(SurfaceWork.StartPresenting) && handlers.StartPresenting is { } startPresenting)
            Run(startPresenting, ref faults);

        if (work != SurfaceWork.None && handlers.AfterTransition is { } afterTransition)
            Run(() => afterTransition(transition.Next), ref faults);

        if (faults is not null && ignoreFault is not null)
            faults.RemoveAll(ignoreFault);

        return new(teardown, CollapseFaults(faults));
    }

    /// <summary>Runs <paramref name="step"/> and captures any exception into <paramref name="faults"/>.</summary>
    public static void Run(Action step, ref List<Exception>? faults)
    {
        try
        {
            step();
        }
        catch (Exception ex)
        {
            (faults ??= []).Add(ex);
        }
    }

    /// <summary>
    /// Collapses collected faults into <see langword="null"/>, the single exception, or an
    /// <see cref="AggregateException"/>.
    /// </summary>
    public static Exception? CollapseFaults(List<Exception>? faults) =>
        faults switch
        {
            null or [] => null,
            [var one] => one,
            _ => new AggregateException(faults),
        };

    /// <summary>Rethrows <paramref name="fault"/> preserving its original stack trace.</summary>
    public static void ThrowIfFaulted(Exception? fault)
    {
        if (fault is not null)
            ExceptionDispatchInfo.Throw(fault);
    }

    /// <summary>
    /// Returns a task that completes when <paramref name="applied"/>'s teardown completes, then
    /// faults with <see cref="SurfaceTransitionResult.Fault"/> (or both faults aggregated).
    /// </summary>
    public static Task Combined(SurfaceTransitionResult applied) =>
        applied.Fault is null ? applied.Teardown : FaultAfterAsync(applied.Teardown, applied.Fault);

    /// <summary>
    /// Claims the sink a view's <c>Sink</c> setter is replacing so no player can be built against
    /// it during replacement, throwing <see cref="InvalidOperationException"/> when another holder
    /// already claims it. Returns <see langword="null"/> when there is no outgoing sink or its
    /// owner has already disposed it.
    /// </summary>
    public static IDisposable? ClaimOutgoingSink(IClaimableSink? outgoing, string sinkTypeName, string claimant)
    {
        if (outgoing is null)
            return null;

        IDisposable? lease;
        try
        {
            lease = outgoing.TryClaim(claimant);
        }
        catch (ObjectDisposedException)
        {
            // A caller's sink that its owner disposed while the view held it presents nothing,
            // whoever still feeds it, so there is nothing for a claim to protect.
            return null;
        }

        return lease
            ?? throw new InvalidOperationException(
                $"The video sink {sinkTypeName} is held by "
                    + $"{outgoing.Claimant ?? "a player or pass"}. Replacing it would leave that player "
                    + "feeding a sink no view presents: await DisposeAsync on the player or pass built "
                    + "against it before assigning Sink."
            );
    }

    /// <summary>
    /// Synchronously completes <see cref="IAsyncDisposable.DisposeAsync"/> for an owned sink
    /// whose disposal runs inline inside a UI-thread lifecycle transition.
    /// </summary>
    public static void DisposeSinkSync(IAsyncDisposable sink)
    {
        var disposeTask = sink.DisposeAsync();
        if (disposeTask.IsCompleted)
            disposeTask.GetAwaiter().GetResult();
        else
            disposeTask.AsTask().GetAwaiter().GetResult();
    }

    private static async Task FaultAfterAsync(Task teardown, Exception fault)
    {
        try
        {
            await teardown.ConfigureAwait(false);
        }
        catch (Exception teardownFault)
        {
            throw new AggregateException(fault, teardownFault);
        }

        ExceptionDispatchInfo.Throw(fault);
    }
}

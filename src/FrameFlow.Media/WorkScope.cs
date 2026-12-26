// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media.Core;

namespace FrameFlow.Media;

/// <summary>
/// Holds the work one run of an owner starts until that work ends (ADR-0086, decision 1). The
/// bookkeeping is the pure <see cref="WorkLedger"/>; this shell starts the work, cancels it and
/// waits for it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Start.</b> <see cref="TryStart"/> runs the work on the thread pool under the scope's own
/// cancellation, linked to the token the work also needs, and holds it until it ends, however it
/// ends. <see cref="TryStartInline"/> invokes the work's synchronous prefix on the caller's thread
/// before returning. Only its end lets it go. Once the scope is stopped, it starts nothing.
/// </para>
/// <para>
/// <b>Stop.</b> <see cref="StopAsync(CancellationToken)"/> cancels the work, waits for every piece of it to end, and
/// returns the faults it ended with that no stop has returned yet: every fault but a cancellation
/// the work was asked for, each once. The caller's token abandons only the caller's wait. The work
/// stays held and cancelled, and the next stop waits for it and returns its faults.
/// </para>
/// <para>
/// Work must not await its own scope's <see cref="StopAsync(CancellationToken)"/>: the stop waits for the work, which
/// would be waiting for the stop, and neither would end until that wait is abandoned.
/// </para>
/// <para>
/// <b>One run.</b> A scope serves one run. An owner gives each run a fresh scope, keeps every older
/// one that still holds work, and disposes by stopping them all.
/// </para>
/// <para>
/// <b>Threading.</b> Every member is safe to call from any thread.
/// </para>
/// </remarks>
internal sealed class WorkScope(bool cancelOnFirstFault = false)
{
    private readonly bool _cancelOnFirstFault = cancelOnFirstFault;
    private readonly object _gate = new();

    // Cancelled by the first stop (or first fault when cancelOnFirstFault is true), and never
    // disposed: it has no timer, and the link to it for a piece of work is removed when that work
    // ends, which leaves nothing registered on it.
    private readonly CancellationTokenSource _stop = new();

    // The task each piece of held work runs as, by the number the ledger gave it. Kept in step with
    // the ledger under _gate: added as the work starts, removed as it ends.
    private readonly Dictionary<long, Task> _held = [];
    private WorkLedger _ledger = WorkLedger.Empty;

    // The first stop's cancellation, which every stop waits for. Null until the first stop.
    private Task? _cancelled;

    // True once any piece of work ended by throwing (including a cancellation it was asked for).
    private bool _anyThrew;

    /// <summary>The names of the work still held, in the order it started.</summary>
    /// <remarks>What a dispose that has waited too long names (ADR-0086, decision 3.3).</remarks>
    public IReadOnlyList<string> Pending
    {
        get
        {
            lock (_gate)
                return _ledger.Pending;
        }
    }

    /// <summary>Whether the scope has been stopped, and so starts nothing more.</summary>
    public bool IsStopped
    {
        get
        {
            lock (_gate)
                return _ledger.Stopped;
        }
    }

    /// <summary>
    /// Whether any piece of work held by this scope ended by throwing an exception (including a
    /// cancellation it was asked for).
    /// </summary>
    public bool AnyThrew
    {
        get
        {
            lock (_gate)
                return _anyThrew;
        }
    }

    /// <summary>
    /// Raised once the scope has let a piece of work go, with the name it was started under, on the
    /// thread the work ended on. For tests: the signal that the end has been recorded.
    /// </summary>
    internal Action<string>? WorkEnded { get; set; }

    /// <summary>
    /// Starts <paramref name="work"/> on the thread pool and holds it until it ends, unless the
    /// scope has been stopped.
    /// </summary>
    /// <param name="name">What the work is, as <see cref="Pending"/> and a fault name it.</param>
    /// <param name="work">The work, given the token that cancels it.</param>
    /// <param name="cancellationToken">
    /// A token the work also needs. The work's token is cancelled by this one or by the stop,
    /// whichever comes first.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if the work started; <see langword="false"/> if the scope is stopped,
    /// in which case <paramref name="work"/> is not called.
    /// </returns>
    public bool TryStart(
        string name,
        Func<CancellationToken, Task> work,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(work);

        lock (_gate)
        {
            var (next, started) = _ledger.Start(name);
            if (started is not { } number)
                return false;
            _ledger = next;

            // HoldAsync owns the linked source from here and disposes it once the work has ended.
            // CA2000 cannot follow it into the task.
#pragma warning disable CA2000
            var linked = CreateLinked(cancellationToken);
#pragma warning restore CA2000
            var token = linked?.Token ?? _stop.Token;

            // With no token of its own, so the wrapper always runs and always reaches the end that
            // lets the work go, even for work whose token is cancelled before it starts. Its end
            // needs _gate, so it cannot be recorded before the task is added here.
            _held.Add(
                number,
                Task.Run(() => HoldAsync(number, name, work, token, linked), CancellationToken.None)
            );
            return true;
        }
    }

    /// <summary>
    /// Reserves a slot under the scope and invokes <paramref name="work"/> synchronously on the
    /// caller's thread (outside the scope's lock), holding it until its returned task ends, unless
    /// the scope has been stopped.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> if the work was started; <see langword="false"/> if the scope is
    /// stopped, in which case <paramref name="work"/> is not called.
    /// </returns>
    public bool TryStartInline(
        string name,
        Func<CancellationToken, Task> work,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(work);
        if (TryReserve(name, cancellationToken) is not { } reservation)
            return false;
        reservation.Start(work);
        return true;
    }

    /// <summary>
    /// Reserves a slot under the scope without invoking any work callback, so an owner can publish
    /// the scope under its own lock before calling <see cref="Reservation.Start"/> outside it.
    /// </summary>
    /// <remarks>
    /// Call <see cref="Reservation.Start"/> once for every non-null reservation; a stop waits for
    /// the reserved slot until the started work ends.
    /// </remarks>
    public Reservation? TryReserve(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        lock (_gate)
        {
            var (next, started) = _ledger.Start(name);
            if (started is not { } number)
                return null;
            _ledger = next;

            // RecordEnd owns the linked source from here and disposes it once the work has ended.
#pragma warning disable CA2000
            var linked = CreateLinked(cancellationToken);
#pragma warning restore CA2000
            var token = linked?.Token ?? _stop.Token;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _held.Add(number, completion.Task);
            return new Reservation(this, number, name, token, linked, completion);
        }
    }

    /// <summary>A slot reserved in a <see cref="WorkScope"/> via <see cref="TryReserve"/>.</summary>
    internal sealed class Reservation
    {
        private readonly WorkScope _scope;
        private readonly long _number;
        private readonly string _name;
        private readonly CancellationToken _token;
        private readonly LinkedCancellation? _linked;
        private readonly TaskCompletionSource _completion;
        private int _started;

        internal Reservation(
            WorkScope scope,
            long number,
            string name,
            CancellationToken token,
            LinkedCancellation? linked,
            TaskCompletionSource completion
        )
        {
            _scope = scope;
            _number = number;
            _name = name;
            _token = token;
            _linked = linked;
            _completion = completion;
        }

        /// <summary>
        /// Invokes <paramref name="work"/> synchronously on the caller's thread and holds the
        /// reserved slot until the returned task ends. May only be called once.
        /// </summary>
        public void Start(Func<CancellationToken, Task> work)
        {
            ArgumentNullException.ThrowIfNull(work);
            if (Interlocked.Exchange(ref _started, 1) != 0)
                throw new InvalidOperationException("A reserved WorkScope slot can only be started once.");

            Task task;
            try
            {
                task = work(_token);
            }
            catch (Exception ex)
            {
                _scope.RecordEnd(_number, _name, ex, _token, _linked, _completion);
                return;
            }

            if (task.IsCompleted)
            {
                _scope.RecordEnd(_number, _name, ExtractFault(task), _token, _linked, _completion);
                return;
            }

            _ = _scope.AwaitInlineAsync(_number, _name, task, _token, _linked, _completion);
        }
    }

    /// <summary>
    /// Waits until all work currently held by the scope (and any in-flight cancellation triggered
    /// by a stop or first fault) has ended, without requesting a stop.
    /// </summary>
    public async Task WaitForCompletionAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task[] waits;
            lock (_gate)
            {
                if (_held.Count == 0)
                {
                    if (_cancelled is null || _cancelled.IsCompleted)
                        return;
                    waits = [_cancelled];
                }
                else
                {
                    waits = _cancelled is null ? [.. _held.Values] : [_cancelled, .. _held.Values];
                }
            }

            await Task.WhenAll(waits).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Cancels the work, waits for every piece of it to end, and returns the faults it ended with.
    /// </summary>
    /// <param name="cancellationToken">
    /// Abandons this caller's wait, not the stop: the work stays cancelled and held, and the next
    /// call waits for it.
    /// </param>
    /// <returns>
    /// The faults the scope's work has ended with that no completed stop has returned, in the order
    /// it ended: all but a cancellation the work was asked for. A call whose wait was abandoned
    /// returns nothing, so the next one returns them.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was cancelled before the work had ended.
    /// </exception>
    public async Task<IReadOnlyList<WorkFault>> StopAsync(CancellationToken cancellationToken = default)
    {
        Task[] waits;
        lock (_gate)
        {
            (_ledger, var cancel) = _ledger.Stop();
            if (cancel)
                _cancelled = CancelAsync();
            waits = [_cancelled!, .. _held.Values];
        }

        // Nothing starts once the scope is stopped, so this is every piece of work there will be.
        // None of these faults: each records what its work ended with in the ledger.
        await Task.WhenAll(waits).WaitAsync(cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            (_ledger, var faults) = _ledger.TakeFaults();
            return faults;
        }
    }

    /// <summary>
    /// Cancels the work, waits for every piece of it to end, logs once through
    /// <paramref name="warn"/> if the wait exceeds <paramref name="warnAfter"/>, and returns the
    /// faults it ended with (#822).
    /// </summary>
    public Task<IReadOnlyList<WorkFault>> StopAsync(
        TimeSpan warnAfter,
        TimeProvider timeProvider,
        Action warn,
        CancellationToken cancellationToken = default
    ) => AwaitStopAsync(StopAsync(cancellationToken), warnAfter, timeProvider, warn);

    /// <summary>
    /// Waits for an already-started stop task, calling <paramref name="warn"/> once if it exceeds
    /// <paramref name="warnAfter"/>, and returns the faults the stop collected (#822).
    /// </summary>
    public static async Task<IReadOnlyList<WorkFault>> AwaitStopAsync(
        Task<IReadOnlyList<WorkFault>> stopping,
        TimeSpan warnAfter,
        TimeProvider timeProvider,
        Action warn
    )
    {
        await SlowWorkWarning
            .AwaitAsync(stopping, warnAfter, timeProvider, warn)
            .ConfigureAwait(false);
        return await stopping.ConfigureAwait(false);
    }

    /// <summary>
    /// Rethrows a single fault preserving its stack trace, or wraps multiple faults in an
    /// <see cref="AggregateException"/> (#822).
    /// </summary>
    public static void ThrowIfAny(IReadOnlyList<WorkFault> faults)
    {
        switch (faults)
        {
            case []:
                break;
            case [var one]:
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(one.Error);
                break;
            default:
                throw new AggregateException(faults.Select(static f => f.Error));
        }
    }

    /// <summary>
    /// Rethrows a single exception preserving its stack trace, or wraps multiple exceptions in an
    /// <see cref="AggregateException"/> (#822).
    /// </summary>
    public static void ThrowIfAny(IReadOnlyList<Exception>? exceptions)
    {
        switch (exceptions)
        {
            case null or []:
                break;
            case [var one]:
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(one);
                break;
            default:
                throw new AggregateException(exceptions);
        }
    }

    /// <summary>Runs one piece of work to its end, then lets it go.</summary>
    private async Task HoldAsync(
        long number,
        string name,
        Func<CancellationToken, Task> work,
        CancellationToken token,
        LinkedCancellation? linked
    )
    {
        Exception? error = null;
        try
        {
            await work(token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        RecordEnd(number, name, error, token, linked);
    }

    private async Task AwaitInlineAsync(
        long number,
        string name,
        Task task,
        CancellationToken token,
        LinkedCancellation? linked,
        TaskCompletionSource completion
    )
    {
        Exception? error = null;
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        RecordEnd(number, name, error, token, linked, completion);
    }

    private void RecordEnd(
        long number,
        string name,
        Exception? error,
        CancellationToken token,
        LinkedCancellation? linked,
        TaskCompletionSource? completion = null
    )
    {
        lock (_gate)
        {
            _ledger = _ledger.End(number, error, token.IsCancellationRequested);
            _held.Remove(number);
            if (error is not null)
                _anyThrew = true;
            if (_cancelOnFirstFault && WorkLedger.FaultOf(error, token.IsCancellationRequested) is not null)
            {
                (_ledger, var cancel) = _ledger.Stop();
                if (cancel)
                    _cancelled = CancelAsync();
            }
        }

        // Cancelled already, or never to be: the work that used it has ended.
        linked?.Dispose();
        WorkEnded?.Invoke(name);
        completion?.TrySetResult();
    }

    private LinkedCancellation? CreateLinked(CancellationToken cancellationToken) =>
        cancellationToken.CanBeCanceled
            ? LinkedCancellation.Create(_stop.Token, cancellationToken)
            : null;

    private static Exception? ExtractFault(Task task)
    {
        if (task.IsCompletedSuccessfully)
            return null;
        try
        {
            task.GetAwaiter().GetResult();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// Cancels the work asynchronously, so its cancellation callbacks, and whatever they run, run on
    /// the thread pool, not under <c>_gate</c> or on the stopping caller's thread. A callback that
    /// throws is kept as a fault.
    /// </summary>
    private async Task CancelAsync()
    {
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_gate)
                _ledger = _ledger.Fault("the stop's cancellation", ex);
        }
    }
}

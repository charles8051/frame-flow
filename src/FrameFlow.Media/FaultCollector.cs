// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.ExceptionServices;
using FrameFlow.Media.Core;

namespace FrameFlow.Media;

/// <summary>
/// Collects teardown and cleanup exceptions across steps that must all run, allocating only when
/// at least one step faults (#822).
/// </summary>
internal sealed class FaultCollector
{
    private List<Exception>? _faults;

    /// <summary>Whether at least one fault has been recorded.</summary>
    public bool HasFaults => _faults is { Count: > 0 };

    /// <summary>Records <paramref name="error"/>.</summary>
    public void Add(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        (_faults ??= []).Add(error);
    }

    /// <summary>Records the error from each fault in <paramref name="faults"/>.</summary>
    public void AddRange(IReadOnlyList<WorkFault> faults)
    {
        ArgumentNullException.ThrowIfNull(faults);
        for (int i = 0; i < faults.Count; i++)
            (_faults ??= []).Add(faults[i].Error);
    }

    /// <summary>Records each exception in <paramref name="errors"/>.</summary>
    public void AddRange(IEnumerable<Exception> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        foreach (var error in errors)
            Add(error);
    }

    /// <summary>Runs <paramref name="step"/> and captures any exception it throws.</summary>
    public void Run(Action step)
    {
        ArgumentNullException.ThrowIfNull(step);
        try
        {
            step();
        }
        catch (Exception ex)
        {
            Add(ex);
        }
    }

    /// <summary>Runs <paramref name="step"/> and captures any exception it throws.</summary>
    public async ValueTask RunAsync(Func<Task> step)
    {
        ArgumentNullException.ThrowIfNull(step);
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Add(ex);
        }
    }

    /// <summary>Runs <paramref name="step"/> and captures any exception it throws.</summary>
    public async ValueTask RunAsync(Func<ValueTask> step)
    {
        ArgumentNullException.ThrowIfNull(step);
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Add(ex);
        }
    }

    /// <summary>
    /// Returns <see langword="null"/> when empty, the single recorded exception, or an
    /// <see cref="AggregateException"/> containing all recorded exceptions.
    /// </summary>
    public Exception? ToException(string? aggregateMessage = null) =>
        _faults switch
        {
            null or [] => null,
            [var one] => one,
            _ => aggregateMessage is null
                ? new AggregateException(_faults)
                : new AggregateException(aggregateMessage, _faults),
        };

    /// <summary>
    /// Throws nothing when empty, rethrows the single recorded exception preserving its stack
    /// trace, or throws an <see cref="AggregateException"/> containing all recorded exceptions.
    /// </summary>
    public void ThrowIfAny(string? aggregateMessage = null)
    {
        if (ToException(aggregateMessage) is { } exception)
            ExceptionDispatchInfo.Throw(exception);
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Core;

namespace FrameFlow.Player;

/// <summary>
/// Thin imperative shell executing <see cref="ReconnectPolicy"/> delays on an injectable
/// <see cref="TimeProvider"/> (#940).
/// </summary>
internal sealed class ReconnectSupervisor
{
    private readonly ReconnectOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Func<double> _jitterSource;
    private readonly object _gate = new();
    private int _consecutiveFailures;

    internal ReconnectSupervisor(
        ReconnectOptions options,
        TimeProvider? timeProvider = null,
        Func<double>? jitterSource = null
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _jitterSource = jitterSource ?? (() => Random.Shared.NextDouble());
    }

    internal int ConsecutiveFailures
    {
        get
        {
            lock (_gate)
                return _consecutiveFailures;
        }
    }

    internal void Reset()
    {
        lock (_gate)
            _consecutiveFailures = 0;
    }

    /// <summary>
    /// Evaluates whether <paramref name="error"/> should trigger a reconnect, waits for the
    /// policy backoff delay on <see cref="_timeProvider"/>, and invokes
    /// <paramref name="reconnectAsync"/>. Returns <see langword="false"/> when policy gave up.
    /// </summary>
    internal async Task<bool> TryReconnectAsync(
        PlaybackError error,
        Func<CancellationToken, Task<Result>> reconnectAsync,
        CancellationToken cancellationToken = default
    )
    {
        if (!ReconnectPolicy.IsTransient(error.Category))
            return false;

        int attempt;
        lock (_gate)
        {
            attempt = ++_consecutiveFailures;
        }

        var decision = ReconnectPolicy.EvaluateFailure(
            _options,
            attempt,
            error.Category,
            _jitterSource()
        );
        if (decision.Action == ReconnectAction.GiveUp)
            return false;

        if (decision.Delay > TimeSpan.Zero)
            await Task.Delay(decision.Delay, _timeProvider, cancellationToken).ConfigureAwait(false);

        var outcome = await reconnectAsync(cancellationToken).ConfigureAwait(false);
        if (outcome.IsSuccess)
            Reset();
        return outcome.IsSuccess;
    }

    /// <summary>
    /// Runs bounded reconnect attempts according to <see cref="ReconnectPolicy"/> until
    /// <paramref name="reconnectAsync"/> succeeds, the policy gives up, a non-transient error
    /// occurs, or <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    internal async Task<bool> RunRecoveryLoopAsync(
        PlaybackError initialError,
        Func<CancellationToken, Task<Result>> reconnectAsync,
        CancellationToken cancellationToken = default
    )
    {
        var currentError = initialError;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!ReconnectPolicy.IsTransient(currentError.Category))
                return false;

            int attempt;
            lock (_gate)
            {
                attempt = ++_consecutiveFailures;
            }

            var decision = ReconnectPolicy.EvaluateFailure(
                _options,
                attempt,
                currentError.Category,
                _jitterSource()
            );
            if (decision.Action == ReconnectAction.GiveUp)
                return false;

            if (decision.Delay > TimeSpan.Zero)
                await Task.Delay(decision.Delay, _timeProvider, cancellationToken).ConfigureAwait(false);

            var outcome = await reconnectAsync(cancellationToken).ConfigureAwait(false);
            if (outcome.IsSuccess)
            {
                Reset();
                return true;
            }

            currentError = outcome.Error!;
        }

        return false;
    }
}

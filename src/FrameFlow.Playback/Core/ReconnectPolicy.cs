// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;

namespace FrameFlow.Playback.Core;

/// <summary>Action chosen by <see cref="ReconnectPolicy"/> after a playback failure.</summary>
internal enum ReconnectAction
{
    /// <summary>Stop retrying and surface the failure.</summary>
    GiveUp,

    /// <summary>Wait for the specified delay, then attempt reconnection.</summary>
    ReconnectAfterDelay,
}

/// <summary>Decision returned by <see cref="ReconnectPolicy"/>.</summary>
internal readonly record struct ReconnectDecision(
    ReconnectAction Action,
    TimeSpan Delay,
    int Attempt
);

/// <summary>
/// Pure backoff and retry policy for transient network or source stream drops (#940).
/// </summary>
internal static class ReconnectPolicy
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="category"/> represents a transient
    /// failure eligible for reconnect.
    /// </summary>
    public static bool IsTransient(ErrorCategory category) =>
        category is ErrorCategory.Network or ErrorCategory.Source;

    /// <summary>
    /// Evaluates whether to reconnect after failure number <paramref name="failureCount"/>
    /// (1-based) and computes the backoff delay.
    /// </summary>
    public static ReconnectDecision EvaluateFailure(
        ReconnectOptions options,
        int failureCount,
        ErrorCategory category,
        double jitterSample = 0.5
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        if (!options.Enabled || options.MaxAttempts == 0 || failureCount <= 0 || failureCount > options.MaxAttempts)
            return new ReconnectDecision(ReconnectAction.GiveUp, TimeSpan.Zero, failureCount);

        if (!IsTransient(category))
            return new ReconnectDecision(ReconnectAction.GiveUp, TimeSpan.Zero, failureCount);

        double baseMs = options.InitialDelay.TotalMilliseconds;
        double maxMs = options.MaxDelay.TotalMilliseconds;

        double scaledMs;
        if (failureCount == 1 || options.BackoffMultiplier == 1.0)
        {
            scaledMs = baseMs;
        }
        else
        {
            double exponent = Math.Pow(options.BackoffMultiplier, failureCount - 1);
            scaledMs = double.IsFinite(exponent) ? baseMs * exponent : maxMs;
        }

        if (!double.IsFinite(scaledMs) || scaledMs > maxMs)
            scaledMs = maxMs;

        double clampedSample = double.IsFinite(jitterSample)
            ? Math.Clamp(jitterSample, 0.0, 1.0)
            : 0.5;
        double jitterFactor = 1.0 + options.JitterRatio * (clampedSample * 2.0 - 1.0);
        double finalMs = Math.Clamp(scaledMs * jitterFactor, 0.0, maxMs);

        return new ReconnectDecision(
            ReconnectAction.ReconnectAfterDelay,
            TimeSpan.FromTicks((long)Math.Round(finalMs * TimeSpan.TicksPerMillisecond)),
            failureCount
        );
    }
}

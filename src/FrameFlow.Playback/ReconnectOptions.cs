// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Playback;

/// <summary>
/// Reconnect and exponential-backoff policy for transient stream failures (#940).
/// </summary>
public sealed record ReconnectOptions
{
    /// <summary>Default reconnect options (5 attempts, 500 ms to 30 s, 2x backoff).</summary>
    public static ReconnectOptions Default { get; } = new();

    /// <summary>Whether automatic reconnection is enabled.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Maximum number of reconnect attempts before giving up. Zero disables retries.</summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>Delay before the first reconnect attempt.</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Upper bound on backoff delay between attempts.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Exponential backoff multiplier applied after each failed attempt.</summary>
    public double BackoffMultiplier { get; init; } = 2.0;

    /// <summary>
    /// Symmetric jitter fraction in <c>[0.0, 1.0]</c> applied around the computed backoff delay.
    /// Defaults to <c>0.0</c> for deterministic backoff unless opted in.
    /// </summary>
    public double JitterRatio { get; init; }

    /// <summary>
    /// Validates option invariants, throwing <see cref="ArgumentOutOfRangeException"/> when any
    /// setting is invalid.
    /// </summary>
    public void Validate()
    {
        if (MaxAttempts < 0)
            throw new ArgumentOutOfRangeException(
                nameof(MaxAttempts),
                MaxAttempts,
                "MaxAttempts must be non-negative."
            );

        if (InitialDelay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(InitialDelay),
                InitialDelay,
                "InitialDelay must be positive."
            );

        if (MaxDelay < InitialDelay)
            throw new ArgumentOutOfRangeException(
                nameof(MaxDelay),
                MaxDelay,
                "MaxDelay must be greater than or equal to InitialDelay."
            );

        if (!double.IsFinite(BackoffMultiplier) || BackoffMultiplier < 1.0)
            throw new ArgumentOutOfRangeException(
                nameof(BackoffMultiplier),
                BackoffMultiplier,
                "BackoffMultiplier must be a finite number >= 1.0."
            );

        if (!double.IsFinite(JitterRatio) || JitterRatio is < 0.0 or > 1.0)
            throw new ArgumentOutOfRangeException(
                nameof(JitterRatio),
                JitterRatio,
                "JitterRatio must be within [0.0, 1.0]."
            );
    }
}

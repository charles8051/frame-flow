// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

namespace FrameFlow.Audio.OpenAL.Core;

/// <summary>Action chosen by <see cref="OpenAlDeviceRecoveryPolicy"/> during endpoint polling.</summary>
internal enum DeviceRecoveryAction
{
    /// <summary>No probe or recovery action is due.</summary>
    None,

    /// <summary>Reopen or rebuild the OpenAL device to attach to the healthy default endpoint.</summary>
    ReopenDefaultDevice,
}

/// <summary>Immutable timing and retry state for <see cref="OpenAlDeviceRecoveryPolicy"/>.</summary>
internal readonly record struct DeviceRecoveryState(
    TimeSpan? LastProbeAt,
    TimeSpan? LastAttemptAt,
    int ConsecutiveFailures
)
{
    /// <summary>Initial state prior to any endpoint probe.</summary>
    public static DeviceRecoveryState Initial => default;
}

/// <summary>Outcome of evaluating endpoint health and default-device state.</summary>
internal readonly record struct DeviceRecoveryDecision(
    DeviceRecoveryState Next,
    DeviceRecoveryAction Action
);

/// <summary>
/// Pure hot-plug and default-device change recovery policy for <see cref="OpenAlAudioSink"/> (#942).
/// Zero IO, zero clocks, zero OpenAL handles.
/// </summary>
internal static class OpenAlDeviceRecoveryPolicy
{
    /// <summary>Default interval between OS default-device name probes.</summary>
    public static readonly TimeSpan DefaultProbeInterval = TimeSpan.FromSeconds(1);

    /// <summary>Minimum cooldown between consecutive reopen/rebuild attempts after a failure.</summary>
    public static readonly TimeSpan DefaultRetryCooldown = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Decides whether to probe and/or reopen the OpenAL device based on connectivity,
    /// active vs OS default device name, elapsed monotonic time, and opt-out flag.
    /// </summary>
    public static DeviceRecoveryDecision Evaluate(
        DeviceRecoveryState state,
        bool autoRecoverEnabled,
        bool isConnected,
        string? activeDeviceName,
        string? defaultDeviceName,
        TimeSpan now,
        TimeSpan probeInterval,
        TimeSpan retryCooldown
    )
    {
        if (!autoRecoverEnabled)
            return new(state, DeviceRecoveryAction.None);

        var defaultChanged =
            !string.IsNullOrWhiteSpace(defaultDeviceName)
            && !string.IsNullOrWhiteSpace(activeDeviceName)
            && !string.Equals(activeDeviceName, defaultDeviceName, StringComparison.Ordinal);

        if (isConnected && !defaultChanged)
        {
            return new(
                state with
                {
                    LastProbeAt = now,
                    ConsecutiveFailures = 0,
                },
                DeviceRecoveryAction.None
            );
        }

        if (state.LastAttemptAt is { } lastAttempt && now - lastAttempt < retryCooldown)
            return new(state with { LastProbeAt = now }, DeviceRecoveryAction.None);

        var next = new DeviceRecoveryState(
            LastProbeAt: now,
            LastAttemptAt: now,
            ConsecutiveFailures: state.ConsecutiveFailures + 1
        );
        return new(next, DeviceRecoveryAction.ReopenDefaultDevice);
    }

    /// <summary>
    /// Returns <see langword="true"/> when enough time has elapsed to query the OS default
    /// device name (disconnect checks are cheap; OS string enumeration is rate-limited).
    /// </summary>
    public static bool ShouldProbeDefaultDevice(
        DeviceRecoveryState state,
        bool autoRecoverEnabled,
        TimeSpan now,
        TimeSpan probeInterval
    ) =>
        autoRecoverEnabled
        && (state.LastProbeAt is not { } last || now - last >= probeInterval);

    /// <summary>Resets failure count and records probe time after a successful recovery.</summary>
    public static DeviceRecoveryState OnRecovered(DeviceRecoveryState state, TimeSpan now) =>
        new(LastProbeAt: now, LastAttemptAt: null, ConsecutiveFailures: 0);
}

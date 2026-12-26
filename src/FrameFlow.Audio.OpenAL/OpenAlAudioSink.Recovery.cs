// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Audio.OpenAL.Core;
using Microsoft.Extensions.Logging;
using Silk.NET.OpenAL;

namespace FrameFlow.Audio.OpenAL;

public sealed partial class OpenAlAudioSink
{
    private bool _autoRecoverDevice = true;
    private bool _awaitingDeviceRecovery;
    private DeviceRecoveryState _recoveryState = DeviceRecoveryState.Initial;
    private bool _recoveryEpochSet;
    private long _recoveryEpochTimestamp;

    /// <summary>
    /// Whether the sink automatically reopens or rebuilds the OpenAL output device when the
    /// active endpoint disconnects or the OS default output device changes (#942). Defaults to
    /// <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// Live default-device switches via <c>ALC_SOFT_reopen_device</c> preserve queued OpenAL
    /// buffers, sample offset, and any active drain. Disconnect recovery or lease replacement
    /// cannot replay buffers already submitted to the lost native device (the sink does not
    /// shadow-copy submitted PCM): those in-flight buffers are discarded and logged, staged
    /// samples remain preserved, any active drain is cleared, and the clock rebases at the
    /// captured position.
    /// </remarks>
    public bool AutoRecoverDevice
    {
        get => Volatile.Read(ref _autoRecoverDevice);
        set => Volatile.Write(ref _autoRecoverDevice, value);
    }

    private TimeSpan ReadRecoveryNowUnderLock()
    {
        var ts = _timeProvider.GetTimestamp();
        if (!_recoveryEpochSet)
        {
            _recoveryEpochSet = true;
            _recoveryEpochTimestamp = ts;
            return TimeSpan.Zero;
        }

        return _timeProvider.GetElapsedTime(_recoveryEpochTimestamp, ts);
    }

    /// <summary>
    /// Retries acquiring a fresh OpenAL device lease after a previous rebuild attempt returned
    /// <see langword="null"/>, honoring <see cref="OpenAlDeviceRecoveryPolicy.DefaultRetryCooldown"/>.
    /// Must hold <see cref="_stateLock"/>.
    /// </summary>
    private void TryRetryPendingRecoveryUnderLock()
    {
        if (!_awaitingDeviceRecovery || _state.IsDisposed || !Volatile.Read(ref _autoRecoverDevice))
            return;

        if (_state.HasDevice)
        {
            _awaitingDeviceRecovery = false;
            return;
        }

        var now = ReadRecoveryNowUnderLock();
        var decision = OpenAlDeviceRecoveryPolicy.Evaluate(
            _recoveryState,
            autoRecoverEnabled: true,
            isConnected: false,
            activeDeviceName: null,
            defaultDeviceName: null,
            now,
            OpenAlDeviceRecoveryPolicy.DefaultProbeInterval,
            OpenAlDeviceRecoveryPolicy.DefaultRetryCooldown
        );
        _recoveryState = decision.Next;
        if (decision.Action != DeviceRecoveryAction.ReopenDefaultDevice)
            return;

        if (!RebuildDeviceLeaseUnderLock())
            return;

        _awaitingDeviceRecovery = false;
        var preservedPosition = _state.Clock.BaseSourceTime;
        Volatile.Write(
            ref _state,
            OpenAlAudioProtocol.CompleteDeviceReopened(_state, preservedPosition, wasPlaying: false)
        );
        _recoveryState = OpenAlDeviceRecoveryPolicy.OnRecovered(_recoveryState, now);
        _bufferReturned.Set();
        LogDeviceRecovered(_logger, _contextLease!.DeviceName, "context-rebuild", preservedPosition.TotalSeconds, droppedQueuedBuffers: 0);
    }

    /// <summary>
    /// Checks endpoint connectivity and (rate-limited by
    /// <see cref="OpenAlDeviceRecoveryPolicy.DefaultProbeInterval"/>) OS default-device changes,
    /// triggering automatic reopen/rebuild when enabled. Must hold <see cref="_stateLock"/>.
    /// </summary>
    private void TryRecoverEndpointUnderLock(bool isConnected)
    {
        if (_contextLease is null || _al is null)
            return;

        var autoRecover = Volatile.Read(ref _autoRecoverDevice);
        var now = ReadRecoveryNowUnderLock();
        var probeDefault =
            !isConnected
            || OpenAlDeviceRecoveryPolicy.ShouldProbeDefaultDevice(
                _recoveryState,
                autoRecover,
                now,
                OpenAlDeviceRecoveryPolicy.DefaultProbeInterval
            );

        if (isConnected && !probeDefault)
            return;

        var defaultName = _contextLease.QueryDefaultDeviceName();
        var decision = OpenAlDeviceRecoveryPolicy.Evaluate(
            _recoveryState,
            autoRecover,
            isConnected,
            _contextLease.DeviceName,
            defaultName,
            now,
            OpenAlDeviceRecoveryPolicy.DefaultProbeInterval,
            OpenAlDeviceRecoveryPolicy.DefaultRetryCooldown
        );
        _recoveryState = decision.Next;

        if (decision.Action == DeviceRecoveryAction.ReopenDefaultDevice)
            RecoverDeviceUnderLock(isConnected, defaultName, now);
    }

    private void RecoverDeviceUnderLock(bool wasConnected, string? targetDeviceName, TimeSpan now)
    {
        var wasPlaying = _state.Queue.SourceStarted;
        var preservedPosition = CapturePreservedPositionUnderLock();

        var reopened = _contextLease!.TryReopenDevice(targetDeviceName);
        if (reopened && wasConnected)
        {
            // Live default-device switch: ALC_SOFT_reopen_device keeps the source, queued buffers,
            // sample offset, and any active drain intact; only reapply gain and clear any latch.
            ApplyEffectiveGain();
            _awaitingDeviceRecovery = false;
            Volatile.Write(ref _state, OpenAlAudioProtocol.CompleteInPlaceDeviceSwitch(_state));
            _recoveryState = OpenAlDeviceRecoveryPolicy.OnRecovered(_recoveryState, now);
            LogDeviceRecovered(
                _logger,
                _contextLease.DeviceName,
                "ALC_SOFT_reopen_device (in-place)",
                preservedPosition.TotalSeconds,
                droppedQueuedBuffers: 0
            );
            return;
        }

        var droppedQueuedBuffers = Math.Max(0, _allBuffers.Count - _freeBuffers.Count);
        if (reopened)
        {
            // Disconnected device reopened: recreate source and buffer pool cleanly (handles
            // AL_INITIAL sources where alSourceStop is a no-op and alSourceUnqueueBuffers fails
            // per OpenAL 1.1).
            RecreateSourceAndBuffersUnderLock();
        }
        else if (!RebuildDeviceLeaseUnderLock())
        {
            return;
        }

        _awaitingDeviceRecovery = false;
        Volatile.Write(
            ref _state,
            OpenAlAudioProtocol.CompleteDeviceReopened(_state, preservedPosition, wasPlaying)
        );
        _recoveryState = OpenAlDeviceRecoveryPolicy.OnRecovered(_recoveryState, now);
        _bufferReturned.Set();
        LogDeviceRecovered(
            _logger,
            _contextLease!.DeviceName,
            reopened ? "ALC_SOFT_reopen_device" : "context-rebuild",
            preservedPosition.TotalSeconds,
            droppedQueuedBuffers
        );
    }

    private TimeSpan CapturePreservedPositionUnderLock()
    {
        if (_state.IsPaused && _state.PausedPosition is { } paused)
            return paused;

        if (_al is null || _state.SampleRate <= 0)
            return _state.Clock.BaseSourceTime;

        _al.GetSourceProperty(_source, GetSourceInteger.SampleOffset, out int sampleOffset);
        return _state.Clock.Position(sampleOffset, _state.SampleRate);
    }

    private void RecreateSourceAndBuffersUnderLock()
    {
        if (_al is null)
            return;

        _al.SourceStop(_source);
        _al.DeleteSource(_source);
        foreach (var buffer in _allBuffers)
            _al.DeleteBuffer(buffer);
        _allBuffers.Clear();
        _freeBuffers.Clear();

        _source = _al.GenSource();
        ApplyEffectiveGain();
        for (int i = 0; i < BufferPoolSize; i++)
        {
            var buffer = _al.GenBuffer();
            _freeBuffers.Enqueue(buffer);
            _allBuffers.Add(buffer);
        }
    }

    private bool RebuildDeviceLeaseUnderLock()
    {
        ReleaseDeviceUnderLock();
        _contextLease = _leaseFactory(OnDeviceRevoked);
        if (_contextLease is null)
        {
            _awaitingDeviceRecovery = true;
            Volatile.Write(
                ref _state,
                OpenAlAudioProtocol.FailColdActivate(_state) with { EndpointDisconnected = true }
            );
            LogDeviceOpenFailed(_logger);
            return false;
        }

        _al = _contextLease.Al;
        _source = _al.GenSource();
        ApplyEffectiveGain();

        for (int i = 0; i < BufferPoolSize; i++)
        {
            var buffer = _al.GenBuffer();
            _freeBuffers.Enqueue(buffer);
            _allBuffers.Add(buffer);
        }

        return true;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "OpenAL audio endpoint recovered on {Device} via {Method}; clock rebased at {PositionSeconds:F3}s (droppedQueuedBuffers={DroppedQueuedBuffers})."
    )]
    private static partial void LogDeviceRecovered(
        ILogger logger,
        string device,
        string method,
        double positionSeconds,
        int droppedQueuedBuffers
    );
}

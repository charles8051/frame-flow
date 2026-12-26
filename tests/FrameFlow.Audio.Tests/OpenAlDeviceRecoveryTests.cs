// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using CsCheck;
using FrameFlow.Audio.OpenAL;
using FrameFlow.Audio.OpenAL.Core;
using FrameFlow.Audio.TestKit;
using FrameFlow.Graph;
using FrameFlow.Media;

namespace FrameFlow.Audio.Tests;

public sealed class OpenAlDeviceRecoveryTests
{
    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan by) => _timestamp += by.Ticks;
    }

    private sealed class RecoverableLease(FakeOpenAlDevice device, string initialName) : IOpenAlContextLease
    {
        public IOpenAlApi Al => device;
        public string DeviceName { get; set; } = initialName;
        public bool IsConnected { get; set; } = true;
        public string? DefaultDeviceName { get; set; } = initialName;
        public bool AllowInPlaceReopen { get; set; } = true;
        public int ReopenCalls { get; private set; }
        public int QueryDefaultCalls { get; private set; }
        public int DisposeCalls { get; private set; }

        public string? QueryDefaultDeviceName()
        {
            QueryDefaultCalls++;
            return DefaultDeviceName;
        }

        public bool TryReopenDevice(string? deviceName = null)
        {
            ReopenCalls++;
            if (!AllowInPlaceReopen)
                return false;

            DeviceName = string.IsNullOrWhiteSpace(deviceName)
                ? (DefaultDeviceName ?? "OpenAL Soft on Default")
                : deviceName;
            IsConnected = true;
            return true;
        }

        public void Dispose() => DisposeCalls++;
    }

    [Fact]
    public void DeviceRecoveryPolicy_RespectsOptOutCooldownAndDefaultDeviceChange()
    {
        var probe = TimeSpan.FromSeconds(1);
        var cooldown = TimeSpan.FromSeconds(2);
        var state = DeviceRecoveryState.Initial;

        // Opt-out never triggers recovery.
        var disabled = OpenAlDeviceRecoveryPolicy.Evaluate(
            state,
            autoRecoverEnabled: false,
            isConnected: false,
            activeDeviceName: "Headphones",
            defaultDeviceName: "Speakers",
            now: TimeSpan.Zero,
            probeInterval: probe,
            retryCooldown: cooldown
        );
        Assert.Equal(DeviceRecoveryAction.None, disabled.Action);

        // Healthy matching device does not recover and resets failure count.
        var healthy = OpenAlDeviceRecoveryPolicy.Evaluate(
            state with { ConsecutiveFailures = 3 },
            autoRecoverEnabled: true,
            isConnected: true,
            activeDeviceName: "Headphones",
            defaultDeviceName: "Headphones",
            now: TimeSpan.FromSeconds(1),
            probeInterval: probe,
            retryCooldown: cooldown
        );
        Assert.Equal(DeviceRecoveryAction.None, healthy.Action);
        Assert.Equal(0, healthy.Next.ConsecutiveFailures);

        // Default-device change triggers reopen and enters cooldown.
        var switched = OpenAlDeviceRecoveryPolicy.Evaluate(
            healthy.Next,
            autoRecoverEnabled: true,
            isConnected: true,
            activeDeviceName: "Headphones",
            defaultDeviceName: "Bluetooth",
            now: TimeSpan.FromSeconds(2),
            probeInterval: probe,
            retryCooldown: cooldown
        );
        Assert.Equal(DeviceRecoveryAction.ReopenDefaultDevice, switched.Action);
        Assert.Equal(1, switched.Next.ConsecutiveFailures);

        // Inside cooldown: suppressed.
        var cooling = OpenAlDeviceRecoveryPolicy.Evaluate(
            switched.Next,
            autoRecoverEnabled: true,
            isConnected: false,
            activeDeviceName: "Headphones",
            defaultDeviceName: "Bluetooth",
            now: TimeSpan.FromSeconds(3),
            probeInterval: probe,
            retryCooldown: cooldown
        );
        Assert.Equal(DeviceRecoveryAction.None, cooling.Action);

        // After cooldown: retries.
        var retry = OpenAlDeviceRecoveryPolicy.Evaluate(
            cooling.Next,
            autoRecoverEnabled: true,
            isConnected: false,
            activeDeviceName: "Headphones",
            defaultDeviceName: "Bluetooth",
            now: TimeSpan.FromSeconds(4),
            probeInterval: probe,
            retryCooldown: cooldown
        );
        Assert.Equal(DeviceRecoveryAction.ReopenDefaultDevice, retry.Action);
        Assert.Equal(2, retry.Next.ConsecutiveFailures);

        // Recovery resets failure count and cooldown.
        var recovered = OpenAlDeviceRecoveryPolicy.OnRecovered(retry.Next, TimeSpan.FromSeconds(4));
        Assert.Equal(0, recovered.ConsecutiveFailures);
        Assert.Null(recovered.LastAttemptAt);

        // Property: ShouldProbeDefaultDevice never fires before probeInterval when autoRecover is enabled.
        Gen.Select(Gen.Int[0, 5000], Gen.Int[0, 5000])
            .Sample((lastMs, deltaMs) =>
            {
                var s = new DeviceRecoveryState(TimeSpan.FromMilliseconds(lastMs), null, 0);
                var now = TimeSpan.FromMilliseconds(lastMs + deltaMs);
                var shouldProbe = OpenAlDeviceRecoveryPolicy.ShouldProbeDefaultDevice(s, true, now, probe);
                Assert.Equal(deltaMs >= 1000, shouldProbe);
            });
    }

    [Fact]
    public void CompleteDeviceReopened_ClearsDisconnectAndRebasesClock()
    {
        var initial = OpenAlSinkState.Initial(coalesceTargetSamples: 2048, preBufferCount: 2);
        var (activated, _) = OpenAlAudioProtocol.CompleteColdActivate(initial);
        var accepted = OpenAlAudioProtocol.AcceptPresent(
            activated,
            sampleRate: 48_000,
            channels: 2,
            presentationTime: TimeSpan.FromSeconds(10),
            sampleCount: 4096
        ).Next;
        var disconnected = OpenAlAudioProtocol.ObserveEndpointLiveness(accepted, isConnected: false).Next;
        Assert.True(disconnected.EndpointDisconnected);

        var preserved = TimeSpan.FromSeconds(12.5);
        var reopened = OpenAlAudioProtocol.CompleteDeviceReopened(disconnected, preserved, wasPlaying: true);
        Assert.False(reopened.EndpointDisconnected);
        Assert.True(reopened.HasDevice);
        Assert.Equal(OpenAlSinkPhase.Priming, reopened.Phase);
        Assert.Equal(preserved, reopened.Clock.Position(deviceSampleOffset: 0, sampleRate: 48_000));

        // Paused phase remains paused across device reopen.
        var paused = OpenAlAudioProtocol.CompletePause(disconnected, preserved);
        var reopenedPaused = OpenAlAudioProtocol.CompleteDeviceReopened(paused, preserved, wasPlaying: false);
        Assert.Equal(OpenAlSinkPhase.Paused, reopenedPaused.Phase);
        Assert.Equal(preserved, reopenedPaused.PausedPosition);

        // Staged samples are preserved and active drain is cleared when queue buffers are dropped.
        var (draining, canDrain) = OpenAlAudioProtocol.BeginDrain(accepted, TimeSpan.FromSeconds(2), TimeSpan.Zero);
        Assert.True(canDrain);
        Assert.NotNull(draining.ActiveDrain);
        var reopenedAfterDrain = OpenAlAudioProtocol.CompleteDeviceReopened(draining, preserved, wasPlaying: true);
        Assert.Equal(4096, reopenedAfterDrain.Queue.StagingCount);
        Assert.Null(reopenedAfterDrain.ActiveDrain);

        // Live in-place switch clears disconnect without disturbing staging or active drain.
        var liveSwitched = OpenAlAudioProtocol.CompleteInPlaceDeviceSwitch(
            OpenAlAudioProtocol.ObserveEndpointLiveness(draining, isConnected: false).Next
        );
        Assert.False(liveSwitched.EndpointDisconnected);
        Assert.Equal(4096, liveSwitched.Queue.StagingCount);
        Assert.NotNull(liveSwitched.ActiveDrain);
    }

    [Fact]
    public async Task Sink_RetriesPendingLeaseRebuildAfterTransientFailure()
    {
        var time = new ManualTimeProvider();
        var device = new FakeOpenAlDevice();
        var callCount = 0;
        RecoverableLease? currentLease = null;

        await using var sink = new OpenAlAudioSink(
            logger: null,
            timeProvider: time,
            leaseFactory: _ =>
            {
                callCount++;
                // Fail the first rebuild attempt (call 2), then succeed on call 3.
                if (callCount == 2)
                    return null;

                currentLease = new RecoverableLease(device, $"OpenAL Soft on Device {callCount}")
                {
                    AllowInPlaceReopen = false,
                };
                return currentLease;
            }
        );
        await sink.ActivateAsync();
        Assert.Equal(1, callCount);

        static PcmAudioBuffer MakeBlock(TimeSpan pts) =>
            PcmAudioBuffer.Create(4800, 48_000, 2, pts, 4800, static (span, n) =>
            {
                span[..n].Clear();
                return n;
            });

        await sink.PresentAsync(MakeBlock(TimeSpan.FromSeconds(1)));

        // Disconnect triggers rebuild #1 (call 2), which returns null -> remains disconnected.
        currentLease!.IsConnected = false;
        currentLease.DefaultDeviceName = "OpenAL Soft on Device 3";
        await sink.PresentAsync(MakeBlock(TimeSpan.FromSeconds(1.05)));
        Assert.Equal(2, callCount);
        Assert.True(sink.DeviceDisconnected);

        // Inside retry cooldown: does not hammer leaseFactory.
        time.Advance(TimeSpan.FromSeconds(1));
        await sink.PresentAsync(MakeBlock(TimeSpan.FromSeconds(1.1)));
        Assert.Equal(2, callCount);
        Assert.True(sink.DeviceDisconnected);

        // Past retry cooldown: retries and recovers automatically on PresentAsync.
        time.Advance(TimeSpan.FromSeconds(2));
        await sink.PresentAsync(MakeBlock(TimeSpan.FromSeconds(1.15)));
        Assert.Equal(3, callCount);
        Assert.False(sink.DeviceDisconnected);
    }

    [Fact]
    public async Task Sink_RecoversInPlaceOnDisconnect_AndTracksDefaultDeviceChange()
    {
        var time = new ManualTimeProvider();
        var device = new FakeOpenAlDevice();
        var lease = new RecoverableLease(device, "OpenAL Soft on Speakers");
        var leaseCount = 0;

        await using var sink = new OpenAlAudioSink(
            logger: null,
            timeProvider: time,
            leaseFactory: _ =>
            {
                leaseCount++;
                return lease;
            }
        );
        await sink.ActivateAsync();
        Assert.Equal(1, leaseCount);

        // Present enough samples to trigger flush on every call (CoalesceTargetSamples = 4800).
        static PcmAudioBuffer MakeBlock(TimeSpan pts, int samples = 4800) =>
            PcmAudioBuffer.Create(samples, 48_000, 2, pts, samples, static (span, n) =>
            {
                span[..n].Clear();
                return n;
            });

        await sink.PresentAsync(MakeBlock(TimeSpan.FromSeconds(5)));

        // Simulate disconnect: next flush recovers in-place via TryReopenDevice without replacing the lease.
        lease.IsConnected = false;
        lease.DefaultDeviceName = "OpenAL Soft on Headphones";
        await sink.PresentAsync(MakeBlock(TimeSpan.FromSeconds(5.05)));

        Assert.Equal(1, lease.ReopenCalls);
        Assert.Equal(1, leaseCount);
        Assert.False(sink.DeviceDisconnected);
        Assert.Equal("OpenAL Soft on Headphones", lease.DeviceName);

        // Simulate OS default-device change while still connected; advance past probe interval.
        lease.DefaultDeviceName = "OpenAL Soft on Bluetooth";
        time.Advance(TimeSpan.FromSeconds(2));
        await sink.PresentAsync(MakeBlock(TimeSpan.FromSeconds(5.1)));

        Assert.Equal(2, lease.ReopenCalls);
        Assert.Equal("OpenAL Soft on Bluetooth", lease.DeviceName);
        Assert.False(sink.DeviceDisconnected);
    }

    [Fact]
    public async Task Sink_FallsBackToLeaseRebuildWhenInPlaceReopenFails_AndRespectsOptOut()
    {
        var time = new ManualTimeProvider();
        var leases = new List<RecoverableLease>();
        var device = new FakeOpenAlDevice();

        await using var sink = new OpenAlAudioSink(
            logger: null,
            timeProvider: time,
            leaseFactory: _ =>
            {
                var l = new RecoverableLease(device, $"OpenAL Soft on Device {leases.Count + 1}")
                {
                    AllowInPlaceReopen = false,
                };
                leases.Add(l);
                return l;
            }
        );
        await sink.ActivateAsync();
        Assert.Single(leases);

        static PcmAudioBuffer MakeBlock(TimeSpan pts) =>
            PcmAudioBuffer.Create(4800, 48_000, 2, pts, 4800, static (span, n) =>
            {
                span[..n].Clear();
                return n;
            });

        await sink.PresentAsync(MakeBlock(TimeSpan.FromSeconds(1)));

        // Disconnect with in-place reopen unsupported -> disposes old lease and acquires fresh lease.
        leases[0].IsConnected = false;
        leases[0].DefaultDeviceName = "OpenAL Soft on Device 2";
        await sink.PresentAsync(MakeBlock(TimeSpan.FromSeconds(1.05)));

        Assert.Equal(2, leases.Count);
        Assert.Equal(1, leases[0].ReopenCalls);
        Assert.Equal(1, leases[0].DisposeCalls);
        Assert.False(sink.DeviceDisconnected);

        // Opt-out leaves DeviceDisconnected latched without attempting reopen or rebuild.
        sink.AutoRecoverDevice = false;
        leases[1].IsConnected = false;
        leases[1].DefaultDeviceName = "OpenAL Soft on Device 3";
        await sink.PresentAsync(MakeBlock(TimeSpan.FromSeconds(1.1)));

        Assert.Equal(2, leases.Count);
        Assert.Equal(0, leases[1].ReopenCalls);
        Assert.True(sink.DeviceDisconnected);
    }
}

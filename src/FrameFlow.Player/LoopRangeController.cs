// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Media;
using FrameFlow.Playback;
using FrameFlow.Playback.Core;

namespace FrameFlow.Player;

/// <summary>
/// Imperative shell coordinating a live A/B <see cref="LoopRange"/> over
/// <see cref="IPlaybackController"/> and <see cref="PlaylistCoordinator"/>.
/// </summary>
internal sealed class LoopRangeController : IDisposable
{
    private readonly IPlaybackController _controller;
    private readonly PlaylistCoordinator _coordinator;
    private readonly object _gate = new();
    private readonly Queue<LoopRange?> _pending = new();
    private readonly PlaybackSubject<LoopRange?> _changed = new();
    private readonly IDisposable _tickSubscription;
    private readonly IDisposable _transitionSubscription;

    private LoopRange? _current;
    private bool _draining;
    private bool _disposed;
    private int _loopSeekInFlight;

    internal LoopRangeController(IPlaybackController controller, PlaylistCoordinator coordinator)
    {
        _controller = controller;
        _coordinator = coordinator;
        _tickSubscription = controller.PositionTick.Subscribe(OnPositionTick);
        _transitionSubscription = coordinator.SourceTransitioned.Subscribe(OnSourceTransitioned);
    }

    public LoopRange? Current
    {
        get
        {
            lock (_gate)
                return _current;
        }
    }

    public IObservable<LoopRange?> Changed => _changed;

    public async Task<Result> SetAsync(
        TimeSpan? start,
        TimeSpan? end,
        CancellationToken cancellationToken
    )
    {
        var resolution = LoopRangePolicy.Resolve(start, end, _coordinator.CurrentDuration);
        if (!resolution.IsSuccess)
            return Result.Fail(ErrorCategory.InvalidOperation, resolution.ErrorMessage!);

        var resolved = resolution.Range;
        if (
            LoopRangePolicy.ShouldSeekToStartOnSet(
                resolved,
                _controller.State,
                _controller.Position
            )
        )
        {
            var seek = await _controller
                .SeekAsync(resolved!.Value.Start, cancellationToken)
                .ConfigureAwait(false);
            if (!seek.IsSuccess)
                return seek;
        }

        Commit(resolved);
        return Result.Ok();
    }

    private void OnSourceTransitioned(PlaylistTransition _)
    {
        // Clear any A/B loop anchored to the previous item so it never traps the next item.
        Commit(null);
    }

    private void OnPositionTick(TimeSpan position)
    {
        LoopRange? active;
        lock (_gate)
        {
            if (_disposed)
                return;
            active = _current;
        }

        var inFlight = Volatile.Read(ref _loopSeekInFlight) != 0;
        if (!LoopRangePolicy.ShouldLoopOnTick(active, _controller.State, position, inFlight))
            return;

        if (Interlocked.CompareExchange(ref _loopSeekInFlight, 1, 0) != 0)
            return;

        _ = LoopBackAsync(active!.Value.Start);
    }

    private async Task LoopBackAsync(TimeSpan start)
    {
        try
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
            }
            await _controller.SeekAsync(start, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Teardown/seek failures are surfaced through controller ErrorOccurred.
        }
        finally
        {
            Volatile.Write(ref _loopSeekInFlight, 0);
        }
    }

    private void Commit(LoopRange? next)
    {
        var drain = false;
        lock (_gate)
        {
            if (_disposed || _current == next)
                return;

            _current = next;
            _pending.Enqueue(next);
            if (!_draining)
            {
                _draining = true;
                drain = true;
            }
        }

        if (drain)
            DrainChanges();
    }

    // Strict FIFO publication outside _gate (same pattern as VolumeChanged/MutedChanged).
    private void DrainChanges()
    {
        while (true)
        {
            LoopRange? next;
            lock (_gate)
            {
                if (!_pending.TryDequeue(out next))
                {
                    _draining = false;
                    return;
                }
            }

            _changed.OnNext(next);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _pending.Clear();
        }

        _tickSubscription.Dispose();
        _transitionSubscription.Dispose();
        _changed.Dispose();
    }
}

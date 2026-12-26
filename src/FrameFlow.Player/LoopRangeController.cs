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
    private long _itemGeneration;
#pragma warning disable CA2213 // Swapped out and disposed in OnSourceTransitioned and Dispose.
    private CancellationTokenSource _itemCts = new();
#pragma warning restore CA2213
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
        long expectedGeneration;
        CancellationTokenSource? linkedCts = null;
        lock (_gate)
        {
            if (_disposed)
                return Result.Fail(ErrorCategory.InvalidOperation, "Player is disposed.");
            expectedGeneration = _itemGeneration;
#pragma warning disable CA2000 // Disposed via 'using var _ = linkedCts' immediately after lock exit.
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _itemCts.Token
            );
#pragma warning restore CA2000
        }

        using var _ = linkedCts;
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
            Result seek;
            try
            {
                seek = await _controller
                    .SeekAsync(resolved!.Value.Start, linkedCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Result.Fail(
                    ErrorCategory.InvalidOperation,
                    "The active item changed while setting the loop range."
                );
            }
            if (!seek.IsSuccess)
                return seek;
        }

        if (!Commit(resolved, expectedGeneration))
        {
            return Result.Fail(
                ErrorCategory.InvalidOperation,
                "The active item changed while setting the loop range."
            );
        }
        return Result.Ok();
    }

    private void OnSourceTransitioned(PlaylistTransition _)
    {
        // Advance the item generation, rotate the per-item CTS, and clear any A/B loop anchored
        // to the previous item so neither it nor an in-flight SetAsync/loop-back seek can leak.
        Commit(null, expectedGeneration: null, advanceGeneration: true);
    }

    private void OnPositionTick(TimeSpan position)
    {
        LoopRange? active;
        long generation;
        CancellationTokenSource loopCts;
        lock (_gate)
        {
            if (_disposed)
                return;
            active = _current;
            generation = _itemGeneration;

            var inFlight = Volatile.Read(ref _loopSeekInFlight) != 0;
            if (!LoopRangePolicy.ShouldLoopOnTick(active, _controller.State, position, inFlight))
                return;

            if (Interlocked.CompareExchange(ref _loopSeekInFlight, 1, 0) != 0)
                return;

#pragma warning disable CA2000 // Ownership transfers to LoopBackAsync, which disposes loopCts via using.
            loopCts = CancellationTokenSource.CreateLinkedTokenSource(_itemCts.Token);
#pragma warning restore CA2000
        }

        _ = LoopBackAsync(active!.Value.Start, generation, loopCts);
    }

    private async Task LoopBackAsync(
        TimeSpan start,
        long expectedGeneration,
        CancellationTokenSource loopCts
    )
    {
        using var _ = loopCts;
        try
        {
            lock (_gate)
            {
                if (_disposed || _itemGeneration != expectedGeneration)
                    return;
            }
            await _controller.SeekAsync(start, loopCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by a source transition or disposal.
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

    private bool Commit(LoopRange? next, long? expectedGeneration, bool advanceGeneration = false)
    {
        var drain = false;
        CancellationTokenSource? previousCts = null;
        lock (_gate)
        {
            if (_disposed)
                return false;

            if (advanceGeneration)
            {
                _itemGeneration++;
                previousCts = _itemCts;
                _itemCts = new CancellationTokenSource();
            }
            else if (expectedGeneration is { } expected && _itemGeneration != expected)
                return false;

            if (_current != next)
            {
                _current = next;
                _pending.Enqueue(next);
                if (!_draining)
                {
                    _draining = true;
                    drain = true;
                }
            }
        }

        if (previousCts is not null)
        {
            previousCts.Cancel();
            previousCts.Dispose();
        }

        if (drain)
            DrainChanges();
        return true;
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
        CancellationTokenSource? ctsToDispose;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _pending.Clear();
            ctsToDispose = _itemCts;
            _itemCts = null!;
        }

        _tickSubscription.Dispose();
        _transitionSubscription.Dispose();
        if (ctsToDispose is not null)
        {
            ctsToDispose.Cancel();
            ctsToDispose.Dispose();
        }
        _changed.Dispose();
    }
}

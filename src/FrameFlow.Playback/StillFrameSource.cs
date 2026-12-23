// Copyright 2026 Charles Lee
// SPDX-License-Identifier: PolyForm-Small-Business-1.0.0

using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Media;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback;

/// <summary>A still run as its media carries it out.</summary>
/// <param name="Start">The frame wanted, and where its walk begins.</param>
/// <param name="OnNothing">
/// Called once, on the graph's thread, when the walk ends with no frame released: how it ended, and
/// whether it decoded frames and none of them had a time. The source has not ended yet, so this comes
/// before the pacer's answer that its input is complete. Not called for a walk that was stopped.
/// </param>
/// <param name="OnAudioWaiting">
/// Called on the pump's thread each time it begins to wait on the audio decoder's full queue once the
/// audio at the run's start is decoded, so that what the queue waits for is the audio gate.
/// </param>
internal sealed record StillRun(
    StillRunStart Start,
    Action<StillFrameOutcome, bool> OnNothing,
    Action OnAudioWaiting
);

/// <summary>
/// The video source's part in a still run: holds the candidate <see cref="StillFrameSelection"/> has
/// it hold, and passes on the frame it selects and those after it. In a run that plays it passes on
/// everything.
/// </summary>
/// <remarks>
/// <para>
/// <b>What it holds.</b> While the choice is open, one candidate and the frame just decoded. Nothing
/// has been released then, so the gate, the edges and the pacer are empty. Once it is settled it
/// hands on the candidate and keeps the frame that settled it, for the one call that follows.
/// Neither adds to what the path holds when it is full (ADR-0081).
/// </para>
/// <para>
/// <b>Threading.</b> <see cref="Arm"/> is called between runs. The graph's source pump alone calls
/// the rest.
/// </para>
/// </remarks>
internal sealed class StillFrameSource
{
    private StillRun? _run;
    private StillFrameSelection _selection;
    private IVideoFrame? _candidate;
    private IVideoFrame? _next;
    private bool _ended;
    private bool _anyFrame;
    private bool _anyTimed;

    /// <summary>Readies the next run: a still one, or null for one that plays.</summary>
    public void Arm(StillRun? run)
    {
        _run = run;
        _ended = _anyFrame = _anyTimed = false;
        if (run?.Start is { } start)
            _selection = StillFrameSelection.For(start.Bound, start.ItemStart, start.FromSourceStart);
    }

    /// <summary><paramref name="source"/>, with the selection of the run armed when it is read.</summary>
    /// <param name="source">
    /// The decoder's frames, as it made them: a copy of one does not say that its time is not known
    /// (<see cref="DecodedFrameTime"/>).
    /// </param>
    public SourceNode<IVideoFrame> Over(SourceNode<IVideoFrame> source) =>
        new(
            source.Id,
            ct => _run is { } run ? ReadAsync(source.Body, run, ct) : source.Body(ct),
            source.OnError,
            async () =>
            {
                Release(ref _candidate);
                Release(ref _next);
                if (source.Cleanup is { } cleanup)
                    await cleanup().ConfigureAwait(false);
            },
            source.OnBudget,
            source.Emits
        );

    private async ValueTask<IVideoFrame?> ReadAsync(Producer<IVideoFrame> read, StillRun run, CancellationToken ct)
    {
        if (Take(ref _next) is { } settling)
            return settling;

        while (!_ended)
        {
            StillFrameFate held;
            if (await read(ct).ConfigureAwait(false) is not { } frame)
            {
                // Not the end of the input when the run was stopped, and then nothing is settled.
                ct.ThrowIfCancellationRequested();
                _ended = true;
                (_selection, held) = _selection.End();
                CarryOutHeld(held);
                return Take(ref _next) ?? Nothing(run);
            }

            var time = DecodedFrameTime.Of(frame);
            _anyFrame = true;
            _anyTimed |= time is not null;
            (_selection, held, var incoming) = _selection.Read(time);

            // Held first, so a candidate is passed on ahead of the frame that settled it.
            CarryOutHeld(held);
            switch (incoming)
            {
                case StillFrameFate.Hold:
                    _candidate = frame;
                    break;

                // A frame with no time cannot answer a request, and nothing past this node could
                // tell it from one at zero.
                case StillFrameFate.Release when time is not null:
                    if (Take(ref _next) is not { } selected)
                        return frame;
                    _next = frame;
                    return selected;
                default:
                    frame.Dispose();
                    break;
            }

            // The rest of the input is of no use to a walk that has found nothing.
            if (_selection.Outcome is StillFrameOutcome.None or StillFrameOutcome.BeganTooLate)
            {
                _ended = true;
                return Nothing(run);
            }
        }

        return null;
    }

    // Leaves a candidate that is released in _next, for the caller to pass on.
    private void CarryOutHeld(StillFrameFate fate)
    {
        switch (fate)
        {
            case StillFrameFate.Release:
                _next = Take(ref _candidate);
                break;
            case StillFrameFate.Drop:
                Release(ref _candidate);
                break;
        }
    }

    private IVideoFrame? Nothing(StillRun run)
    {
        if (_selection.Outcome is not StillFrameOutcome.Selected)
            run.OnNothing(_selection.Outcome, _anyFrame && !_anyTimed);
        return null;
    }

    private static IVideoFrame? Take(ref IVideoFrame? slot)
    {
        var frame = slot;
        slot = null;
        return frame;
    }

    private static void Release(ref IVideoFrame? slot) => Take(ref slot)?.Dispose();
}

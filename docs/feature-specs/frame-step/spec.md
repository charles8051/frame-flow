---
id: frame-step
type: feature-spec
---

# Frame step: a paused player shows the frame it is on

**Status:** Accepted. Implemented: a paused seek shows its frame, a pause before the first frame shows one,
Play goes on from it, a caller can wait for the frame, as the seek bar's drag does, and a paused player
steps by one frame. See [Phases](#phases). Living document, rewritten as the feature changes.

**Date:** 2026-12-23.

**Decision record:** [adr.md](adr.md).

**Issue:** #544.

**Related:** #56 ([decoded-frame cache](../frame-cache/spec.md), proposed), #528 (frames from before a seek reach the sink), #680 (a
PRESENT GAP warning after a pause), #761 (no event names a seek's timeline), and the draft
[video pacer as a pure core](../../adr/video-pacer-as-a-pure-core.md).

## What

A paused player can be moved, but it cannot show where it moved to. This feature makes a paused
player show the frame at its position, and lets it move by one frame in either direction. A seek bar
can then scrub a paused video, and an application can step through it.

## Where it falls short today

A paused seek shows the frame at its target, also past the last frame. So does a pause that comes before
a playing item has shown a frame. `SeekToFrameAsync` completes when the frame has been shown, and a drag on
the seek bar waits for it before it sends the next target. `StepAsync` moves by one frame either way.
What is left:

- **A playing seek starts on the frame after the one asked for.** The run's floor admits the first frame
  at or after the target. This stays (decision 3).
- **On a source that cannot seek, a pause before the first frame shows nothing.** The old picture stays
  until Play. Some segmented network streams count as such a source (decision 7).

## Requirements

1. **A paused seek shows its frame.** On an item with video, a seek while paused shows one frame and
   the player stays paused. The clocks do not run and no audio is heard.
2. **The frame shown is the one at that time.** For a paused seek to T, it is the last frame whose
   time is at or before T. When there is none, it is the first frame. When T is past the last frame,
   it is the last frame.
3. **A clip shows its own frames.** A seek to a time in an item's range never shows a frame from
   before the item's start. A seek to the start shows the first frame at or after it.
4. **`Position` is where Play starts.** After a paused seek it is the target. After a step it is the
   time of the frame shown. A pause never moves it back over sound the audio sink has timed. Playing from
   there has audio and video together.
5. **A step moves one frame time.** Forward shows the first frame with a later time than the one shown.
   Backward shows the last frame with an earlier time. Where every frame has its own time, that is the
   next or the previous frame. Neither uses a frame rate, so both hold for a variable one.
6. **A caller can wait for the frame.** The step, and a form of seek, complete once, when the frame
   has been handed to the video sink or when it is known that it will not be. The result says which.
7. **A drag shows frames while it moves.** The seek bar sends the next target of a drag when the last
   one has landed.
8. **Waiting for a frame blocks nothing.** Play, pause, seek, skip, unload and dispose do not wait for
   a frame that has not landed. The newer command wins.
9. **The end of the source is not the end of the item.** Reaching the last frame by a step or a paused
   seek raises no end of stream, does not advance the queue and leaves the player paused.
10. **A step that shows nothing changes nothing**, apart from the move from `Ended` to `Paused` that a
    backward step makes.

## Public surface

```csharp
namespace FrameFlow.Player;

// FrameFlow.Playback.IPlaybackController gains the same two.
public interface IMediaTransport
{
    // Seeks, and completes when the destination frame has landed. Playing or paused.
    Task<Result<FrameLanding>> SeekToFrameAsync(
        TimeSpan position, CancellationToken cancellationToken = default);

    // Moves one frame while paused. Backward also works from Ended.
    Task<Result<FrameLanding>> StepAsync(
        StepDirection direction, CancellationToken cancellationToken = default);
}

// In FrameFlow.Playback, next to IPlaybackController, which Player references.
namespace FrameFlow.Playback;

public enum StepDirection { Forward, Backward }

public readonly record struct FrameLanding(
    FrameLandingOutcome Outcome,
    TimeSpan PresentationTime,   // The frame's, when Outcome is Shown.
    TimelineId Timeline);        // The frame's, when Outcome is Shown.

public enum FrameLandingOutcome
{
    Shown,        // The frame was handed to the video sink.
    NoFrame,      // A step with no frame left that way, a playing seek past the last frame,
                  // or no video to show. A paused seek past either end shows the end's frame.
    Superseded,   // A newer command took its place.
    Busy,         // A step only: the frame before it has not landed. Nothing was done.
}
```

A failed `Result` means the request could not be carried out: `InvalidOperation` when the state does
not allow it, or the error the source, the decoder or the sink met.

`SeekAsync` keeps its signature and still completes when the seek is accepted. While paused it shows
its frame as well.

Stepping from a key handler:

```csharp
var step = await player.StepAsync(StepDirection.Forward);
if (step is { IsSuccess: true, Value.Outcome: FrameLandingOutcome.Shown })
    label.Text = step.Value.PresentationTime.ToString();
```

### Compatibility

- `IMediaTransport` and `IPlaybackController` gain two members each. A type outside the library that
  implements either one has to add them.
- A paused `SeekAsync` now decodes and shows a frame. An application that seeks while paused and
  relied on the old picture staying sees a change.

## Semantics

| Case | Result |
|---|---|
| Step while `Playing` or `Rebuffering` | Fails, `InvalidOperation`. The caller pauses first, and awaits the pause: a step sent while the pause still waits its turn, behind a playing seek for example, finds the player playing. |
| Step with nothing loaded, in `Error`, on an item with no video, or on a player with no video sink | Fails, `InvalidOperation`. A player at `Ended` stays there. |
| Step on a source that cannot seek | Fails, `Source`, before anything is stopped (decision 9). A player at `Ended` stays there. |
| Forward on the last frame, or from `Ended` | `NoFrame`. |
| Forward past the item's end, or backward past its start | `NoFrame`. A step stays in the clip (decision 9). |
| Backward from `Ended` | Shows the frame before the last one shown. The player is `Paused`, also when there is none. |
| A step sent as the queue ends, before the player has reached `Ended` | `Superseded`, as a seek is. The next one is a step from `Ended`. |
| Either step when no frame has been shown since the last seek, load or jump | Shows the frame at `Position`. |
| A step while another frame has not landed | `Busy`. |
| A newer seek or play before the frame lands, or a skip or unload that takes effect | The older call completes `Superseded`. A skip that ends the queue keeps its last item, which still shows its frame. A skip before the first play only records itself and supersedes nothing. |
| Pause before a playing seek's frame lands, on an item whose clock is the wallclock | The player shows the frame at the seek's target, paused there. The call completes `Shown` with that frame's time (decision 7). |
| The same, on an item whose clock is the audio sink's | The player shows the frame at the position the sound had reached, and `Position` stays there. The call completes `Shown` with the time of the frame shown, which can be later than the frame at the target (decision 7). |
| The same, where the pause can show no frame: the source cannot seek, or the position is already at the item's end | The old picture stays. The call completes `Superseded`. |
| Pause just after Play, before any frame | As the three rows above, from where the run started. |
| Pause while a paused seek's frame has not landed, or after it has | Nothing changes. The frame still comes. |
| Dispose, or an error, before the frame lands | Dispose completes the call `Superseded`. An error fails it. |
| The caller's token is cancelled before the command starts | The command does not run. The task is cancelled. |
| The caller's token is cancelled later | The task is cancelled. The seek or step goes on. |
| `SeekToFrameAsync` past the last frame while paused | `Shown`, with the last frame (requirement 2). |
| `SeekToFrameAsync` on an item with no video, or while playing past the last frame | The seek is carried out. `NoFrame`. |
| The sink throws on the frame | Fails with the sink's error, which is also reported as any sink failure is. |

- **An attached picture is not video.** For this feature a cover image counts as an item with no
  video. A paused seek on one holds, as today.
- **Handed to the sink is not on the glass.** A caller that needs the moment of display uses
  `IFramePresentedSource` and matches the presentation time and timeline.
- **A playing seek is unchanged.** It starts at the first frame at or after the target.
- **Before the first play.** A loaded item that has not played can be sought and stepped. Loading one
  still shows nothing until Play, a seek or a step.
- **`PositionTick` stays silent while paused.** `FrameFlowPositionLabel` polls, so it follows a step.
- **Timelines.** Each still run has a timeline, and its frames carry it. A forward step that continues
  a still run stays on its timeline.
- **A refusal comes before `Busy`.** A step that could not be done anyway is told so, also when another
  frame has not landed.
- **"Has not landed"** covers a frame that a pause asked for, and a seek that is still being carried out.

## Cost

- **A paused seek, a backward step, and the first forward step after playing** each cost a seek and the
  decode from the keyframe. Media-clips measured 11 to 80 ms for a seek on 2 s keyframes and 200 to
  390 ms on 10 s keyframes, at 1080p30 with hardware decode. These decode the non-reference frames
  that those numbers may skip (decision 3), so phase 1 measures it again.
- **Later forward steps** cost a hand-off when the next frame is buffered, and one frame's decode
  otherwise.
- **A pause before the first frame** costs a seek and the decode from the keyframe again (decision 7).
- **Play after a paused seek** or such a pause resumes with no seek once the frame has landed. It costs a walk on an
  item that has not played before, and when audio had to be dropped (decision 8).
- **Play after a step** costs a walk on an item with audio.
- **A stream whose first decodable frame is late**, such as one that refreshes without keyframes, is
  walked again from further back, with the distance doubled each time (decision 3).
- **Sparse video** is read up to its next frame before the frame at T is known to be the one. A file
  with one picture and an hour of audio is read to its end. A newer command stops it.

## Phases

1. **A paused seek shows its frame.** The still run, its selection and delivery, the landing inside
   the runtime, a pause before the first frame, and Play from a still run (decisions 1 to 8).
   Built.
2. **Waiting for it.** `SeekToFrameAsync`, and the seek bar's drag (decision 6). Built.
3. **Stepping**, in both directions and from `Ended` (decision 9). Built.

Each phase is usable alone.

## Testing

- **Selection** (decision 3), a pure fold. CsCheck properties over generated non-decreasing frame times
  that include equal times and unknown ones: at most one frame is selected, it is the one the bound
  names, a frame below the item's start is never selected, and the fold reports none only when no frame
  meets the bound.
- **Round trip.** For any list of distinct times, a forward step then a backward step returns to the
  same time, away from the ends.
- **Delivery** (decision 4), a pure step function, checked for each of present, wait and none.
- **`ItemRuntimeProtocolWalkTests`** gains the still inputs and these invariants:
  - no clock runs and no audio resumes in a still run;
  - no end of stream is raised by a still run before Play, and a run that Play resumes raises its end
    once;
  - a Play over a complete still run stops no run and starts none, so nothing plays twice;
  - every request gets one landing, whichever of play, pause, seek, rewind, fault and dispose follows;
  - a delivery with an older number changes nothing;
  - a pause starts a still run only over a run that has shown no frame, and a pause of an item that has a
    still run changes nothing;
  - `Position` moves only by a seek's commit, a step's landing, or a pause that goes back to the run's
    start, which only an item paced by the wallclock does.
- **`PlaylistItemModel`** and the ordering explorer learn the still run and forward its landings.
- **Shell tests** cover a cancelled token, a sink that throws, and a frame held inside the sink across
  a pause and a step. They wait on the landing or the sink's own signal, never on time (ADR-0072).
- **Integration,** each by comparing the times of steps with those of a pass over the file: B-frames, a
  start offset, and a step back across a keyframe use corpus files that exist. A variable frame rate,
  audio that outlasts the video, sparse video with audio, and a cover image need new entries in
  `scripts/generate-test-corpus.cs`. A pause over the gap in the sparse file, and over the audio's tail,
  wait on the audio sink's first block at the target.

## Out of scope

- **A decoded-frame cache.** Each backward step decodes from a keyframe. [The cache](../frame-cache/spec.md)
  (#56, proposed) makes repeated steps cheaper.
- **Step keys in `FrameFlowPlayerChrome`.** The members here are enough to add them.
- **Steps of more than one frame.**
- **A poster frame on load, and the frame of a clip reached by a paused jump or skip.** Both still show
  nothing until Play. `SeekToFrameAsync(item.Start)` shows one explicitly.
- **Audio while scrubbing or stepping.**

## Known limitations

- **A configurator that drops or retimes frames changes what a step means.** Selection reads the times
  of decoded frames. The frame shown is the one that comes out of the configurator.
- **A configurator that holds frames can hold the landing.** The call is pending until a newer command
  or the caller's token ends it. The player itself is not blocked.
- **Frames with no time.** A stream whose frames carry no timestamp and none FFmpeg can estimate cannot
  be sought to a frame. The landing is `NoFrame`.
- **Frames that share a time.** A step passes over all the frames at the time shown (requirement 5).
- **Times that go backwards.** Selection takes decoded frames to be in time order, as the pacer does. On a
  damaged stream that breaks this, a seek or step can show the wrong frame.

## Open questions

1. Should a drag on the seek bar pause a playing item and resume it on release? Without that, a scrub
   while playing starts audio at each landing. It is the seek bar's policy, not the runtime's.
2. Is the first forward step's walk noticeable enough on long keyframe intervals to convert the paused
   run in place instead? Decision 9 says what that has to handle. Phase 3 measures it.

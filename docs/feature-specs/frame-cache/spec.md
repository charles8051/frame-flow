---
id: frame-cache
type: feature-spec
---

# Decoded-frame cache: a paused player keeps the frames around the one it shows

**Status:** Accepted. Built: steps, and paused seeks that wait for their frame, for frames in CPU memory and
for D3D11 frames. Living document, rewritten as the feature changes.

**Date:** 2026-12-23.

**Decision record:** [adr.md](adr.md).

**Issue:** #56.

**Builds on:** [Frame step](../frame-step/spec.md), whose still runs decode the frames kept here.

**Related:** [ADR-0081](../../adr/ADR-0081-fixed-pool-budget.md) (decoder surfaces are budgeted),
[ADR-0084](../../adr/ADR-0084-frames-carry-their-timeline.md) (frames carry their timeline),
[ADR-0080](../../adr/ADR-0080-one-ownership-contract-for-graph-items.md) (frames are not written to).

## What

Each backward step decodes from the previous keyframe up to the frame it shows, and throws away every
frame on the way. The next backward step wants the last frame thrown away, and decodes them all again.

This feature keeps those frames. The first backward step costs what it costs today. The ones after it
show a frame that is already decoded, until the kept frames run out.

## Where it falls short today

Stepping back through a group of pictures of n frames decodes about n²/2 frames. With a keyframe every
10 s at 30 fps, n is 300 and the total is about 45,000.

In a player window at 720p30 with D3D11VA decoding, a backward step took 17 to 198 ms with a keyframe
every 2 s, and up to 1.3 s with one every 10 s. A held key repeats about every 33 ms.

## Terms

- The **window** is the run of consecutive decoded frames that is kept.
- A **walk** is a still run's decode from a keyframe to the frame it wants.
- A **hit** is a request the window answers. A **miss** is one that needs a walk.

## Requirements

1. **A hit shows the frame a walk would have shown.** The cache changes how long a request takes and
   nothing else about its answer.
2. **When in doubt, it is a miss.** The window answers only when the frames in it prove the answer. A
   request it cannot prove is walked, as today.
3. **Playing costs nothing.** No frame is kept, copied or counted while the player plays.
4. **An application that never steps or drags pays nothing.** A plain paused `SeekAsync` keeps no frames.
5. **What is kept has a limit in bytes of pixel data,** which the application can set and can set to zero.
   It holds during a walk, not only after it. It does not count frames that are no longer kept but that the
   run or the sink still holds (decision 7).
6. **The memory goes back when it is no longer useful:** at Play, at a move to another source, at unload,
   on an error and at dispose.
7. **The decoder's own surfaces are never kept.** A decoder with a small fixed pool behaves as it does
   today (ADR-0081).
8. **A hit goes through the configurator.** An overlay or a filter that the application wires into the
   video path is on a kept frame as it is on a decoded one.
9. **The cache cannot fail a request.** When a frame cannot be kept, the walk goes on and later requests
   are walked.

## Public surface

```csharp
namespace FrameFlow.Player;

public interface IPlayerBuilder
{
    // The most pixel data each player keeps in decoded frames while paused, in bytes. It does not
    // bound the player's memory: a few frames that were let go can still be on their way to the
    // screen, and a GPU surface or a pooled array can be larger than the pixels in it.
    // Defaults to 256 MiB. Zero keeps none.
    IPlayerBuilder WithPausedFrameCache(long maxBytes);
}
```

A negative value throws `ArgumentOutOfRangeException`. `StepAsync`, `SeekToFrameAsync` and `SeekAsync`
keep their signatures, results and semantics.

`PlaybackDiagnosticsSnapshot` gains the window's frames and bytes, the time it covers, and the hits and
misses since the item was loaded. A miss while the window holds frames is counted apart from one with no
window, because only the first says that the limit is too small.

### Compatibility

`IPlayerBuilder` gains a member. A type outside the library that implements it has to add one.

## What it holds

The frame's format decides how many fit. These are for 256 MiB, before a driver's own alignment:

| Frame | Where it is | Bytes | Frames | Time at 30 fps |
|---|---|---|---|---|
| 720p NV12 | GPU | 1.4 MB | 194 | 6.5 s |
| 1080p NV12 | GPU | 3.1 MB | 86 | 2.9 s |
| 1080p BGRA | CPU | 8.3 MB | 32 | 1.1 s |
| 4K NV12 | GPU | 12.4 MB | 21 | 0.7 s |
| 4K P010 | GPU | 24.9 MB | 10 | 0.3 s |
| 4K BGRA | CPU | 33.2 MB | 8 | 0.3 s |

A limit that fits fewer than eight frames of an item keeps none for that item. A walk reads a few frames
past the one it shows, and a smaller window would hold little else.

## Semantics

| Case | Result |
|---|---|
| Backward step, the frame before is in the window | Hit. |
| Backward step from the window's oldest frame | Miss. The walk starts a new window that ends just past the frame it shows. |
| Backward step from the item's first frame, where the window shows that it is the first | `NoFrame`, with no walk. |
| Forward step after backward ones | Hit, up to the window's newest frame. |
| Forward step from the window's newest frame, after a hit | Miss. The walk's run then goes on forward without another, as today. |
| Forward step in a run that decoded the frame shown | As today: the run hands over its next frame. The window takes it in and lets its oldest go. |
| Forward step from the last frame of the item, which the window knows to be the last | `NoFrame`, with no walk. |
| `SeekToFrameAsync` while paused, to a time the window covers | Hit. `Position` is the target, as for any paused seek. |
| `SeekToFrameAsync` while paused, to any other time | Miss. The walk starts a new window. |
| `SeekAsync` while paused | Walked, whether or not the window covers it. The window stays. |
| Any seek while playing | As today. There is no window. |
| `SeekToFrameAsync` while paused, where the window shows that the clip has no frame | `NoFrame`, with no walk. `Position` is the target. |
| Play after a hit | Repositions at `Position` and starts a playing run, which costs a walk. |
| Play after a walk | As today. |
| Play, in every case | Drops the window. |
| A newer command during a walk | Ends the walk. The window keeps what the walk had put in it. |
| A step from `Ended` | Miss. Playing kept nothing. |
| Another clip of the same source, reached while paused | The window stays, and answers only with frames inside the new clip. |
| The GPU device is lost | Miss. The walk fails and the player reports the loss, as today (ADR-0089). |

- **A backward step after a plain seek is a miss.** The seek kept nothing. The step's own walk keeps the
  frames, and the step after it is a hit.
- **The end of a seek bar's drag is a plain seek.** It walks to the frame already on screen, so Play after
  a drag resumes at once, as today. The window from the drag stays, so a backward step after it can hit.
- **Each hit has a timeline of its own,** as each backward step has today, and its frame carries it.

## Cost

Measured on one discrete GPU with D3D11VA, decoding a clip as fast as it goes and handling each frame as
named. The copies went round 40 surfaces. H.264 at 1080p (240 frames), HEVC at 4K (120 frames), two rounds.

| Per frame | 1080p | 4K |
|---|---|---|
| Decode only | 1.7 to 2.0 ms | 2.5 to 2.6 ms |
| Decode, and copy the surface on the GPU | 1.9 ms | 2.8 to 3.4 ms |
| Decode, and read back to CPU memory | 5.7 to 6.6 ms | 20.9 to 23.5 ms |

- **A walk that keeps GPU frames** costs one surface copy more for each frame it decodes. That is less than
  0.3 ms at 1080p and up to 0.8 ms at 4K.
- **A walk that keeps CPU frames** costs nothing more. They are kept by reference.
- **A hit** stops a run and starts one, with no demuxer seek and no decode. The table below has it.
- **Stepping back through n frames** costs one walk for each windowful in place of one for each frame. The
  300 frames above take 4 walks and about 700 decodes at 1080p NV12.
- **Memory** is about the limit, for each player that is paused and has stepped or dragged. On top come a few
  frames that the run or the sink still holds, and what a driver adds to each surface or the array pool to
  each frame in CPU memory (decision 7).

Twenty steps back from 3.9 s, then twenty forward, with software decoding into a sink that only releases its
frames. Both clips have one keyframe, at their start. The time is the median, from the call to its completion.

| Backward step | 1080p H.264 | 4K HEVC |
|---|---|---|
| With nothing kept | 162 ms | 670 ms |
| To a kept frame | 0.2 ms | 0.2 ms |

At 4K the limit holds 8 frames, so 3 of the 41 steps walked.

The same with D3D11VA decoding, and the frames kept on the GPU:

| Backward step | 1080p H.264 | 4K HEVC |
|---|---|---|
| With nothing kept | 156 ms | 237 ms |
| To a kept frame | 0.3 ms | 0.3 ms |

At 4K the limit holds 21 frames, so 2 of the 41 steps walked.

A paused drag over the same clips: twenty `SeekToFrameAsync` back from 3.9 s, 45 ms apart. The time is the median,
from the call to its completion, and the last column is all twenty.

| Backward drag | Nothing kept | To a kept frame | All twenty, kept frames on |
|---|---|---|---|
| 1080p H.264, software decoding | 132 ms | 0.2 ms | 8 ms |
| 1080p H.264, D3D11VA | 157 ms | 0.3 ms | 8 ms |
| 4K HEVC, software decoding | 602 ms | 0.4 ms | 1.8 s, 3 walks |
| 4K HEVC, D3D11VA | 234 ms | 0.3 ms | 0.25 s, 1 walk |

Play after the drag took 34 ms to its first frame when the drag ended with a plain seek, as the seek bar's does. When
it ended on a hit, it took 88 to 95 ms at 1080p and 123 to 427 ms at 4K.

## What it does for a drag

- **Dragging backward inside the window** shows each frame without a walk.
- **Dragging forward** gains nothing. The frames ahead have not been decoded, so each landing walks from
  the keyframe. See [Out of scope](#out-of-scope).
- **Dragging back further than the window** walks once for each windowful.
- **Dragging forward past the window's end** walks at each landing, and each walk replaces the window. That is also
  what a drag back and forth does once it has gone further than the window holds: on the way back, each target is
  past the newest frame kept.
- **A drag on a playing item** gains nothing. The seek bar does not pause it, so there is no window.

## Phases

1. **Steps, for frames in CPU memory.** Built. The window, its answers, and the run that reads from it
   (decisions 1 to 3 and 5). It covers software decoding, and hardware decoding into a sink that takes CPU
   frames. The builder member and the diagnostics come with it.
2. **D3D11 frames.** Built. The surface copy (decision 4). It covers the presenter that takes GPU frames on
   Windows.
3. **Drags.** Built. `SeekToFrameAsync` on a paused item asks the window first (decision 6).

Each phase is usable alone. A frame that no phase covers is not kept, and its requests are misses.

## Testing

- **The answer** is a pure function of the frames' times and the request. CsCheck generates a list of times,
  with equal and unknown ones, a window cut out of it, a clip's bounds and a request. The property is
  requirement 1: the window's answer is a miss, or it is the frame that the same selection picks from the
  whole list. A second property states that a request strictly inside the window is never a miss, so a cache
  that always misses fails.
- **The window** is a pure fold over each frame's time and size. Its bytes never pass the limit, its frames
  are consecutive ones of the input, and every frame that goes in comes out exactly once.
- **Round trip.** Over any window, a backward step then a forward step returns to the same time.
- **`ItemRuntimeProtocolWalkTests`** gains hits and misses, and these invariants:
  - a hit seeks no demuxer and resets no decoder, and a seek's hit has moved the clocks to its target;
  - a Play after a hit always repositions;
  - no window outlives a Play, a free or a fault;
  - every request still gets one landing.
- **Ownership.** A test pool counts its rents and returns. After Play and after dispose, every frame kept
  has been returned, with one held inside the sink across a hit.
- **Integration.** Step back and forth over a whole group of pictures and compare each frame's time and
  pixels with those of a pass over the file, once with the limit at zero and once with a small one. The
  B-frame, start-offset, variable-rate and sparse files of the frame-step tests are the corpus.
  A drag back over each file and forward again does the same, and checks `Position` at each landing.
- **D3D11.** The copy of a surface holds the same samples as the surface, at 8 and 10 bits and at a size that
  the decoder pads, and the presenter's converter draws the same picture from both. Held copies hold none of
  the decoder's surfaces. The integration tests above also run with D3D11 frames that are never read back on
  the way.

## Out of scope

- **A faster first step or first landing.** It still walks. Only a shorter keyframe interval or a faster
  decoder helps it.
- **Forward drags.** A paused seek ahead of the frame shown, in the same group of pictures, could go on
  decoding from where the still run is and not from the keyframe. That is a change to the still run, needs
  no memory, and is worth more to a forward drag than any cache.
- **Keeping frames while playing,** so that the first step back after a pause is a hit.
- **More than one window,** thumbnails, and lower-resolution proxies on disk.
- **A limit shared by several players.**

## Known limitations

- **D3D12VA, Vulkan, VAAPI, CUDA and VideoToolbox frames are not kept.** A player that presents from one of
  those walks at each backward step, as today.
- **A configurator that writes into its input frame** breaks ADR-0080. Until now nothing read the frame
  again. With a window, the change shows up on a later step.
- **A damaged stream** can decode to different frames from one keyframe than from another. The window holds
  what its own walk decoded.
- **Released CPU memory may not leave the process at once.** Frames rent from the shared array pool, which
  keeps some arrays until it trims them.

## Open questions

1. Is 256 MiB the right default? It is about a quarter of a second at 4K on the CPU path. The player does
   not know how much video memory is free, and nothing in `FrameFlow.Playback` asks.
2. Should Play over a hit have its walk started in the background, so that the Play is immediate? It would
   decode for a Play that may not come.
3. Which backend follows D3D11? The growable pools (D3D12VA, Vulkan, VideoToolbox) could keep the decoder's
   own frames, but a released D3D12VA or Vulkan frame stays in its pool until the decoder closes, so
   requirement 6 would not hold there.

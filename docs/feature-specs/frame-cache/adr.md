---
id: frame-cache-adr
type: feature-adr
---

# Decoded-frame cache: decisions

The decisions behind [the spec](spec.md). Append-only once accepted: a decision that changes is superseded
by a new one, not rewritten. A decision a second feature starts citing graduates to a numbered ADR.

Terms are the spec's (window, walk, hit, miss) and [frame step's](../frame-step/adr.md) (still run, request,
landing, frame shown).

## Decision 1: the cache is one window, which a walk fills as it decodes

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-24).

### Context

A still run decodes every frame from its keyframe on. `PrerollDiscard` is not armed, no packet is dropped on
a full queue, and nothing is skipped for lateness (frame-step decisions 2 and 3). So its frames are
consecutive ones of the source. `StillFrameSource` sees all of them, and disposes the ones before the frame
it selects.

A step needs more than frames near its target. It needs to know that no frame is missing between two of
them, or it would pass over one without a sign.

### Decision

- **The window is a list of consecutive frames,** in time order. It is filled at the source, before the
  selection and after the filter that ends the run at the clip's end.
- **It takes in every frame from the walk's first,** also the ones the selection drops, and the ones the run
  decodes after its landing.
- **A new frame that does not fit pushes out the oldest.** A walk moves forward and stops a few frames past
  the one it shows, so what is left is the frames before that one, which a backward step wants.
- **There is one window for each item.** The first frame that a new walk puts in replaces what was there. A
  walk that is superseded before it has decoded anything leaves the old one.
- **It records two facts beside the frames:** whether the walk began at the source's start and has lost no
  frame since, and whether the input ended after the newest frame, and at which clip end.
- **A frame with no time, or one earlier than the newest, is not taken in.** The selection ignores both.

### Consequences

- The window's frames are consecutive by construction. Nothing checks for gaps.
- At the window's oldest frame, a backward step walks to the frame before it. The new window holds that
  frame, a windowful before it and a few after it.
- Two walks that meet are not joined. A forward step past the end of the newer window walks again.

### Alternatives considered

- **A map from time to frame,** evicted by last use, as #56 describes ("keyed on presentation time"). It can
  answer a paused seek to an exact time. It cannot answer a step, because it does not know what lies between
  two of its entries.
- **Several windows, joined where they meet.** It saves a walk when the user turns round far from where they
  started. It needs a rule for which window gives up memory, and a proof that two walks decoded the same
  frames where they overlap. It can be added behind the same answer.
- **Take in only the frames close to the target,** by estimating the frame interval. A wrong estimate would
  cost frames and not correctness. It saves a surface copy of at most 0.3 ms on a decode of 2 ms, so it is
  not worth a second rule.

## Decision 2: the selection that serves a walk also answers from the window

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-24).

### Context

`StillFrameSelection` picks a request's frame out of decoded frames in time order. It already says when it
cannot tell: `Open` when it needs a later frame, and `BeganTooLate` when an earlier one may be missing.

### Decision

**The answer is that selection, folded over the window's times.** Nothing else decides a hit.

| The fold ends with | The answer |
|---|---|
| `Selected` | A hit, with that frame |
| `None` | No frame that way, with no walk |
| `BeganTooLate` | A miss: the frame may be before the window |
| `Open` | A miss: the frame may be after it |

- The fold is told that it began at the source's start only when the window did, and has lost no frame.
- It is told that the input ended only when the window recorded that, and the request's run would end at the
  same place.
- Frames at or past the end of the request's run are left out, as the run would leave them out.
- The answer is a pure function in `FrameFlow.Playback.Core`, over the times and the two facts. The runtime
  gives them to `ItemRuntimeProtocol`, which decides between a hit and a walk.

### Consequences

- Requirement 1 follows from both paths running one rule on the same frames.
- A clip's start, its end, equal times and unknown times need no rules of their own.
- The fold reads the window from its oldest frame. That is at most a few hundred comparisons for a request.

### Alternatives considered

- **A binary search for the neighbour.** Faster, on a list where speed does not matter. It would be a second
  statement of the rule, and the two would have to be kept the same.

## Decision 3: a hit is a still run that reads the window instead of the decoder

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-24).
**Amends:** frame-step decision 8, by a still run that Play never resumes, and frame-step decision 9, by a
backward step that does not seek. ADR-0084 decision 2, by a run whose frames the decoder did not stamp.

### Context

A kept frame has to reach the screen by the pause gate, the application's configurator and the pacer, or it
would lack the overlay that every other frame has. The run that decoded it has later frames waiting in the
graph's edges and the pacer's ring, ahead of anything put in now.

### Decision

- **A hit stops the run under way, flushes the pacer and starts a still run,** as a backward step does today.
  The run has its own number, timeline and graph.
- **Its video source reads the window,** from the frame selected to the newest, and then ends. No pump runs,
  the demuxer is not moved, and the decoders are not touched. Its audio path has nothing in it.
- **The pacer, the request and the landing are unchanged.** So are the rules for a newer command.
- **Each frame it reads is given the run's timeline.** Within one timeline a consumer may take frames to be in
  order (ADR-0084), and a hit goes backward. The frame is a second frame object over the same pixels, which
  holds a reference to them. The kept one is not changed.
- **A forward step in such a run asks the window first.** On a hit, the pacer hands over the run's next frame.
  On a miss, it walks.
- **"None" from the pacer cannot mean the end of the item here,** because the source ended at the window's
  edge. The core asks the pacer only for a frame that the window has.
- **Play always repositions.** Nothing in the run can play on. The run is marked, as one whose audio was
  dropped is.
- **The end of its graph raises no end of stream,** then or at Play.

### Consequences

- The demuxer and the decoders stand wherever the last walk left them. Every command that decodes
  again after a hit seeks and resets them first.
- A hit rebuilds the graph, so the configurator runs again, as it does for each backward step today.
- `CpuVideoFrame` needs a frame that shares another's storage. `GpuVideoFrame` has one in `av_frame_clone`.

### Alternatives considered

- **Hand the kept frame straight to the sink.** It is the least work for each hit. The configurator would be
  passed over, and the pacer's order of calls to the sink would need a second writer.
- **Keep frames after the configurator,** as they reach the pacer. The frames before the one selected never
  get that far, and they are the ones wanted. Sending them would run the configurator on a whole walk.
- **Put the kept frame into the run under way.** Its edges and ring would have to be emptied of later frames,
  which is what stopping the run does.

## Decision 4: CPU frames are kept by reference, and GPU frames as copies on the GPU

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-24).

### Context

A decoder's fixed pool has a few spare surfaces, and it faults when they run out (ADR-0081). A growable pool
is guarded at the graph's budget, and D3D12VA and Vulkan keep a released surface until the decoder closes.
Keeping the decoder's own GPU frames would mean declaring the whole window in that budget, for every item,
also when nobody steps.

Measured for each frame on one GPU with D3D11VA (the spec's cost table): decoding takes about 2 ms at 1080p
and 2.5 ms at 4K. A copy to another surface adds less than 0.3 ms and up to 0.8 ms. A readback to BGRA adds
about 4 ms and 20 ms.

### Decision

- **A frame in CPU memory is kept with `AddRef`.** This covers software decoding, and hardware decoding that
  the decoder reads back. Its storage is an array and no decoder waits for it.
- **A D3D11 frame is copied into a surface the window owns,** on the decode device, and the decoder's surface
  is released at once. The copy goes through the device's multithread-protected context, as the presenter's
  copy does.
- **The copy is an ordinary `GpuVideoFrame`.** It comes from an FFmpeg frames context of the window's own on
  the same device, with the source's software format and the bind flags a shader needs, and it carries the
  frame's colour tags, matrix, shape and rotation. Presenters, readback and operators take it as they take a
  decoded one, and the presenter does not see a new device.
- **A surface is reused only once nobody holds it.** The window, the run and the sink each hold a reference. A
  surface that is pushed out goes back to the pool at the last release, as any FFmpeg pool's does, so a frame on
  screen is never written over. Until then the next frame takes another surface. The pool is freed once the
  window is dropped and the last of its frames is released.
- **Any other GPU frame is not kept,** and the window stays empty for that item.
- **A copy that fails empties the window and ends its filling** for that run. The walk goes on.
- **A lost device makes every request a miss.** The runtime asks the device before it answers from GPU frames,
  whether the device was lent or the decoder created it. The walk then fails, and the loss is reported as it is
  today (ADR-0089). A presenter that is given a frame of a lost device drops it, and the landing would say
  `Shown`. The run that follows lets go of the copies.

### Consequences

- A window never counts against the decoder's budget. ADR-0081 needs no change.
- `DecodePoolMetrics` counts every `GpuVideoFrame` as a surface of a decoder's pool. A kept copy has to be left
  out, or the gauge reads as an exhausted pool.
- At 1080p, NV12 on the GPU keeps 2.7 times as many frames for the same bytes as BGRA on the CPU.
- FFmpeg makes a D3D11 pool with a shader's bind flag, for NV12 and P010, and the presenter's converter takes a
  surface from it. Tests cover both. The pool starts empty and makes one texture for each surface, since a pool
  of one texture array would be of a fixed size.
- FFmpeg has no copy from one D3D11 surface to another, so the window makes the copy itself, under the lock that
  FFmpeg takes for the device's context.

### Alternatives considered

- **Read every kept frame back to CPU memory.** One path for all backends. It would make the walk more than
  three times as long at 1080p and eight to nine times as long at 4K.
- **Keep the decoder's surfaces and size its pool for them** with `extra_hw_frames`. The number is fixed when
  the decoder opens, so every item would allocate the whole window in video memory before anyone paused.
- **Keep compressed packets and decode them again.** The packets are not what a step waits for. The decode is.

## Decision 5: frames are kept only for a caller that steps or waits, and only until Play

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-24).

### Decision

- **A run fills the window when a step or a `SeekToFrameAsync` started it.** The run that a plain paused
  `SeekAsync` or a pause starts does not, and neither does a run that plays.
- **A step that goes on in a run which was not filling the window does not make it start.** The window would
  lack the frame shown.
- **Play drops the window as it is accepted.** So do a free of the item, a fault and a dispose. A frame still
  inside the sink lives until the sink lets go of it.
- **A paused jump to another clip of the same source keeps it.** The frames are the source's, and decision 2
  applies the clip's bounds.

### Consequences

- An application that only plays, pauses and seeks never allocates for this.
- The first backward step after a plain seek walks, though that seek had just decoded the frames it wants.
- Stepping, playing for a moment and stepping again starts from an empty window.

### Alternatives considered

- **Fill it for every still run.** The first backward step after a paused seek would be a hit. Every
  application that seeks while paused would hold up to the limit from then on, whether or not it can step.
- **Fill it while playing,** so that the first step back after a pause is a hit. It costs a copy for every
  frame of every playback, and a playing run drops and skips frames, so its frames are not consecutive.
- **Keep it through Play.** The playing run needs the memory and the GPU more, and the position leaves the
  window within seconds.

## Decision 6: a seek that waits for its frame may hit, and a plain seek never does

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-24).

### Context

Play resumes at once over a paused seek's still run, because the run holds the audio and the frames after the
target (frame-step decision 8). In a player window it took 34 to 48 ms. A hit has no such run, so Play after
it repositions.

The seek bar sends the targets of a drag with `SeekToFrameAsync` and the last one with `SeekAsync`
(frame-step decision 6).

### Decision

- **A paused `SeekToFrameAsync` asks the window first.** On a hit it seats the clocks on the target, as any
  paused seek does, and leaves out the demuxer's seek and the decoders' reset.
- **A plain paused `SeekAsync` always walks.** Its caller is likely to play next.

As implemented:

- **The window is read once the run before the seek has ended,** as for a step. That run can add to the window until
  then, and push out the frame that was to answer.
- **The seek commits when the window answers.** One that is cut short before that has moved nothing, and one cut
  short after it is at its target.
- **An answer of no frame commits too.** `Position` is the target, no run starts, and the landing is `NoFrame`. A
  walk would have ended there as well.
- **An item that has faulted since is not asked,** and the seek ends as it does without a window.

### Consequences

- Play after a drag is as fast as it is today, because the drag's last target was walked.
- An application that seeks with `SeekToFrameAsync` and then plays waits for a walk at Play when the seek was
  a hit. The walk has moved from the seek to the Play.

### Alternatives considered

- **Let both hit.** The common paused seek then Play would lose its immediate resume whenever the target was
  near.
- **Show the kept frame, and walk to the same target behind it.** Both the seek and the Play would be fast. The
  item would have two runs that want the sink. The spec's open question 2 is a smaller form of this.

## Decision 7: the limit is in bytes, for each player, and on by default

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-24).

### Decision

- **The limit counts each kept frame's pixel bytes,** from its format and size. It is checked before a frame
  is taken in, so the window gives up its oldest first.
- **It counts what the window keeps.** A frame that was pushed out while the run or the sink held it lives until
  they let go. The pacer's ring, the graph's edges and the sink bound how many those are.
- **The default is 256 MiB.** Zero turns the cache off.
- **An item of which fewer than eight frames fit keeps none.**
- **A prepared item has no window.** It has not been stepped.

### Consequences

- The number of frames follows from the item, and changes between items of a playlist.
- Several paused players each have the limit. An application with many of them sets it lower.
- A driver may use more than the pixel bytes for a surface.
- A frame in CPU memory is held in an array from the shared pool, whose lengths are powers of two. The array is
  1% longer than the pixels for BGRA at 1080p or 4K, 35% for NV12 at 1080p, and always less than twice as long.

### Alternatives considered

- **A limit in frames or in time.** Neither says what it costs: the same second is 93 MB at 1080p NV12 and
  about 1 GB at 4K BGRA.
- **Off by default.** Decision 5 already keeps it from anyone who does not step or drag, and those who do would
  have to find the setting to get rid of a second's wait.
- **A share of the free video memory.** The one query for it is in the DirectML package and on Windows only.

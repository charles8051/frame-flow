---
id: adr-0084
type: adr
---

# ADR-0084: Frames carry the timeline they belong to

## Status

**Accepted (2026-10-13) and implemented (2026-10-13)** under #677: staging slice 1 in #678, slice
2 in #683, #686 and #681, and slice 3 in #688. Slice 4 is optional and not done.
[Implementation](#implementation) lists what shipped, what differs from the decisions, and what is
left. Proposed on 2026-10-12, and revised on acceptance for items prepared ahead (#674):
ids identify a timeline but carry no order, and order comes from presentation. Amended on
implementation: decision 5's table names the join's action on a secondary's new timeline.
[Revision history](#revision-history) lists what changed.

> **Amended 2026-12-23.** [Decision 5](#5-stateful-consumers-take-order-from-presentation) gains a
> rule for the PRESENT GAP tracker alone: time the position clock stands still is left out of a
> frame's wait (#680). A pause keeps the timeline, so following the timeline does not cover it.

> **Amended 2026-12-23.** A paused seek on an item with moving video no longer waits for Play to start
> a run. It starts one that shows the frame at the target, and that frame carries the run's id
> ([decision 1 of the frame-step record](../feature-specs/frame-step/adr.md)). It amends decision 2's
> paused seek and answers open question 4. The Play that follows goes on over that run, so a paused seek
> and its Play still make one timeline, which starts with the frame the seek showed. A Play that finds the
> run not complete starts another, with another id
> ([decision 8 of the frame-step record](../feature-specs/frame-step/adr.md)). A pause that comes before a
> run has shown a frame ends that run's timeline and starts one for the frame it shows
> ([decision 7 of that record](../feature-specs/frame-step/adr.md)). No event names it, as none names a
> seek's (#761). An id is still minted once per run number, after the previous run's work has ended.

> **Amended 2026-10-16.** [Decision 7](#7-every-event-that-starts-a-timeline-names-it) answers open
> question 5 (#756): the playlist transition and the loop event name the timeline their item presents
> under, and a run's id is now given when the run takes its number rather than when it starts.
> Decisions 1 to 6 are unchanged.

> **Amended 2026-10-14.** `SubstrateSession.RepositionAsync` and `LaunchSessionTasks`, which this
> record names, are gone: [ADR-0086](ADR-0086-work-in-flight-held-until-it-ends.md) put the item
> runtime on a pure core (#740). A run's id is now minted in `SubstrateMedia.BeginRun`, which the
> runtime performs only when its core starts a run, so still after the previous run's work has
> ended and after the reset that follows a reposition. The decisions are unchanged.

Motivating issues: #621 (`PresentedResults` has no item boundary), #641 (LiveCaptioning shows
captions for audio from before a seek or loop) and #624 (a PRESENT GAP warning when a new item
starts after `Ended`). It would also replace the inference rules that #620 and #619 added to the
Whisper window and to `CaptionTimeline`, and the example machinery in #670. Not covered: #669 (an
audio-only file leaves the previous file's caption on screen) and #671 (audio that ends before its
video stalls the picture). [What it does not fix](#what-it-does-not-fix) says why.

Line numbers are on `main` at 2452a17, except where the revision added them, which are at 45acf7e.

**Related:**

- [ADR-0056](ADR-0056-seek-invalidation-via-iseekresettable.md): `ISeekResettable`, the reset the
  session runs on its own components at a reposition. This record keeps it and covers what it
  cannot reach (decision 6).
- [ADR-0073](ADR-0073-sync-window-join.md): the sync-window join, whose backward-step rule is one
  of the inferences this replaces for tracked sources. Its open question on moving
  `ISeekResettable` into `FrameFlow.Graph` is declined here.
- [ADR-0076](ADR-0076-playlist-session-protocol.md) decision 5 and
  [the playlist end-of-queue draft](playlist-end-of-queue-replay-and-faults.md): the session numbers
  each run of an item. This record turns that number into a value that leaves the session.
- [Playlist events name their item](playlist-events-name-their-item.md): identity on transport
  events. This record puts identity on the data, because events are not ordered against frames.
- [ADR-0080](ADR-0080-one-ownership-contract-for-graph-items.md): the ownership contract for graph
  items. Decision 3 follows its rules for a field that new items copy from their inputs.
- [ADR-0036](ADR-0036-decoded-media-stream-decoupled-from-playback.md) and
  [ADR-0022](ADR-0022-long-lived-workers-with-pause-gate.md) use "epoch" for a cancellation scope.
  This record says "timeline" so the two are not confused.

## Context

### The session knows when the timeline breaks

A timeline breaks whenever the next frame is not the continuation of the last one: a load, a seek,
a loop, the next item, a `ReplaceAsync`, a clip that opens at a start position. The session decides
and carries out every one of them, and two code paths cover them all.

- **A reposition.** `SubstrateSession.RepositionAsync` (`SubstrateSession.cs:1281-1462`) serves a
  seek, a loop, a hand-off to another item of the same source, and a clip's start. In order, it
  closes the gates, stops the run, increments the session's run number (`:1337`), flushes the pacer
  (`:1347`), seeks the demuxer, resets the registered components (`:1368-1371`), reseats both clocks
  (`:1376`, `:1393`) and, if playing, launches the next run. A seek rebuilds the graph
  (`:1121-1128`); a loop and a same-source hand-off run the same graph again (`:1174-1208`).
- **A new session.** The next item from a different source disposes the old runtime and opens a
  new `SubstrateSession` (`PlaylistSessionProtocol.cs:916-1025`), with a new graph and pacer and the
  same warm sinks.

Counters for these breaks already exist: the controller's session generation
(`PlaybackControllerCore.cs:121-130`), the playlist's item generation
(`PlaylistSessionProtocol.cs:703`), the session's run number (`SubstrateSession.cs:194`), the
pacer's run id (`ClockSelectVideoSink.cs:458`). None of them reaches a frame.

### An item prepared ahead decodes before it plays

An item can be prepared while another plays (#674). Its runtime opens detached, positions at its
start and warms up without touching the shared sinks or clock (`SubstrateSession.cs:119-120`,
`:199`, `:835`), so its run starts, and its decoders produce items, before it is promoted.

Those items wait behind its closed gates. Every graph is wired source, gate, configurator, sink
(`SubstrateSession.cs:1735-1760`, `:1899-1911`), so no configured operator, tap or sink sees them
until the runtime is promoted and its gates open. The outgoing item is disposed, and its graph
stopped, before the next item is promoted or opened (`PlaylistSessionProtocol.cs:927-948`). So
inside the player's graphs and at its sinks, items arrive in presentation order, whichever runtime
made them. A first-in, first-out path fed from inside the player's graphs, such as one channel
written by a tap, keeps that order too, because the outgoing graph stops before the next one starts.
A path that can reorder, such as several queues or parallel workers, does not: an item delayed on it
can arrive after the next timeline's first item. And the order in which runs start does not match
presentation order at all: a prepared run starts before the playing item's later loops and seeks.

### Nothing downstream is told

A video frame carries its presentation time, duration, format, memory domain, sample aspect ratio
and rotation (`IVideoFrame.cs:36-95`). `PcmAudioBuffer` carries its presentation time
(`PcmAudioBuffer.cs:62-137`). `InferenceResult<T>` carries a timestamp (`InferenceResult.cs:24-40`),
a `Caption` its `From` and `To`, and `FramePresentedInfo` the presentation time and the wall-clock
time it was shown (`IFramePresentedSource.cs:18`). Nothing says which run produced it.

`ISeekResettable` reaches exactly the three components the session registers at open
(`SubstrateSession.cs:736-743`): the two decoders and the decoding pipeline. It does not reach an
operator that a configurator wired in, a sink, or anything on the far side of an asynchronous
boundary, and ADR-0056 made discovery a non-goal. `Graph.BeforeEachRun` (`Graph.cs:100-105`) tells
an operator inside a graph that runs again, but has no caller in `src/`.

### So every stateful consumer guesses

| Consumer | How it detects a break | What it misses |
| -------- | ---------------------- | -------------- |
| Whisper window (`WindowClock.cs:68-70`, #638) | a buffer more than 50 ms from where the held audio ends | a jump under 50 ms |
| `CaptionTimeline` (`CaptionTimelineState.cs:69-72`, #640) | a presentation time below its clock | a forward jump, which needs the caller's `Reset()`; captions still in flight |
| `PresentedResults` (`PresentedResults.cs:83-88`) | a result earlier than the last bumps a private counter | a new item whose first timestamps are not earlier than the old item's pending results (#621) |
| `SyncJoinNode` (`SyncJoin.cs:486-496`) | a primary that steps back past its window | a smaller step back |
| PRESENT GAP tracker (`AvaloniaVideoSink.cs:59`, `:209`) | none | the pause before a new item reads as a stall (#624) |
| LiveCaptioning (`MainWindow.axaml.cs:225-229`, `:269`, `:319-326`) | its own count of graphs, and a presented time below the last | a loop, which keeps the graph; captions in flight (#641) |

#670 fixes the last row by adding a wrapper type and a run counter to the example.

One consumer does not guess. `ClockSelectVideoSink` is told: the session calls `Flush` and
`BeginRun` at every reposition (`ClockSelectVideoSink.cs:809-827`, `:903-931`), and it keys its
presentation lag on a run id so it never compares two timelines (`:655-683`). It is the only
stateful consumer here with no open issue of this kind.

Each rule is local, reasonable and reviewed. Together they are five answers to a question the
session has already answered, and each misses cases another catches. The last two batches of fixes
added two of them.

### Events cannot carry it

The transport raises events at these breaks, but not in order with the frames:

- After a seek, the first frame of the new position very likely presents before `SeekStateChanged`
  returns to `NotSeeking` (`PlaybackControllerCore.cs:668`, `:1367-1370`).
- After a loop, `SourceTransitioned(Loop)` and `LoopRestarted` are raised after the relaunch
  (`PlaylistSessionProtocol.cs:1128-1146`).
- After a different-source item, `SourceTransitioned` is raised after Play's outcome, with the
  gates already open (`PlaylistSessionProtocol.cs:1049-1057`).

ADR-0075 decision 5 states the rule: "It does not wait for a frame to be presented." A consumer
keyed on events sees some frames of the new timeline before it hears of it, and still has to sort
the items already in flight into before and after.

## Decision

### 1. A timeline is a value

`TimelineId` is a `readonly record struct` over a `long`, in `FrameFlow.Graph` beside `IFrame` and
`IAudioBuffer`. `TimelineId.None` (0) means unknown.

- **Identity, not order.** Ids come from one process-wide counter, so no two runs share one, but
  an id minted later is not a later timeline. An item prepared ahead mints its id at warm-up,
  before the ids the playing item mints at its later loops and seeks. Order comes from
  presentation (decision 5).
- **Promise.** Within one id, presentation times lie on one continuous media timeline. Across ids,
  nothing about presentation times is promised.
- **Scope.** Ids are opaque, process-local and not persisted.
- **Lineage.** Ids are compared only within one lineage: the items that reach one player's sinks,
  whichever of its runtimes made them. A run's video and audio carry the same id, and so does
  anything derived from them, such as an inference result or a caption. Items from independent
  sources, such as two players or a camera and a file, are never compared.

### 2. The session mints one per run, and the decoders stamp it

`SubstrateSession` allocates a new id each time it launches a run: the first play of an item, every
relaunch after `RepositionAsync`, and every new session. `MediaPass` allocates one for its run.

The decoders put the current id on every frame and buffer they create. The session installs a new
one on a fixed point of the reposition order: after the run's tasks have stopped
(`SubstrateSession.cs:1321-1332`), and after `ResetForSeek` has replaced each decoder's packet
queue, flushed its codec and dropped the pipeline's retained packet (`IVideoDecoder.cs:33-44`,
`SubstrateSession.cs:1368-1371`). The next run launches after that. No packet read before the break
is left to decode, and no codec state built from one is left to drain, so nothing from before the
break can come out under the new id. A new session has new decoders and no earlier work. A paused
seek launches no run until Play, so the first frame after it is produced by the new run and carries
the new id.

A prepared runtime (#674) mints its id when its run launches at warm-up. Its items wait behind its
closed gates until it is promoted (see Context), so no consumer downstream of the gates sees them
before the playing item's last item.

The run number (`SubstrateSession.cs:194`) and the pacer's run id stay as they are for now. Slice 4
may derive them from the id.

### 3. Frames and buffers carry it, and derived items copy it

- `IFrame.Timeline` and `IAudioBuffer.Timeline` are default interface members returning
  `TimelineId.None`, so external implementations keep compiling. Sample aspect ratio and rotation
  took the same route (`IVideoFrame.cs:58`, `:61`).
- `CpuVideoFrame`, `GpuVideoFrame` and `PcmAudioBuffer` store it. Each `Create` factory gains an
  overload that takes it (ADR-0080's fill pattern). The existing signatures stay and produce
  `None`, so a binary built against an earlier release keeps running. A trailing optional parameter
  would keep source compatibility but remove the old signature, and a binary that calls it would
  fail with `MissingMethodException`.
- A node that builds a new item from an input copies the input's id, as the converters copy sample
  aspect ratio and rotation today (`SwScaleVideoConverter.cs:78-87`). That covers the converters,
  GPU readback and upload, `CloneCpu`, `TensorToImage`, the resampler, `InferenceResult<T>` (from
  its frame) and `CaptionRef` (from the audio it was transcribed from).
- Under ADR-0080 a forwarded item is the same object and fan-out is `AddRef`, so every branch sees
  the same id with no further work.

### 4. Presentation reports it

`FramePresentedInfo` gains `Timeline`, the presented frame's id. This is how a consumer outside the
graph (an overlay, a caption display, `PresentedResults`) learns which timeline is on screen, in
order with the frames, without listening to transport events.

### 5. Stateful consumers take order from presentation

Two pure cores in `FrameFlow.Graph.Core` answer the question for the two kinds of consumer:

- **`TimelineFollower`, for a stream that keeps the player's order.** That is a consumer inside the
  player's graphs, at its sinks, or behind one first-in, first-out path fed from inside one graph at
  a time (see Context). There, an item of a timeline already left cannot arrive after the next
  timeline's first item, so the follower needs no history: an id other than the current one starts
  a **new** timeline, and the consumer resets, then takes the item.
- **`PresentedTimeline`, for everything else.** It is fed the presented frame's id (decision 4),
  and keeps the current id and the few ids it left most recently. An item is **current** when its
  id is on screen, **past** when its id has been left (drop it), and **upcoming** otherwise (hold
  it, within the consumer's existing bounds, until its id is presented). It serves derived items
  matched against what is shown, such as inference results and captions, which can arrive before
  their frame presents, and any consumer behind a path that can reorder items of different runs.

`PresentedTimeline`'s history bounds memory, not correctness. An item whose timeline has fallen out
of it reads as upcoming, so it is held until the consumer's bounds evict it, and it never shows,
because its timeline is never presented again. A consumer that cannot show that kind of
ordering guarantee uses `PresentedTimeline`, never `TimelineFollower`.

A follower tracks one lineage (decision 1). A consumer with two independent inputs keeps one
follower per input. An item or a follower on `None` is treated as current, so a consumer fed by
an untracked source keeps its present behaviour, including any presentation-time rule.

The consumers in the table above adopt them:

| Consumer | Follows | On a new timeline | On a past item |
| -------- | ------- | ----------------- | -------------- |
| Whisper window | its input stream, in order | drops the partial window | does not arise |
| `SyncJoinNode` | each input's stream, in order and separately | on the primary, clears the secondary window; on the secondary, releases what the window kept from its previous timeline | does not arise |
| PRESENT GAP tracker | the presented frames, in order | starts over (#624) | does not arise |
| `PresentedResults` | the presented timeline | clears results of the timeline it left (#621) | drops the result |
| `CaptionTimeline` | the presented timeline | starts empty | drops the caption (#641) |

A join's inputs need not come from the same player, so it never compares one input's id with
the other's. The Whisper window keeps its 50 ms rule and `SyncJoinNode` its backward-step rule for
`None` only. `CaptionTimeline` keeps `Reset()` for callers with no tracked source.

#### The PRESENT GAP tracker leaves a pause out

*Added 2026-12-23 (#680).*

A pause stops delivery on a timeline that goes on, so the first frame after it comes one pause late
with the same id as the frame before. Starting over on a new timeline does not cover that. The
tracker is told when the player's position clock stops and runs again, and leaves the time between
out of the wait. The threshold is unchanged.

| Case | Verdict | Why |
| ---- | ------- | --- |
| A pause, then Play | not a stall | the user asked for the wait |
| Two pauses with no frame between them | not a stall | each is left out |
| A pause during a stall | a stall, once the waits on either side of the pause add up to one | the pause did not cause them |
| A gap that began just before the pause | judged on what came before it, with what follows the resume | the same rule |
| A resume whose first frame is slow | a stall past the threshold, counted from the resume | the player is playing and owes a frame |
| Frames shown while the clock is stopped | never a stall | nothing is due |

- **The signal is the position clock, not the gates.** A runtime prepared ahead has its gates shut
  over the sink that another item is playing to, and frames can be shown while the clock is stopped.
  A player that runs out of frames does not stop the clock, so a real stall still warns.
- **The attached item runtime reports it**, after each change it makes to the position clock, through
  the internal `IPlaybackClockObserver` that `AvaloniaVideoSink` implements and `FanOutVideoSink`
  passes on. A sink nobody tells takes the clock to be running, as passes, cameras and graphs built
  by hand need, and releasing a player's claim puts the sink back to that.
- **What it does not reach.** A sink outside the library that wraps `AvaloniaVideoSink` does not pass
  the signal on, so a pause behind it still warns.

Three other signals were considered. The sink cannot see a clock, only frames. A view that follows the
transport hears of a state change on the UI thread, in no order with the frames, and a sink can be used
with no such view. Starting the tracker over at a resume would hide a stall that began before the
pause, and would judge a still paused partway through its dwell against the whole dwell.

### 6. `ISeekResettable` stays for what the session constructs

`ISeekResettable` remains the reset for components the session constructs and registers. The
timeline id serves everything else. This declines ADR-0073's open question about moving
`ISeekResettable` into `FrameFlow.Graph`, and the `ISessionResettable` entry in
`docs/DEFERRED_WORK.md`. A reset callback cannot reach a consumer past an asynchronous boundary, and
it cannot tell an item already in flight from one produced after it. An id on the item can.

### 7. Every event that starts a timeline names it

*Added 2026-10-16, answering open question 5 (#756).*

A timeline starts at a load, at every item change, at a loop and at a seek. A caller that waits for
an item's first frame, to hide a placeholder say, cannot use "the first frame of a new timeline":
under `RepeatMode.One` the item that is ending can loop just before a `ReplaceAsync`, and the loop's
first frame is on a new timeline too. So the event that starts the timeline names it, and the caller
waits for a presented frame that carries that one.

- **The transition names it.** `PlaylistTransition` gains `Timeline`, the timeline its `Item`
  presents under from the hand-off. That covers the first item of a load and every item change.
- **The loop names it.** `LoopRestarted` gains `Timeline`, the timeline the loop presents under.
  `PlaylistItemLooped.Loop` is the same instance, so both loop events carry it. Every loop either
  player raises comes from the playlist session, so this is one source.
- **Both are init-only properties**, as `FramePresentedInfo.Timeline` is (slice 1). Construction and
  deconstruction stay source and binary compatible, and equality now includes the timeline.
  `FramePresentedInfo` is unchanged: it is on the hot path and arrives off the UI thread, and the
  value id it already carries is cheaper than an item reference.
- **A run's id is given when the run takes its number, not when it starts.** A transition or a loop
  is often raised before its run starts: the first item is reported after its open, a paused advance
  after its warm-up or none, and a paused loop after a rewind that holds the item until Play. So
  `SubstrateSession` gives each run number its id when the number is first taken, at the open or
  once a seek or rewind has stopped the run it interrupts, and the run's start installs that id on
  the decoders. The install point, and so decision 2's guarantee, is unchanged. Ids are identity
  only (decision 1), so giving one early, or giving one to a run that never starts, costs nothing.
- **The id travels through the protocol, not the shell.** Each command outcome the playlist session
  feeds its protocol reports the runtime's timeline with its run number. The protocol keeps it on
  the item slot, and the transition and the loop report name the slot's timeline. The shell never
  reads the runtime's timeline when it raises an event, so no run that starts in between can be
  named by mistake.

A caller matches `FramePresentedInfo.Timeline` against the timeline the latest event for its item
named. Events are not ordered against presented frames (see Context), so the frame can present
before the event arrives. A caller that must not miss it keeps the timelines recently presented, as
`PresentedTimeline` does, and checks them when the event arrives.

A seek also starts a timeline, and no event names it yet. The protocol already receives the seek's
timeline on its outcome; #761 tracks reporting it.

This answers open question 5 as asked: the transport exposes the timeline on the transition. It
does not add a property for the current timeline. A property read races with the run in flight, and
the events give the value at the point the item changes. A consumer with no presented frames, such
as an audio-only caption display (#669), can follow the transitions and loops. Adopting that in
`CaptionTimeline` is not part of this decision.

### Staging

1. **Carry it.** `TimelineId`, the interface members, storage, minting, stamping, copying, and
   `FramePresentedInfo.Timeline`. Tests:
   - For each break (load, seek while playing, seek while paused, loop, same-source hand-off,
     different-source item, `ReplaceAsync`, clip start), the first video frame and the first audio
     buffer after it carry an id no earlier item carries, and the items between two breaks
     share one id.
   - A reposition while the decoders hold queued packets and codec delay: no item stamped with the
     new id has a presentation time from the old position.
   - An item prepared ahead (#674) and promoted after the playing item has looped: its items start
     a new timeline for every follower, although its id was minted first.
   - Pure tests for both followers. For `PresentedTimeline`: an item of a left timeline that arrives
     after the next timeline's first item is dropped, and one from a timeline that has fallen out of
     its history is held and never shown.
   - A conformance test over every in-repo producer of `IVideoFrame` and `IAudioBuffer`: a derived
     item has its input's id. Sample aspect ratio and rotation should be added to the same test.
2. **Follow it.** The two followers and the adopters in decision 5. Closes #621 and #624; moves
   the Whisper window and `CaptionTimeline` off presentation-time rules for tracked sources.
3. **Use it in the example.** LiveCaptioning drops its graph counter and its presentation-time
   checks, and keys captions on the presented timeline. Closes #641; #670 is closed as superseded.
4. **Optional.** Derive the session's run number and the pacer's run id from the timeline id.

## Implementation

| Slice | Change | Shipped in |
| ----- | ------ | ---------- |
| 1 | `TimelineId`; `IFrame.Timeline` and `IAudioBuffer.Timeline`; storage and `Create` overloads; minting per run; decoder stamping; copying in every derived-item producer; `InferenceResult<T>.Timeline`, `CaptionRef.Timeline` and `FramePresentedInfo.Timeline`; `TimelineFollower` and `PresentedTimeline` | #678 |
| 2 | The Whisper window follows its input; `CaptionTimeline` follows the presented timeline | #683 |
| 2 | `PresentedResults` follows the presented timeline (#621); `SyncJoinNode` follows each input | #686 |
| 2 | The PRESENT GAP tracker starts over on a new timeline (#624) | #681 |
| 3 | LiveCaptioning drops its graph counter and presented-time checks (#641); `CaptionTimeline` judges a caption that names a timeline at the first frame (#687) | #688 |
| 4 | Not done; optional | |
| Decision 7 | `PlaylistTransition.Timeline` and `LoopRestarted.Timeline`; a run's id given when it takes its number | #756 |

What differs from the decisions, slice by slice. None reverses one; the last item under results
and join amends decision 5's table.

**Slice 1.**

- `FramePresentedInfo.Timeline` is an init-only property, not a third positional member.
  Construction and deconstruction stay source and binary compatible, and equality now includes the
  timeline.
- `TimelineFollower`, `PresentedTimeline` and `TimelineRelation` are public in
  `FrameFlow.Graph.Core`, because the adopters live in other assemblies. Every other `*.Core` type
  in the repository is internal. `PresentedTimeline` remembers 16 left timelines by default.
- The id is minted and installed at every run launch (`SubstrateSession.LaunchSessionTasks`), not
  at a step inside `RepositionAsync`. Every launch follows the previous run's stop and the
  `ResetForSeek` pass, which is the order decision 2 requires. After a seek while paused, the Play
  that launches the next run installs the id.
- No pure core holds the mint rule. It has no inputs, since every launch mints, so it is one shell
  method with one call site, pinned by the integration tests.
- Copying reaches past the producers decision 3 lists: `PcmAudioTrim.Cut`, `DetectedVideoFrameRef`,
  `DetectedFaceFrameRef` and the Multicast example's color filter. `FfmpegAudioResampler.Flush`
  stamps the timeline of the last input that gave samples.
- `GpuVideoFrame`'s factories are internal, so they gained a trailing optional timeline parameter
  instead of overloads. The decoders' `Timeline` is internal.
- A caption carries the timeline of the buffer that started its Whisper window. The `Caption`
  record is unchanged, so open question 2 stays open.

**Slice 2, captions.**

- Held captions are bounded by count, not age, because times on two timelines cannot be compared.
  Each timeline keeps what could show once it presents: its latest batch, or its latest
  `maxStackedLines`. The captions of at most `PresentedTimeline.DefaultHistory` timelines wait at
  once, and the one heard from least recently goes first.
- Once a tracked timeline is on screen, `Add` holds every caption, and the next `GetActive` judges
  it against that frame's timeline. A held caption shows from the first presented frame of its
  timeline, stamped with that frame's PTS. Only `GetActive` changes the presented timeline.
- Captions on screen expire one by one on their own stamps, since one tracked timeline can step
  back.
- `Reset()` drops shown and held captions and the clock, and keeps the presented history.
- The Whisper window judges a buffer that names the first id after audio on `None` by the 50 ms
  rule, and then adopts the id. Within one tracked timeline it ignores time, so a gap is joined
  (#682).

**Slice 2, results and join.**

- `PresentedResults`: until a presented frame names a timeline, every result counts as one
  timeline for the timestamp rules, whatever id it carries, so a presenter that does not fill
  `FramePresentedInfo.Timeline` keeps today's behaviour.
- `PresentedResults`' decision logic moved into a pure core, `PresentedResultsState`, which absorbed
  the internal `PresentedMatch`. The public surface is unchanged.
- `SyncJoinKeys` gained optional `PrimaryTimeline` and `SecondaryTimeline` selectors, delegates as in
  ADR-0073. By default the join reads `IFrame.Timeline` or `IAudioBuffer.Timeline`. `CaptionRef`,
  the usual `Within` secondary, is not a frame, so it names its timeline through a selector.
- When a tracked primary starts a new timeline behind where the old window began, the window keeps
  ADR-0073's stale-from boundary.
- A secondary on a new timeline releases what the window kept from its previous timeline. The table
  in decision 5 named an action only for the primary; this applies the follower rule to the
  secondary's own follower, and the table now names it. The join does not pair the two inputs'
  breaks, so between them it matches by time. A secondary that leads its primary costs the old
  timeline's last primaries their matches. For one that lags, the old timeline's late secondaries
  stop matching the new timeline's primaries once its own break arrives. Selectors that return
  `TimelineId.None` restore the old rules.

**Slice 2, presenters.** None.

**Slice 3.**

- The fix for #687 ships with the example. The example's graph counter had hidden it: with the
  counter gone, an audio-only file opened first and a file with a picture opened after it showed
  the first file's captions on the second's first frame. A caption that names a timeline now waits
  for the first frame to judge it, as it does once a timeline is on screen.

What is left:

- Slice 4, deriving the session's run number and the pacer's run id from the id, is optional and
  not done.
- Open questions 1 to 4 below are still open. Decision 7 answered question 5. #684, a camera switch that shows the old camera's
  result, waits on question 1.
- #679: a resampler held across a timeline change, such as the one in LiveCaptioning's caption
  graph, puts its filter tail from before the break under the new id.
- #682 and #685 ask whether the time should still place samples, or start a new timeline in the
  join, within one tracked timeline. Either answer that keeps a time rule amends decision 5.
- #669 and #671, for the reasons [What it does not fix](#what-it-does-not-fix) gives.

## Consequences

### Positive

- One fact, decided once, by the code that causes the break.
- Exact where the rules guess: jumps under 50 ms, forward seeks, a new item whose timestamps do
  not go back, items in flight.
- It reaches consumers outside the graph and past asynchronous boundaries, because it travels with
  the data.
- It does not depend on the order of transport events.
- Presentation gives the order, so a consumer can drop stale items as well as reset on new ones,
  and an item prepared ahead needs no special case.
- Forwarding and fan-out need nothing (ADR-0080).

### Negative

- Every node that builds a new frame or buffer must copy the id. A missed copy turns it into
  `None` downstream, which consumers treat as continuous: today's behaviour, without a warning. The
  conformance test in slice 1 is the guard, and it has to grow with every new producer.
- Each `Create` factory has two overloads, one with the timeline and one without.
- External `IVideoFrame` and `IAudioBuffer` implementations report `None` until they store an id,
  and their consumers keep today's behaviour.
- Each frame and buffer carries eight more bytes.
- `TimelineFollower` is correct only on a stream that keeps the player's order. A consumer must
  know which kind of path it is on, and choose `PresentedTimeline` when it cannot show that order.
- `PresentedTimeline` holds an item from a timeline it no longer remembers until the consumer's
  bounds evict it. That item never shows, but it occupies space until then.
- Two mechanisms remain, `ISeekResettable` for the session's components and the id for everything
  else. Decision 6 says which is which.

### Neutral

- Presentation-time semantics do not change.
- Two players in one process interleave ids. A consumer follows one lineage and compares ids only
  for equality, so the interleaving does not matter.

### What it does not fix

- **#669.** An audio-only item presents no frames, so nothing tells an overlay keyed on
  presentation that the timeline changed. The audio buffers do carry the id, so a consumer that
  reads the audio side can act on it, but a display driven by presented frames cannot. That needs a
  presentation signal for audio-only playback, which is a separate question.
- **#671.** Audio that ends before its video is not a break in the timeline. The audio sink is the
  master clock, and nothing takes over timing when its stream ends. That is a clock-ownership
  question for its own record.

## Alternatives considered

### Keep the per-consumer rules

This is the status quo, and it is what the last two batches extended. Each rule is cheap, but each
misses cases, and every new stateful consumer has to invent another. The table under
[So every stateful consumer guesses](#so-every-stateful-consumer-guesses) is the cost so far.

### Extend `ISeekResettable` to operators and sinks

ADR-0073 left this open, and `docs/DEFERRED_WORK.md` lists an `ISessionResettable` with a
discontinuity kind. A callback has three problems here. It cannot reach a consumer the session does
not know about, such as a caption graph fed through a channel. It arrives at one instant, while
items from before the break may still be queued, so the consumer still cannot tell them apart.
And a loop re-runs the graph without re-running the configurator, so a callback would need
registration that ADR-0056 chose not to provide.

### An in-band discontinuity marker

A marker item in the stream would be exact and ordered. But graph items are the frames themselves
(ADR-0080), so a marker needs either a union item type on every edge or a sentinel frame. Every
operator would have to forward it, and a fan-out or a join would have to decide what a marker on
one branch means for the other. An id on each item gives the same ordering without a new kind of
item.

### Identity on events only

The [events draft](playlist-events-name-their-item.md) names the item on transport events, and
that stays useful. It cannot replace an id on the data, because events are not ordered against
frames ([Events cannot carry it](#events-cannot-carry-it)).

### Reuse the session's run number

`SubstrateSession` already numbers its runs. The number restarts with each new session, so it is
not unique across items, and it does not leave the session. Making it process-wide and putting it
on the items is this decision.

### Order ids by when they are minted

The draft did this, and it fails once an item is prepared ahead (#674). The prepared item mints its
id at warm-up, so after the playing item loops, the next timeline on screen has the older id, and a
drop-older rule discards it. Minting at promotion instead does not work: the prepared item's frames
are decoded, and stamped, before promotion, and a frame is immutable once published (ADR-0080).

### Call it an epoch

"Epoch" is the usual word, but ADR-0036 and ADR-0022 already use it for a cancellation scope.
"Timeline" also names what the id promises: one continuous run of presentation times.

## Open questions

1. **Live sources.** Should a camera capture mint one id per capture start, and a new one on a
   camera switch, or leave `None`? The proposal is one per start.
2. **Captions.** Does the id go on `CaptionRef` only, or on the public `Caption` record too? Adding
   a positional member to `Caption` breaks code that constructs it.
3. **The latest-wins slot.** Reading the code suggests a frame held in a sink's latest-wins slot
   before a seek can present after it. That has not been seen at run time. If it happens, slice 2
   should drop an older-timeline frame from the slot.
4. **A preview on a paused seek.** If any path presents the destination frame before Play, that
   frame must come from a run that minted the new id. The code read for this record found no such
   path. **Answered 2026-12-23 by [decision 1 of the frame-step
   record](../feature-specs/frame-step/adr.md):** the frame is decoded by a run of its own and carries
   that run's id.
5. **Audio-only display.** Should the transport also expose the current timeline id, for example
   on `PlaylistTransition`, so a consumer with no presented frames (#669) can follow it?
   **Answered 2026-10-16 by [decision 7](#7-every-event-that-starts-a-timeline-names-it):** the
   transition and the loop event name it; no current-timeline property.

## Revision history

- **2026-10-13, on acceptance.** #674 landed while the draft was in review: an item prepared ahead
  starts its run, and mints its id, while another item still plays. The draft's ordered ids would
  have made a prepared item look older than the loop it follows. Decision 1 now makes ids identity
  only. Decision 5 takes order from presentation, with a follower for in-order streams and one for
  derived items matched against what is shown. Context and decision 2 say why a prepared item's
  items still reach consumers in presentation order. Staging gains the test, and Alternatives the
  minted-order design. Review then found that order holds only inside the player's graphs, at its
  sinks and on a first-in, first-out path from them, not on a path that can reorder. So
  `TimelineFollower` is limited to in-order streams and keeps no history, and a consumer on any
  other path uses `PresentedTimeline`, whose bounded history can only make a forgotten past item
  wait unseen, never show.
- **2026-10-13, on implementation.** Status names the pull requests, and
  [Implementation](#implementation) lists what shipped, what differs and what is left. Decision 5's
  table gains the join's action on a secondary's new timeline: it releases what the window kept
  from the secondary's previous timeline. The table had named an action only for the primary,
  although each input has its own follower. Slice 2 implemented the secondary's action (#686), and
  #677 asked for the table to say so.
- **2026-10-16, decision 7.** Open question 5 is answered by a new decision: the playlist transition
  and the loop event name the timeline their item presents under (#756). To make that possible
  before a run starts, a run's id is now given when the run takes its number, and installed when it
  starts as before. Status, Implementation and the open question point at it. A seek's timeline is
  not yet reported (#761).
- **2026-12-23, decision 5.** The PRESENT GAP tracker leaves out the time the position clock stands
  still, because a pause does not start a timeline (#680). The other consumers are unchanged.

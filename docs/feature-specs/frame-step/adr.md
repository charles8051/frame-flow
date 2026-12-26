---
id: frame-step-adr
type: feature-adr
---

# Frame step: decisions

The decisions behind [the spec](spec.md). Append-only once accepted: a decision that changes is
superseded by a new one, not rewritten. A decision a second feature starts citing graduates to a
numbered ADR.

Terms used throughout:

- A **still run** is a run of a paused item that delivers frames one at a time, on request.
- A **request** is one paused seek, step or `SeekToFrameAsync`.
- A **landing** is the one answer a request gets.
- The **frame shown** is the last frame handed to the sink, or being handed to it.

## Decision 1: a paused item can have a still run

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-23) for a paused seek.
**Amends:** ADR-0076's item model and ADR-0084 decision 2, which both said a paused seek starts no run
until Play.

### Context

`ItemRuntimeProtocol.OnSeek` sets `Relaunch` from `PlaysOn`, which is false while paused. The
reposition commits, the clocks are seated and nothing decodes until Play.

### Decision

A paused seek on an attached item with video starts a still run once its reposition has committed. It
is an ordinary run, with its own number, timeline, pump, graph and lateness-recovery walk. It differs
in what the core lets through:

- **The video gate is open and the audio gate is shut.** The two gates, which move together today, are
  set apart for this case.
- **The clocks and the audio sink stay paused**, as a paused reposition leaves them today.
- **The pacer presents on request only** (decision 4).
- **The end of the stream is held.** When the pump and the graph end, the core records it, and raises
  it after Play.
- **The run does not mark the item as played.** `PlaysOn` reads that flag, and a later seek would start
  playback.
- **Lateness is not read.** `PresentationLag` is null in a still run, and the walk decides nothing. The
  walk's start has already put the decoder back to full decode.
- **The pool watchdog stays suspended.** A decoder that waits behind a full ring is waiting on purpose
  (ADR-0081 decision 5).

The still run is a value on `ItemRuntimeState`, and the core decides every entry to it and exit from
it. A detached runtime never has one, because it shares the sink with the item that is playing. An item
with no video holds on a paused seek, as today. So does one whose only video stream is an attached
picture, which the demuxer has to report on `VideoStreamInfo`.

### Consequences

- The invariant that a run starts only while playing is narrowed to playing runs.
- The frame of a paused seek carries the new run's timeline. This answers ADR-0084's open question 4.
- Play can resume over the run that is there (decision 8).

### Alternatives considered

- **Play, then pause at the first frame.** It starts the audio sink and the clocks, and stops them after
  a race with the pacer. A listener can hear it, and the state machine reports `Playing`.
- **Decode the frame on a second demuxer and decoder.** It leaves the runtime alone and costs a second
  open and a second decoder per item. It needs its own path to a sink that one player claims (ADR-0085).

## Decision 2: a still run keeps its audio until the audio blocks the picture

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-23).
**Amends:** ADR-0060, which has video packets dropped on a full queue whenever audio is consumed.

### Context

One pump feeds both decoders. Behind a shut audio gate the audio queue fills and the pump stops, after
about 2.7 s of 48 kHz AAC (media-clips, known limitations). Most paused seeks need one frame past the
target and never reach that. Sparse video, audio muxed far ahead, and a series of forward steps do.

### Decision

- **The audio is held at the gate.** The audio floor has already trimmed it to the target, so Play can
  start from it.
- **It is dropped when it blocks.** When the audio blocks the picture while a delivery is outstanding, the
  core has the audio gate release what reaches it, for the rest of the run. The run is marked as having no
  audio, and Play repositions (decision 8).
- **It blocks when the pump waits on the audio queue and the video decoder has no packet left.** *Amended
  2026-12-23.* The pump's wait alone was the signal at first. The pump reads far faster than the video
  decoder decodes, so on a file longer than a few seconds it has queued the 2.7 s of audio past the target
  while most of the packets that lead to the frame still wait for the video decoder. Nearly every paused
  seek then lost its audio, and the Play after it repositioned. The two waits begin on two threads in
  either order, so a pure state takes in both and answers once, whichever comes last (`HeldAudioBlock`).
- **Only held audio counts.** On a long walk the audio queue also fills while the audio before the target is
  being thrown away, and that wait ends by itself. So the state takes in a third thing, that the audio at
  the target has been decoded, and that too can come last.
- **In doubt it answers early.** Each wait counts until its own thread says that it has ended, so a wait
  that is just ending can count beside one that has just begun. An early answer costs the resume. A missed
  one would leave the landing waiting for good.
- **Every run says so, once.** *Amended 2026-12-23, for #885.* A warm-up decodes behind the same shut gates, so
  the same audio can keep its first frame from being read. The warm-up ends on this answer without the frame,
  and the first play goes on from its run, with all its audio.
- **A walk further back has its audio again.** It is a new run, and the gate holds its audio from the
  first of it.
- **A step lets its run's audio go at once.** *Amended 2026-12-23, with decision 9.* Play repositions after
  a step whatever became of the audio (decision 8). Held audio would also keep the graph from ending, and
  the pacer learns that its input is complete only from that end, so a forward step from the last frame
  would never be answered (decision 4).
- **The pump blocks on video for the whole still run.** `DropNewestWhenQueueFull` is off from before the
  run starts until playback resumes. A pump that no audio paces would otherwise drop video packets.

### Consequences

- The common paused seek keeps its audio, and Play after it is immediate.
- The audio decoder has to report that a send is waiting, and the video decoder that it waits for a packet.
  Those are new signals.
- **The video decoder's delay counts too.** The frame that settles the choice comes out of the decoder
  later than its packet goes in. A software decoder on n threads gives its first frame n - 1 packets late
  (#788), eight threads being the most it chooses by itself. The pump reads on for that many more video
  packets, and the audio beside them is held as well. At an ordinary frame rate that is a fraction of a
  second. On a file with a frame every 5 s it is the rest of the file, so such a seek drops its audio
  however close the target is to the next frame.

### Alternatives considered

- **Always drop the audio.** One rule in place of two. Every Play after a paused seek would cost a
  second walk.
- **Never drop it.** Simplest. A landing would never come on the files above.
- **`DiscardStream` on the audio stream.** A discarded stream stays discarded for the demux session.

## Decision 3: decoded frames select the frame, by an explicit bound

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-23) for a paused seek. The selection has all three bounds, and
only "covering" is used so far.
**Amends:** media-clips decision 9, for still runs.

### Context

A run's floor admits the first frame at or after its start. The frame that covers T starts before T
unless T is exactly a frame's time. Frame durations cannot decide it, because they are missing or wrong
in some files.

`BeginRun` arms that floor in three places: at the source, in the decoder as `PrerollFloor`, and in the
pacer. Any one of them would refuse the frame wanted here.

### Decision

**A still run arms no video floor. One pure fold at the source selects the frame.** It is given a bound:

| Bound | Selects | Used by |
|---|---|---|
| Covering T | The last frame at or before T. With none, the first frame past it | A paused seek |
| Before B | The last frame strictly before B | A backward step |
| After B | The first frame strictly after B | A forward step |

- **One candidate is held.** A frame that meets a "last" bound replaces it. The first frame past the
  bound, or the end of the input, settles it. The selected frame is released, then every later frame.
- **Frames are taken to arrive in time order**, which a decoder's output is and which the pacer's ring
  already relies on (`ClockSelectBuffer.Admit`, `Select`). The first frame past the bound can only settle
  the choice because of it. A frame with a time below one already seen does not replace the candidate. On
  a stream whose times go backwards the frame selected can therefore be the wrong one. Being sure would
  mean decoding to the end of the input.
- **The item's start is a lower limit** when the bound is at or past it. A frame before it is never the
  candidate, and "covering" then falls to the first frame at or after the start. This keeps media-clips
  decision 8. A seek to before the start has no such limit.
- **"None" is a result, not a frame.** When a "before" bound finds nothing, nothing is released.
- **"Nothing earlier" needs proof.** It holds when the walk started at the source's start, or decoded a
  frame below the item's start. Otherwise the walk may have started too late, as on a stream whose
  decoder withholds frames until a refresh completes. The core then aims further back, by a distance
  that doubles as in `KeyframeSearch.Back`, down to the source's start. "Covering" follows the same rule
  before it falls to a frame past T.
- **Aim, bound and clock are separate values.** Today one target drives the demuxer, the floor and the
  clocks. A second walk changes the aim alone.
- **The walk is not a command.** It is part of the still run's state, so it goes on after the command
  that asked for it has completed, and any newer command ends it.
- **Every frame is decoded.** The frame wanted can be a non-reference frame, and nothing in the packets
  says which, so `PrerollDiscard` is not armed.
- **A time that is not known is not zero.** The decoder gives a frame with no timestamp `TimeSpan.Zero`
  today. It reads FFmpeg's best-effort timestamp first, and tells the fold when there is still none. Such
  a frame is never selected and settles nothing.
- **A playing seek keeps its rule.** The settle, the audio trim and the clip bounds are written against
  at or after.

### Consequences

- A still seek decodes one frame past the target.
- Seeking to a time that a landing reported selects the same frame.
- The budget does not grow. While the source holds a candidate, the gate and the ring are empty
  (ADR-0081).
- A frame's time is cut to 1 µs and a packet's to 100 ns, so a keyframe can look later than its own
  frame, and the walk then starts one group of pictures early. The two conversions are made the same.

### Alternatives considered

- **Seek to an exact time from an index of packet times.** The demuxer already reads the packets of a
  group of pictures to find a keyframe, so an index is cheap on a local file. But a decoder drops leading
  pictures after a seek, and some packets are never shown. The decoder's output is what is shown, so it
  decides.
- **Skip non-reference frames until close to the target.** How close is safe depends on the frame
  interval, which a variable-rate file does not bound. A wrong guess shows the wrong frame silently.
- **Go straight to the source's start when a walk finds nothing.** An hour into a file it decodes an
  hour of video.

## Decision 4: the pacer presents one frame per numbered request

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-23).
**Amends:** the draft [video pacer as a pure core](../../adr/video-pacer-as-a-pure-core.md),
invariant 6, which has nothing presented while paused that the master has not reached.

### Context

The pacer selects a frame under its lock and awaits the sink outside it. A pause does not cancel that
call. A run number cannot tell the frame a step asked for from one that was already on its way, because
both belong to the same run.

### Decision

- **The core issues a number with each delivery it asks for.** The pacer presents one frame for it and
  reports the number with the frame's time, or that there is none, or that the sink failed. A present
  with no number, or an older one, answers nothing.
- **The choice is a pure function** of the request, the ring, whether a present is in flight, and whether
  the input is complete. A present in flight is waited for. Then the earliest frame in the ring is
  presented, whatever the clock says. A request for a forward step carries the time of the frame shown,
  and frames in the ring that are not later than it are released first. With nothing to present it waits,
  or answers "none" when the input is complete.
- **In a still run nothing is presented without a request.**
- The function is written in `FrameFlow.Playback.Core` and called from today's delivery loop. If the
  pure pacer lands, it becomes one of its inputs, and invariant 6 reads "nothing is presented that the
  master has not reached, except for a numbered request".

### Consequences

- A frame from an earlier run or request that was already in the sink's call (#528) can still be shown,
  and cannot replace the requested one. An item has one pacer for its lifetime, and a flush or a new run
  does not end its loop. The loop awaits each call to the sink before it makes the next, so the requested
  frame is always handed over after the older one. Between two items on one sink, the shared format
  announcer orders the calls.
- Play, a seek or a pause retires the number. A report that arrives later cannot move the clocks.

### Alternatives considered

- **Move the clock to the next frame and let the pacer run.** The clock would have to be told a time that
  only the ring knows.

## Decision 5: a seek sets `Position` to its target, and a step to its frame

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-23).

### Context

If `Position` became the time of the frame shown, a control that seeks to `Position` plus five seconds
would never leave a frame held for longer than that. `FrameFlowPlayerChrome`'s arrow keys do this. In a
file whose audio outlasts its video, playing after a paused seek into the audio's tail would start from
the last picture.

### Decision

- **A paused seek seats the clocks on the target when it commits, as today.** Its landing does not move
  them. The landing's result has the frame's own time.
- **A step seats the clocks on the frame it showed, when it lands.** Until then, and when it shows
  nothing, they stay.
- **A step counts from the frame shown, not from `Position`.** The core keeps that frame's time. Any
  reposition other than a step's own clears it, so a jump to another clip of the same source does not
  leave the old clip's frame as the base. With no base, a step is a paused seek to `Position`.

### Consequences

- After a paused seek, `Position` can be later than the frame shown, as it is during playback.

### Alternatives considered

- **`Position` is always the frame shown.** One value in place of two, with the failures above.

## Decision 6: each request has one landing, which the item runtime decides

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-23).

### Context

The playlist session handles one command at a time and awaits each. If a paused seek completed only when
its frame landed, a Play sent after it would wait for the whole walk.

### Decision

- **The command completes when its run has started.** `SeekingState` returns to `NotSeeking` then, as it
  does today for a paused seek.
- **`ItemRuntimeProtocol` owns the landing.** Its state holds at most one open request. It emits exactly
  one landing for each request it accepts: shown, none, superseded or failed. A stopped run, a rewind, a
  fault and a dispose each end the open one.
- **The layers above carry it.** `PlaylistSession` forwards the landing through `SessionCallbacks`, and
  the controller completes the caller's task. Before the runtime has accepted a request, the controller
  answers it, for example when a newer seek cancels it.
- **The answers are typed.** Reaching the last frame, and being replaced by a newer command, are normal
  outcomes and not errors. ADR-0069 rules out telling failures apart by their message.
- **While playing,** a seek's first present carries a number too, and answers the request.
- **`SeekToFrameAsync` is a new member.** `SeekAsync` keeps completing at acceptance, because callers
  await it and then play.
- **Only a drag in progress waits.** The seek bar sends those targets with `SeekToFrameAsync`, one at a
  time and the latest next. When the drag ends it cancels its wait and sends the last target with
  `SeekAsync`. A click and a key use `SeekAsync`.

As implemented:

- **A seek says whether its caller waits.** An ordinary playing seek opens no request and asks the pacer for
  nothing. Every paused seek opens one, as before.
- **The number is asked for before the gates open.** The run a playing seek starts is up by then, and nothing
  of it can have reached the pacer, so the next frame presented is its first.
- **"None" comes from one of three places.** An item with no moving video or no video sink has it as the seek
  ends. A run whose video ends with no frame has it then, though its audio may play on. A run whose frames
  are all taken by a configurator has it when the whole run ends.
- **A pause over a source that cannot seek answers "superseded"** when no frame has been shown. It starts no
  still run, and the frame waits behind the gate for as long as the pause lasts. A pause over a run that stops
  at the item's end answers the same when the position is there already.
- **The caller's number goes down with the seek and comes back with the landing,** so no layer matches the two
  by order or by position. A session answers every number it is given, also when it never carries the seek out.
  The controller answers what it gave to no session.
- **The wait is outside the command queue.** The seek's command completes as any seek's does. The landing does
  not go through the queue, and it completes the caller's task off the thread it arrives on.
- **A skip that ends the queue answers "superseded", and the item it keeps still shows its frame** when the skip
  came before it (decision 7). The playlist session gives that answer before it pauses the item.
- **A pause of a paused player no longer cancels a seek under way.** The controller cancels an active seek for a
  pause, so that the pause need not wait for it. It did so for a pause it then refused as well, and the frame
  never came.
- **The end of a drag does not wait for its cancelled wait to end.** The dispatcher sends the last target at
  once and ignores how the abandoned seek ends, so a transport that is slow to cancel holds nothing. The last
  target is sent also when its frame has landed: while playing, the position has moved on since.
- **The seek bar takes the press on its track and on its thumb from the slider's own parts,** which handle it.
  It did not see either before, so a drag could not be told from a click, and the refresh moved the thumb
  while the pointer held it.

### Consequences

- On a file with long keyframe intervals, a drag shows one frame per walk.
- A landing that never comes, from a configurator that holds its frame, cannot keep the final target from
  being sent or hold the thumb in place after the drag.

### Alternatives considered

- **Make `SeekAsync` complete at landing.** It changes when every existing caller goes on.
- **A `FrameShown` event.** A caller would have to match events to its own call, and a superseded call
  would have no answer.
- **`IFramePresentedSource`.** Optional on a sink, raised on any thread, and it cannot say that no frame
  is coming.

## Decision 7: a pause before the first frame shows that frame

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-23).
**Amended:** 2026-12-23, while it was built. The still run starts at the position clock where the audio
masters it. The decision as first written had it start at the run's start on every item.
**Amended:** 2026-12-25 by [the position waits for the audio clock](../../adr/position-waits-for-the-audio-clock.md).
Where the audio masters, the position clock no longer runs before the first sound, so a pause there finds the
run's start.
**Amends:** ADR-0076's item model and ADR-0084 decision 2, by a pause that starts a run, and decision 4,
which has a pause retire the number. A pause over a still run leaves the request open.

### Context

Pause shuts the gates. If a playing seek's walk has not reached its frame, the frame stops behind the
gate, the old picture stays, and a request waiting on it is never answered.

### Decision

When a pause finds a committed run that has shown no frame, on a source that can seek, the item gets a
still run. An open request moves to it. This covers a pause after a seek and a pause just after Play.

Where that run starts depends on what masters the item's clock:

- **The wallclock masters it: at the run's start.** The clock ran on through the walk to a frame nobody
  has seen, and the settle that corrects it had not come.
- **The audio masters it: at the position clock,** and never before the run's start. The clock moved
  because sound was heard. The frame shown is the one that covers the position.

An open request is answered `Shown` with the time of the frame shown, which in the second case can be later
than the frame at its target.

A seek that the pause cancels before its reposition has committed is superseded. The item keeps its old
position and its old picture, which agree.

As implemented:

- **The item is paused first, as by any pause.** The audio sink, the gates and the clocks stop, and then the
  item takes the steps of a paused seek. The position clock and whether a frame has been shown are read again
  once the audio sink has paused, since the item plays on until then. The position a caller reads after the
  pause is the one the clock had reached.
- **"Masters" is the condition the settle uses.** The runtime owns a wallclock only for an item whose clock
  the audio sink does not give. An item whose audio nobody consumes, or whose sink is not a clock source,
  takes the wallclock case.
- **"Shown" is the pacer's answer for this run.** It is true from before the call to the sink, so a frame on
  its way there counts.
- **A request moves only from a seek that has committed.** That includes one cut short between its commit and
  the start of its run: it stays open for the command that follows, which is the pause.
- **A pause after the frame leaves the answer to the pacer.** "After" is from the call to the sink, as above.
- **A second pause changes nothing** while the still run is under way or resting on its frame.
- **A run whose graph has ended is left as it is,** and so is one that stops at the item's end when the
  position is there already. The still run would have no end to stop at, and Play over it would leave the
  clip.
- **The pause completes when the still run has started.** A failure on the way there is reported as a
  recoverable error, the pause succeeds, and the next Play repositions.
- **"Can seek" is read from the opened container,** as decision 9 describes: its unseekable flag, and whether
  its byte stream can seek. It answers false for some segmented network streams that can seek, and a pause
  on those keeps the old picture.

### Consequences

- The walk under way is thrown away and started again.
- **`Position` returns to the run's start where the wallclock masters.** The part of the walk it goes back
  over had no picture. An item whose audio plays through a sink that is not a clock source is in this case
  too, so sound heard during its walk is heard again on Play.
- **`Position` stays where the audio masters,** and Play repeats no sound. The position clock is wall time
  from its last seat, and can lead the sound by the time the sink took to start. Play then leaves out that
  much.
- Where the video has a gap or has ended, a pause after a seek there shows the frame before the gap, or the
  last one, as a paused seek to that position does.
- The pause starts a new timeline, and no event names it, as with a paused seek (#761).
- The pause takes as long as a paused seek does to be accepted: the run's stop, the demuxer's seek and the
  start of a run. It does not wait for the frame.
- An item skipped at the end of the queue before its first frame shows that frame, since the skip pauses it.

### Alternatives considered

- **The run's start on every item,** as first written. In a file with a frame every 5 s, or with sound past
  its last frame, a seek can play for seconds and show nothing. A pause there would send `Position` back by
  all of it, and Play would repeat the sound.
- **Turn the run into a still run in place.** It saves the second walk. The run has selected by the
  playing rule, and its clock may have run on without the settle that corrects it.

## Decision 8: Play resumes a still run when it is complete, and repositions otherwise

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-23).
**Amends:** decision 4, which has Play retire the number. A Play that resumes finds none to retire.

### Decision

Play resumes over the still run when all of these hold:

- the item has played before; *(Dropped 2026-12-25, for #906. See below.)*
- its frame has landed;
- the run still has its audio, or the item has none;
- on an item with audio, no step has been taken in the run.

Resuming turns dropping back on for the video queue, opens the gates, resumes the audio and the clocks,
and raises an end of stream that was held.

In every other case Play supersedes an open request, repositions at the position clock and starts a
playing run. A play after a seek that was cut short already takes this route (#714).

As implemented:

- **The still run becomes a paused run as the Play is accepted,** before anything of the Play can fail.
  In one step the gates shut, dropping goes back on, the pacer goes back to the clock, and the state
  holds no still run. What is left is what a pause leaves, and the Play resumes it by the route a Play
  after a pause takes. A resume that fails or is cancelled, and a pause, seek or dispose that comes during
  it, meet a paused run and need no rules of their own.
- **"Landed" means shown.** A run whose request was answered with none, or with the sink's failure,
  has no frame on screen to go on from, and Play repositions.
- **The frame shown counts as presented.** Its end goes into the pacer's end-of-content test as the frame
  is taken, so a last frame has its time on screen before the run ends. The pacer's lateness and its
  underrun timer count from it once the run plays.
- **The condition on steps is the one on audio.** A step lets its run's audio go (decision 2), so the run
  no longer has it.
- **A step's run has to stop where a run from its frame would.** A step back into the clip from a frame
  past its end leaves a run that reads to the end of the source. Play repositions then, on an item without
  audio too.
- **The held end follows the gates.** A run that reached its end while it was still raises it as soon as
  the resume has opened them. A resume that fails leaves it held for the next Play.
- **The clocks need nothing.** The paused seek seated them on the target and left the audio sink
  activated and paused, as a paused seek always has. Resuming the sink starts its clock at the target,
  and the audio floor has cut what waits at the gate at the target.
- **The first Play of an item goes on too.** *Amended 2026-12-25, for #906.* Its clocks have never run and
  its audio sink is not active, so it does not resume. It takes the start-up a first Play has over the run
  of a warm-up, which also waits behind shut gates: the clock's origin is seated on the position, the audio
  sink is activated, the clocks start there, and then the gates open. It raises a held end of stream after
  that, as a resume does. A first Play that fails or is cancelled leaves the run behind its gates, and the
  next Play goes on over it.

### Consequences

- The usual paused seek then Play costs one walk, as it does today, and the walk happens at the seek.
- The frames after the one shown come at their own times and stay on its timeline.
- A Play sent as soon as the frame reaches the sink can arrive before the sink's call has returned. The
  frame has not landed then, and Play repositions.
- The first Play of an item takes a walk after a paused seek. Its start-up also seats and starts clocks
  that have never run, which resuming does not do. *No longer so since 2026-12-25 (#906). To the next frame
  it took about 240 ms on a 1080p file with a keyframe every 4 s and 520 ms on a 4K one, in main memory. It
  now takes about 30 ms on both, as a later Play does.*
- After a step on an item with audio, the sink holds sound from before the frame shown, so Play costs a
  walk and starts a timeline of its own.

### Alternatives considered

- **Always reposition.** One path. It decodes the walk twice for the common case.
- **Trim the held audio to the frame shown after a step.** Part of it is in the sink's own buffers. It can
  be added later without a change to the surface.

## Decision 9: a step is a still seek from the frame shown

**Date:** 2026-12-23
**Status:** Accepted. Implemented (2026-12-23).

### Decision

- **Backward** starts a still run with the bound "before" the frame shown. The demuxer is aimed one tick
  below that frame, so a keyframe being left is not where the walk starts.
- **Forward from a playing run** starts a still run with the bound "after" the frame shown.
- **Forward in a still run whose frame has landed** asks the pacer for one more frame, with no seek.
- **A step stays inside the clip.** Forward stops at the item's end and backward at its start. The run
  already stops reading at the end (media-clips decision 6). When the frame shown is outside the clip
  after a seek, only the source's own end or start stops a step that leads away from the clip.
- **A step needs a source that can seek**, and is refused before the run is stopped. A failed seek leaves
  the demuxer refusing reads, and the item could not play on. `IMediaSource.IsSeekable` is false for every
  URI that is not a file, so the test reads the opened container instead: its unseekable flag, and whether
  its byte stream can seek. *Amended 2026-12-23: `DemuxSession.CanSeek` exposes both, for decision 7.*
- **A step that finds nothing leaves the clocks and the frame shown as they were.** The still run ends,
  and the next step or Play starts from the same place.
- **From `Ended`** a backward step goes to `Paused` by the route a seek from `Ended` takes. That move
  comes before the walk, so it stands when there is no earlier frame.
- **A step moves to another time.** The bounds are strict, so frames that share the time shown are passed
  over in both directions. A step that told them apart would need a frame's place in the stream, which a
  walk from a keyframe does not give.
- **One frame per call.** A step sent before the last one has landed is answered `Busy`, and does nothing.

As implemented:

- **The frame shown is read once the run that showed it has ended** and the pacer is flushed. The sink can
  still be taking a frame as the step arrives, and that frame is the one on screen afterwards.
- **The clocks move only at the landing.** The step's reposition leaves them, so a step that is superseded,
  fails or finds nothing has nothing to put back. If it ends before its run has started, the item counts
  as stopped, and the next Play or step repositions.
- **A step with no frame to count from also takes `Position` to the frame it shows** (requirement 4).
- **"Not landed" covers every frame on its way,** also one that a pause asked for, and a command that has
  not finished. A warm-up that waits for the first decoded frame is not one: a step takes its place, as a
  seek does.
- **A refusal comes before `Busy`.**
- **A forward step goes on in the still run only when a run from the frame shown would end where that one
  does.** A seek past the clip's end can show a frame from inside the clip, over a run with no end.
- **A step that is refused is answered, and its command completes.** The controller can then tell it from a
  step whose seek failed, which leaves the source refusing reads and so fails the player, as a seek's
  failure does.
- **At `Ended` the controller settles a forward step, and a step the item cannot take, by itself.** It asks
  what keeps the item from being stepped before it leaves `Ended`, so a step that is refused leaves the
  player there. While paused the session decides, because a skip may be replacing the item.
- **A step the controller sends just before it learns that the queue has ended** is answered `Superseded`,
  as a seek is.
- **Leaving `Ended` starts no run.** Its warm-up has nothing to do for an item that has played, so the pacer
  still has the time of the last frame shown, and the step counts from that and not from `Position`.
- **`SeekingState` does not change for a step.** A newer seek cancels a step that is still being carried
  out, as it cancels a seek.

### Consequences

- The first forward step after playing decodes from a keyframe. The ones after it do not.
- Each backward step decodes from a keyframe. Stepping back through a group of pictures of n frames costs
  on the order of n² decodes.
- A cache (#56) would keep frames the walk already decodes. It has to declare how many it holds, because
  a fixed hardware pool is sized when the decoder opens (ADR-0081), or copy them.

### Alternatives considered

- **Turn the paused playing run into a still run for the first forward step.** The next frames are usually
  in the ring, so the step would be immediate. That run may have dropped packets on a full queue or
  skipped frames for lateness, and both leave gaps that a step would cross without a sign. It would have
  to record that it did neither. The spec's open question 2 asks whether it is worth it.
- **Seek to the position plus or minus one frame interval.** Wrong for a variable frame rate.
- **`StepAsync(int frames)`,** as #544 proposed. Forward by n is n hand-offs. Backward by n needs the times
  or the frames of the last n in the walk, and more walks when they cross a keyframe. No consumer has
  asked for it, and it can be added as an overload.
- **Let a step cross the clip's end.** The run would have to start with no end, and Play over it would
  play past the clip.

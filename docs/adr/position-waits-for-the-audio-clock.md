---
id: position-waits-for-the-audio-clock
type: adr
---

# ADR-XXXX: The position waits for the audio clock

## Status

**Accepted (2026-12-25).** Assign the number at merge.

Related:

- [ADR-0003](ADR-0003-audio-master-sync-policy.md): the audio masters the clock where an item has sound.
- [ADR-0028](ADR-0028-internal-layering-and-ownership-cleanup.md): the position clock, and who moves it.
- [ADR-0057](ADR-0057-pull-based-master-clock.md): a clock is read when it is needed, and its origin is not
  reseated from a frame's time.
- [frame-step ADR](../feature-specs/frame-step/adr.md), decisions 5 and 7: what a seek does to the position, and
  a pause before the first frame. This record amends decision 7.

## Context

A player has two clocks. The master clock paces the picture. It is the audio sink's where an item has sound, and
a wallclock otherwise. The position clock is wall time from its last seat, and it is what `Position`, the ticker
and the item's own protocol read.

Both start when a play is accepted. The audio clock then stands still until the first sound, and after a seek the
decoder may first have to walk from a keyframe. The position clock ran through that walk. Nothing corrected it: the
settle after a seek seats a wallclock only, since an audio clock's origin is already right. So `Position` stayed
ahead of the sound and the picture by the length of the walk, for the rest of the play and through a pause (#903).
In a 4K file with a keyframe every 4 s that was up to 0.45 s, or 14 frames.

## Decisions

### Decision 1: the position stands until the item is heard

When an item that the audio masters is set playing, its position stands where it was set playing from. That is so
for a first play, for a play over a pause, and for a seek or a loop that plays on. Two things end it:

- **The audio clock moves.** The position takes its reading.
- **A frame later than the position is shown while the audio clock has not moved.** The position takes that frame's
  time. The pacer shows such a frame only once it has given up on the clock, as it does where the sound has ended
  before the picture.

The frame at the position itself does not end it. It is shown before the first sound.

From then on the position is wall time, as before. It does not follow the audio clock, so an audio track that ends
does not stop it.

This applies where the audio sink's clock can be seated (`ISeekableClock`). Another sink's clock may read anything
until its first sound, and the position runs from the play there, as it did.

### Decision 2: the wait ends inside a read

The position clock asks how far the item has played each time it is read, and moves itself when the answer is that
it has begun. No task waits for the first sound. A read that comes late takes the reading at that moment, so it is
right too.

The controller wraps its position clock in one that can hold. It does so for a clock the application gave as well.
That clock runs on through the wait and is seated once it ends.

## Consequences

- `Position` agrees with the sound and the picture after a seek, a first play and a play over a pause.
- Until the first sound `Position` and `PositionTick` repeat the seek's target. `IsRunning` of the clock does not
  change, and neither does what a video sink is told of it.
- **A pause before the first sound finds the run's start.** Decision 7 of the frame-step record starts its still run
  at the position, which was past the target by the part of the walk that had gone by. The frame shown is now the
  one the seek asked for.
- **A pause and a play can move `Position` back.** They put it where the audio is, if it had got ahead.
- **A play over a pause past the end of the sound** holds the position until the pacer gives up on the audio clock
  and shows the next frame. The picture stands still for that time too.
- **An underrun is not corrected.** The audio clock stops for it and the position does not, until the next play over
  a pause or the next seek.
- **An item the wallclock masters is not changed.** Its position runs through the walk and is seated on the first
  frame by the settle.
- A read during the wait takes the audio sink's lock.

## Alternatives considered

- **Seat the position at the first sound, and let it run until then.** It needs no hold. `Position` would run ahead
  and jump back by the length of the walk at every seek, and a pause during the walk would still find a time that
  nobody had heard.
- **Follow the audio clock throughout.** It would correct an underrun too. A track that ends before the video would
  need a rule for when to stop following, and that rule would have to tell an end from a stall.
- **Start the position clock at the first sound.** The protocol reads from that clock whether the item is paused, and
  so does a video sink that judges how late its frames are. Both would take the walk for a pause.

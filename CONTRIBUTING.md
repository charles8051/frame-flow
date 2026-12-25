# Contributing to FrameFlow

**FrameFlow is not accepting contributions.** Pull requests will not be reviewed
or merged.

That is a decision about the project's capacity, not about any particular change.
Accepting contributions well means reviewing them, settling licensing, and then
supporting what was merged — and doing that badly is worse than not doing it at
all. This may change later. If it does, this file changes with it.

**The rest of this file is still worth reading.** It is how to build the
repository, run its tests, and find the reasoning behind its shape — useful
whether you are evaluating FrameFlow, reading the code, or working from a fork
under the licence.

**Bug reports are welcome** in the issue tracker, with no promise of a reply or a
fix. Anything with a security impact goes through [SECURITY.md](SECURITY.md)
instead — never a public issue.

## Licence

FrameFlow is under the [AGPL, version 3 only](LICENSE.md), with an
[additional permission](LICENSE-EXCEPTION.md). It is also offered under a commercial
licence, so code from anyone else could be merged only with a written grant that
allows both.

If you open a pull request anyway,
[GitHub's Terms of Service §D.6](https://docs.github.com/en/site-policy/github-terms/github-terms-of-service#6-contributions-under-repository-license)
licenses what **you** contribute to a public repository under the licence that
repository carries, and there is no separate CLA or DCO on top of it. That is a
default, not an invitation — the pull request still will not be merged.

§D.6 is also only as good as the rights you actually hold. It is your grant, so
it cannot convey what is not yours to give: it does not cover code your employer
owns, or third-party material under other terms. If you are working on an
employer's time or equipment, that is usually their decision rather than yours.
Do not submit either.

Every **C# source file** under `src/` opens with a two-line SPDX header, and a
fork should keep it:

```csharp
// Copyright <year> <copyright holder>
// SPDX-License-Identifier: AGPL-3.0-only
```

The SPDX line is fixed. The copyright line names whoever holds copyright in that
file — every existing file reads `// Copyright 2026 Charles Lee` because the
maintainer wrote them.

The header is a C# convention only. Project, props and targets files under `src/`
do not carry one, and neither do tests, examples or spikes.

The dependency rule: no GPL or AGPL code from another project. The AGPL would allow
some of it, but it could not be offered under the commercial licence. Periphery is the
exception, because it has the same licensor. The FFmpeg build is pinned to LGPL for exactly this reason, and the YOLO
weights are fetched at runtime rather than redistributed.
`THIRD-PARTY-NOTICES.md` records what ships.

## Prerequisites

- **.NET SDK 10.** Every project targets `net10.0`, and the solution is a `.slnx`,
  which needs SDK 9.0.200 or newer to parse at all. The dev-time scripts under
  `scripts/` are single-file C# apps run with `dotnet run scripts/<name>.cs`,
  which needs SDK 10. `global.json` pins 10.0.100 with
  `rollForward: latestFeature`, so any 10.0.x feature band works and an
  older SDK fails with a message naming the version it wanted. It also
  means a future major on its own is not enough: CI builds on `10.0.x`, so
  the pin holds local builds to the same major rather than letting them
  drift ahead of it. If you have moved on to a newer major, keep a .NET 10
  SDK installed alongside it.
- **FFmpeg shared libraries**, primed once per clone. They are gitignored:

  ```bash
  dotnet run scripts/fetch-ffmpeg.cs
  ```

  That writes `runtimes/{rid}/native/`, which `Directory.Build.targets` copies into
  every project's output. Nothing decoding-related works before you run it.

Everything restores from nuget.org, `FrameFlow.Native.Runtime` included. That
package carries the pinned FFmpeg 9 build for every supported RID, and
`nuget.config` maps its exact id to nuget.org. The rest of the `frameflow.*`
prefix stays off nuget.org deliberately: a prefix mapping would let a stranger
who registered an unpublished sibling id win the floating version range.
`nuget.config` has the details.

## Build and test

```bash
dotnet build ./FrameFlow.slnx --nologo
```

The integration suite needs generated media on disk:

```bash
dotnet run scripts/generate-test-corpus.cs
dotnet test ./FrameFlow.slnx --nologo
```

`scripts/run-tests.sh` is the faster path — it fans one `dotnet test` process out
per project, and supports `--build`, `-c Release|Debug`, `--project <regex>`,
`--filter <expr>`, `--blame`, `--check-corpus`, and `--show-skips`.

On-demand mutation testing over pure-core targets uses Stryker.NET (`dotnet-tools.json`):

```bash
dotnet tool restore
bash scripts/run-mutation.sh --target player-core
```

`tests/frameflow.runsettings` carries the timeouts and the `FRAMEFLOW_VISUAL_TESTS` gate.
The SDL tests open a real window and stay skipped unless you set it to `1`.

**A test that sleeps, delays, or reads the wall clock fails the build.** Every project under
`tests/` runs a banned-API analyzer over `Thread.Sleep`, the `Task.Delay` overloads that take no
`TimeProvider`, `DateTime.Now`/`UtcNow`, `Stopwatch`, `Environment.TickCount`, and timers constructed
without a `TimeProvider`:

```
error RS0030: The symbol 'Task.Delay(int, CancellationToken)' is banned in this project:
A delay in a test guesses how long something takes. Await a signal from the code under test,
or use Task.Delay(TimeSpan, TimeProvider, CancellationToken) with a FakeTimeProvider.
```

Inject a `TimeProvider` and pass `FakeTimeProvider`, which every test project already references.
When the code under test works on another task, wait on a signal from it rather than a duration.
[ADR-0072](docs/adr/ADR-0072-tests-do-not-depend-on-elapsed-time.md) has the reasoning and the two
places allowed to read the clock. A project that cannot comply yet sets
`FrameFlowBanWallClockInTests` to `false` in its `.csproj` with a comment saying why. A test file
whose subject *is* elapsed time carries `#pragma warning disable RS0030` at the top with its reason
instead, so the rest of its project stays under the ban. The list is meant to get shorter, so it is
not written down here; this is the current one:

```bash
grep -rlE "FrameFlowBanWallClockInTests>false|disable RS0030" tests --include=*.csproj --include=*.cs
```

Two corpus fixtures cannot be produced by the pinned FFmpeg build, because x264 and
x265 are disabled as GPL. `generate-test-corpus.cs` reports which and explains the
workaround.

The default corpus does not cover everything. A few regressions need a clip longer
than any 3 s fixture, and those tests report as **skipped** — with the command to
fix it — rather than quietly passing. To run them:

```bash
dotnet run scripts/generate-test-corpus.cs -- --include-benchmarks
```

Read the skip list at the end of a run before treating it as a full pass.

## Public API

Every public type and member under `src/` is written down in
`PublicAPI.Unshipped.txt` beside its project. Adding one without recording it
**fails the build**:

```
error RS0016: Symbol 'DriftProbe' is not part of the declared public API
```

Removing one that is still recorded fails it the other way, as `RS0017`.

The fix is not to type the entry out. Run the analyzer's own code fix:

```bash
dotnet format analyzers ./src/FrameFlow.Media/FrameFlow.Media.csproj --diagnostics RS0016
```

Then read the diff. That is the point of the whole arrangement — a new public
member becomes a two-line change, and a reviewer seeing only the code half
knows to ask why.

Pre-1.0, everything lives in `Unshipped` and `Shipped.txt` stays empty. An
entry in `Shipped` is a compatibility promise, and there is nothing to promise
until 1.0; that is also when `RS0026` and `RS0027` (optional parameters in
overloads) become worth turning on. `README.md` still governs: the surface
moves freely, and [docs/BREAKING-CHANGES.md](docs/BREAKING-CHANGES.md) is where
each move gets written up for consumers.

`FrameFlow.MotionClip` opts out via `FrameFlowTrackPublicApi`. It is
`PackAsTool`, so its contract is the command line rather than its types.

## Continuous integration

`Build and Test` (`.github/workflows/build.yml`) is **dispatch-only** (`workflow_dispatch`)
so full multi-OS test matrices run on demand in batches rather than on every pull request.
Each dispatch lets you toggle any subset of:

- **Windows x64, Release** (`WINDOWS_RUNNER`, self-hosted by default). Fetches the pinned FFmpeg
  for its RID, generates the test corpus, builds the solution, runs every test project, verifies
  corpus sentinel counts, runs `scripts/package-smoke.cs`, and runs the Avalonia 12 binary and
  source checks.
- **Linux x64, Release** (`LINUX_RUNNER`, self-hosted by default). Same Release coverage in the
  .NET SDK container.
- **Linux x64, Debug** (hosted `ubuntu-latest`). Builds the solution in Debug and runs the
  Decoding, Playback, Player, and Media tests, including the Debug-only use counters (ADR-0086).
- **macOS arm64, Release** (`macos-latest`). Tests the pinned FFmpeg artifact on Apple silicon
  without generating the corpus.

For day-to-day verification, run `scripts/run-tests.sh` locally (pass `-c Release --check-corpus`
and `-c Debug --project 'Decoding|Playback|Player|Media' --check-corpus` before cutting a release
tag). `docs.yml`, `fork-guard.yml`, and `peanut-gallery.yml` still run on pull requests, and
`publish.yml` tests `windows-x64` and `linux-arm64` before publishing a `v*.*.*` tag. Because
`publish.yml` does not run `linux-x64`, the corpus gate, or the Debug use-counter leg, dispatch
`build.yml` with `linux` and `debug` ticked before tagging a release.

## Style

`.editorconfig` is the whole of it: UTF-8, LF, four-space indent in C#, two in
XML/YAML, final newline, no trailing whitespace. There is no separate formatter to
install and no CI format check.

Beyond that, match the file you are editing. The codebase leans on explicit
subsystem boundaries, composition over inheritance, and simple runtime loops over
abstract pipelines.

## Commit convention

This is how the history here is kept, documented for anyone reading it or working
from a fork. Commit subjects follow Conventional Commits, scoped to the
subsystem:

```
fix(playback): discard the frames between the keyframe and the seek target
feat(decoding): report the video shed rate instead of only counting it
docs: explain the Crossbar citations once, rather than sweep 92 files
```

Work lands squash-merged, so the pull-request title becomes the commit subject,
and each one carries a single concern.

Bodies are written for someone who was not there: what changed, why this shape,
and how it is known to work. That is why the log is unusually long-form — it is
the closest thing to a design record for changes too small to earn an ADR.

## Architecture decisions

`docs/adr/` holds the numbered decision records and the drafts awaiting a
number, indexed in
[docs/adr/README.md](docs/adr/README.md). Read the relevant one before changing a
subsystem's shape — several explain why an obvious-looking simplification was
already tried and rejected.

Write a new ADR when you change a boundary, a threading or ownership rule, or a
dependency policy. Do not renumber or rewrite an existing record; supersede it and
say what replaced it. Ordinary bug fixes and features need no ADR.

### Decision ids and citations

[docket](https://github.com/charles8051/docket) checks the decision records. Each
ADR and feature-spec record starts with frontmatter naming its `id` (`adr-0068`,
`media-clips-adr`) and `type`, and a `## Decision <N>` or `### Decision <N>`
heading in it declares the decision `<id>/D<N>`. A new record gets the same
frontmatter: `type: adr` with the slug as its `id` while it is a draft, and the id
stays when the file is numbered.

Where code carries out a decision a reader might reverse, cite it on that line,
as `// [[adr-0068/D2]]` (or in an XML comment). Cite the decision, not the
document, and leave code that has no decision behind it uncited. Before changing
cited code, run `dotnet docket why <file>`; if the decision it cites is
superseded, change the code to the new decision before re-citing it.

```
dotnet tool restore
dotnet docket check                       # links, ids, citations, against the baseline
dotnet docket check --since origin/main   # also: no decision deleted or renumbered
```

The `docs` workflow runs the same check on every pull request. It fails only on
errors that `main` and `.docket-baseline.txt` do not already have. Settings are in
`.docket.json`.

Many ADRs cite **Crossbar**, a first-party predecessor substrate that is not
published. Those references cannot be followed;
[docs/adr/README.md](docs/adr/README.md#a-note-on-the-crossbar-citations) explains
why they are there.

## Reporting problems

Bug reports go to GitHub issues and are read, with no commitment to reply or to
fix. A report that names a version, gives a media file or corpus entry that
reproduces it, and says what you expected instead is worth far more than one that
does not.

Feature requests are unlikely to be actioned while contributions are closed.

For anything with a security impact, do not open an issue — see
[SECURITY.md](SECURITY.md).

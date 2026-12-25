# FrameFlow

Cross-platform FFmpeg media pipelines for .NET: decode, encode, play back,
capture from cameras, and run inference on frames. UI-agnostic core.

FrameFlow decodes and plays audio and video on Windows, Linux and macOS. The
playback core has no UI dependency: A/V sync, seeking, and buffering happen
behind interfaces, and presenters attach at the edges. Avalonia and SDL
presenters ship in the box, and you can write your own.

> **Pre-1.0.** Public surface and internal contracts change freely between
> releases. The bias is toward getting the shape right rather than staying
> compatible. Each change is listed with
> its fix in [docs/BREAKING-CHANGES.md](docs/BREAKING-CHANGES.md).

## Install

Packages are on nuget.org. You need the library plus the native FFmpeg
binaries, which ship as a separate runtime package:

```bash
dotnet add package FrameFlow.Player --prerelease
```

```bash
dotnet add package FrameFlow.Native.Runtime --prerelease
```

Requires .NET 10. Add a presenter and an audio backend for the platform you
target — `FrameFlow.Avalonia`, `FrameFlow.Sdl`, `FrameFlow.Audio.OpenAL`. The
full list is under [Packages](#packages).

## Quick start

```csharp
using FrameFlow.Audio.OpenAL;
using FrameFlow.Avalonia;
using FrameFlow.Media;
using FrameFlow.Player;

// The sink is yours: you construct it, you dispose it, and it can serve
// several players in sequence (ADR-0044).
await using var audio = new OpenAlAudioSink(loggerFactory.CreateLogger<OpenAlAudioSink>());

await using var player = await FrameFlowPlayer.Create()
    .WithMedia([first, second])
    .WithAudioSink(audio)       // also implements IClockSource, so it becomes the master clock
    .WithAvaloniaVideoView(view)
    .WithHardwareDecode(HardwareDecodeMode.Auto)
    .WithRepeatMode(RepeatMode.All)
    .BuildPlayerAsync();

var played = await player.PlayAsync();
if (!played.IsSuccess)
    Console.Error.WriteLine($"{played.Error.Category}: {played.Error.Message}");

await player.AddAsync(third);      // joins the loop
await player.EnqueueAsync(once);   // plays once, then leaves
await player.SkipToNextAsync();

await player.SeekAsync(TimeSpan.FromSeconds(30));
await player.PauseAsync();
```

Every player is a queue, so the transport above is there whether you named one
file or twenty. `WithMedia(path)` builds the same player over a queue of one, and
leaving `WithMedia` out builds it with the sinks warm and nothing loaded — the
first `PlayAsync` then starts whatever `AddAsync` has put in the queue by then.
The sinks are attached once and stay warm across every item, so nothing is
rebuilt at a boundary.

A video view keeps the sink it made for its whole life, so the player goes on
across a tab switch or a docking move. Avalonia never disposes a control, so when
the window closes, dispose a `FrameFlowVideoView` or `FrameFlowPlayerView` you put
in it, after the player built against it:

```csharp
await player.DisposeAsync(); // the player holds the view's sink until this completes
await view.DisposeAsync();   // disposes the sink the view made
```

`FrameFlowPass.Create(path)` is the other entry point. It runs one source through
once at decode speed, waiting on no presentation time, which is what an inference
or analysis run wants and not what a viewer wants. It has no transport and no
queue. See [ADR-0079](docs/adr/ADR-0079-the-pass-and-the-player.md).

`PlaybackController.Create(...)` sits below both entry points and returns the raw
`IPlaybackController` state machine. Use it only when that state machine is what
you are building around.

### Running a model on the video

```csharp
using FrameFlow.Inference;
using FrameFlow.Inference.Dml;
using FrameFlow.Yolo;

var factory = InferenceSessionFactoryBuilder.Create(
    ExecutionProvider.DirectML,
    new Dictionary<ExecutionProvider, Func<string, IInferenceSession>>
    {
        [ExecutionProvider.DirectML] = path => new DmlInferenceSession(path),
        [ExecutionProvider.Cpu] = path => new CpuInferenceSession(path),
    });
using var detector = await Yolov8Detector.CreateAsync(factory);

// Results arrive before their frame is on screen; this hands each on when it is.
using var onScreen = new PresentedResults<IReadOnlyList<Detection>>(videoSink);
onScreen.Presented += (_, result) => overlay.Show(result.Result);

await using var player = await FrameFlowPlayer.Create()
    .WithMedia(path)
    .WithVideoSink(videoSink)
    .ConfigureVideo(chain => chain.Infer("yolo", detector, onScreen.Post))
    .BuildPlayerAsync();
```

`Infer` runs the model on a branch that keeps only the newest frame while a run is in progress,
so a slow model drops frames instead of delaying the picture. `Yolov8Detector` and
`BlazeFaceDetector` are `IImageModel`s; another model implements the same interface. A model
that returns an image, such as an upscaler, can build its result frame with `TensorToImage.ToFrame`.
A run that throws fails the item the player is playing. For a branch the picture can do without,
such as an overlay, pass `onError: FailureResponse.Discard`: that frame's result is lost, and the
branch goes on to the next frame. Discards are not logged; the `frameflow.graph.discards` metric
counts them, tagged `node` with the branch's id.

DirectML runs a model with dynamic input dimensions much slower than the same model with its shape
fixed. `new DmlInferenceSession(path, new DmlInferenceSessionOptions { FreeDimensions = ... })` fixes
them by name when the model loads, such as `batch = 1` and `height = 518`. Its `OptimizationLevel`
defaults to ONNX Runtime's basic level; a higher level holds less GPU memory, which matters when
sessions share a GPU. `WinMLInferenceSessionOptions` sets the level for Windows ML, a named
provider's own options, and ONNX Runtime session config entries. With `ep.context_enable` and
`ep.context_file_path`, TensorRT-RTX writes its compiled engine to a model that later sessions open
instead of building again; `session.disable_cpu_ep_fallback` fails a load that would quietly run
on the CPU.

On an Intel GPU below Windows ML's Windows 11 24H2 floor, `OpenVinoInferenceSession` runs Intel's
OpenVINO build of ONNX Runtime, about twice as fast as DirectML on a Gen9 GPU. It is Windows x64
only. `OpenVinoInferenceSessionOptions` sets the device per model: `GPU` by default, or `CPU`,
which ran a small face model faster. The session caches compiled models under local app data, and
refuses a model OpenVINO can take only in part.

A model run directly through `IInferenceSession.Run` writes into outputs the caller allocates.
`session.RentOutputs<float>(pool, new Dictionary<string, int> { ["batch"] = 4 })` rents one per
output at the shape the model declares, sizing each dynamic dimension by its name, and one `Dispose`
returns them all. A model whose output shape depends on its input, such as a detector that filters
inside its graph, runs through `IAllocatingSession.RunAllocating`, which every ONNX Runtime session
implements: outputs in its dictionary are written in place, and ONNX Runtime allocates the rest at
the shape the run produced.

A frame in system memory is prepared on the CPU. To keep a D3D12VA frame on the GPU, create a
`HardwareDevice` for D3D12VA, build a `DmlInferenceSession.OnDevice` and a `D3D12ImageToTensor` on
its `TryGetD3D12Device`, and pass the stage to `Infer`: the frame is then written into the model's
input and bound in place. A pass or a player keeps hardware frames on the GPU when every node they
reach, the sink included, says it takes GPU frames and the path holds a bounded number of them;
otherwise it downloads them, and logs which it chose and why (#294). `WithHardwareFrames()`
insists, and refuses a path that cannot take them:

```csharp
using var device = HardwareDevice.Create(HardwareDecodeBackendKind.D3D12Va);
// ... the session and the stage on device.TryGetD3D12Device ...

await using var pass = await FrameFlowPass.Create(path)
    .WithHardwareDevice(device)
    .WithHardwareFrames()
    .WithVideoSink(sink)          // declares MaxHeldFrames and AcceptedDomains
    .ConfigureVideo(chain => chain.Infer("yolo", detector, results.Add, stage))
    .BuildAsync();
await pass.RunToCompletionAsync();
```

`CompositionInteropVideoView` shows D3D12VA frames: it converts them on the decoder's D3D12 device
and copies the result across to the D3D11 texture Avalonia's compositor imports (#429). Its sink takes
GPU frames, so a player given a D3D12VA `HardwareDevice` presents through it without being asked.
`WithVideoSurface(view, loggerFactory)` hands it, or any other `IVideoSurface`, to a player builder.

### Generic Host and DI

`services.AddFrameFlow()` registers the engine's *environment* pieces: the
OpenAL backend, the FFmpeg bootstrap as a hosted service, the Avalonia video
sink, and options. The playback session itself stays an explicitly created
runtime object — resolve the registered sinks and hand them to a builder rather
than resolving a player singleton:

```csharp
builder.Services
    .AddFrameFlow()
    .AddFrameFlowOpenAlAudio()   // registers IAudioSink (container-owned)
    .AddHostedBootstrap();       // FFmpeg bootstrap runs at host startup

// …then, inside an IHostedService, resolve IAudioSink and build:
await using var pass = await FrameFlowPass.Create(path)
    .WithAudioSink(resolvedAudioSink)
    .BuildAsync(ct);
```

### Errors

Transport commands return `Result` rather than throwing. A command the state
machine refuses — a play with nothing to play, a seek with nothing loaded —
is an expected outcome, and `Result.Error` carries an `ErrorCategory`:

```csharp
var seeked = await player.SeekAsync(TimeSpan.FromSeconds(30));
if (!seeked.IsSuccess && seeked.Error.Category == ErrorCategory.InvalidOperation)
    DisableTheSeekBar();
```

Construction is the exception to that: a null sink, a bad argument, a sink another player or pass
still holds, or a source that cannot be opened or decoded throws. A command issued once the
player's disposal has begun throws too, with `ObjectDisposedException`. A failure that arises mid-playback surfaces on
`IMediaTransport.ErrorOccurred`, and so does any failure that puts the player into `Error`. A
`PlayAsync` whose item cannot be loaded reports on both: its `Result` and `ErrorOccurred` carry
the same `PlaybackError` instance.

See [ADR-0069](docs/adr/ADR-0069-one-error-model-across-the-playback-stack.md).

## What works

- playlists: one player, one warm presenter, items added and reordered as it plays
- software decode and a hardware-decode path
- a zero-copy Windows presenter that hands GPU frames straight to a D3D
  composition-interop surface
- OpenAL audio output on all three platforms, doubling as the master clock
- Avalonia and SDL presenters
- camera capture and an H.264 to MP4 encoder
- optional CPU, DirectML, CUDA, Windows ML and OpenVINO inference: YOLO detection, Whisper captioning

11 runnable example apps under `examples/` exercise these against real files
and live camera and multicast sources.

## Packages

| Area | Packages |
|---|---|
| Substrate | `FrameFlow.Native` (FFmpeg resolution and bootstrap), `FrameFlow.Media` (shared contracts) |
| Pipeline | `FrameFlow.Graph` (processing graph and node pipeline) |
| Decode / encode | `FrameFlow.Decoding`, `FrameFlow.Encoding` |
| Playback | `FrameFlow.Playback` (A/V sync, queues, clocks), `FrameFlow.Player` (composition on top) |
| Camera / video | `FrameFlow.Camera`, `FrameFlow.Video` |
| Audio | `FrameFlow.Audio`, `FrameFlow.Audio.OpenAL` |
| Presenters | `FrameFlow.Avalonia`, `FrameFlow.Avalonia.Windows`, `FrameFlow.Sdl` |
| Inference | `FrameFlow.Inference.Abstractions`, `.Ort`, `.Cpu`, `.Cuda`, `.Dml`, `.WinML`, `.OpenVino` (Windows x64), `.D3D12`, `FrameFlow.Yolo`, `FrameFlow.Face`, `FrameFlow.Whisper` |

`FrameFlow.Native.Runtime` carries the FFmpeg binaries, a pinned LGPL FFmpeg 9
build for win-x64, win-arm64, linux-x64, linux-arm64 and osx-arm64. The
libraries do not reference it — add it yourself, or supply the natives another
way.

**On Linux, add `FrameFlow.Native.Runtime`.** `FrameFlow.Native`'s own package
carries win-x64 libraries only, and a distribution's FFmpeg is no substitute:
FrameFlow loads FFmpeg 9 by its versioned names (`libavcodec.so.63`,
`libavutil.so.61` and the rest), and distributions ship older majors — Ubuntu
24.04 has FFmpeg 6.1. The same holds on macOS and Windows Arm64. Without it the
app builds and starts, and the first decode fails with `Failed to load FFmpeg
library`, naming the versions it wanted. Nothing in your build warns you first:
the `FFNATIVE001` check in this repository's `Directory.Build.targets` fires only
at `dotnet publish`, and only for projects built inside this repository; it
does not ship in any package. To use an FFmpeg 9 build of your own instead, set
`FrameFlowNativeOptions.CustomFfmpegPath` to its directory.

`FrameFlow.Whisper` needs the OpenMP runtime on Linux (`libgomp1` on Debian and Ubuntu).
Slim container images often lack it, and Whisper.net then fails to load its native library.

An app references one of `FrameFlow.Inference.Cpu`, `.Dml`, `.Cuda`, `.WinML`
and `.OpenVino`. Each carries its own ONNX Runtime native library, and two in one
process conflict. All five run `CpuInferenceSession`; `.Cpu` is the one for an app
with no GPU provider, and the only one on macOS.

Any package here works on its own: the FFmpeg resolver installs itself on the
first native call (ADR-0070). Bootstrap explicitly — `AddHostedBootstrap()`, or
`new FrameFlowBootstrapper(options).Initialize()` — to choose which binaries
load or to read the hardware-decode capabilities, before the first decode call.

`FrameFlow.MotionClip` is a camera-tracked motion-clip capture tool. It is not
on nuget.org; take the self-contained binary from
[Releases](https://github.com/charles8051/frame-flow/releases).

## Building from source

FrameFlow needs FFmpeg shared libraries on disk. They are gitignored, so prime
them once per clone:

```bash
dotnet run scripts/fetch-ffmpeg.cs
```

That writes into `runtimes/{rid}/native/`, which `Directory.Build.targets`
copies into every project's output. Then:

```bash
dotnet build ./FrameFlow.slnx --nologo
```

The other scripts — CUDA provider, test corpus — are documented in
[scripts/README.md](scripts/README.md).

## Tests

27 test projects (plus 2 support projects) live under `tests/`. The integration suite needs the FFmpeg
runtimes and a generated corpus:

```bash
dotnet run scripts/generate-test-corpus.cs
```

```bash
dotnet test ./FrameFlow.slnx --nologo
```

`scripts/run-tests.sh` is faster — it fans one `dotnet test` process out per
project and supports `--build`, `-c Release|Debug`, `--project <regex>`,
`--filter <expr>`, `--blame`, `--check-corpus`, and `--show-skips`.
`scripts/run-mutation.sh` runs Stryker.NET on demand over pure-core targets.

A few tests open a real SDL window and are skipped unless
`FRAMEFLOW_VISUAL_TESTS=1`. Nothing sets it, CI included, so presenter and
windowing regressions need a deliberate run on a machine with a display:

```bash
FRAMEFLOW_VISUAL_TESTS=1 dotnet test ./tests/FrameFlow.Integration.Tests --nologo
```

## Documentation

- [docs/BREAKING-CHANGES.md](docs/BREAKING-CHANGES.md) — what moved in each release and what to write instead
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — the layering and the reasoning behind it
- [docs/adr/](docs/adr/) — architectural decision records, the authority on what was decided and why
- [CONTRIBUTING.md](CONTRIBUTING.md) — build prerequisites, test corpus, commit convention

The other directories under `docs/` are project history. `ROADMAP.md` and
`phases/` record how the project got here, `investigations/` holds dated bug
and perf write-ups, `explorations/` holds design surveys that precede a decision, and
`archive/` holds superseded material.

## Contributing

**Not accepting contributions.** Pull requests will not be reviewed or merged.

Bug reports are welcome in the issue tracker, with no promise of a reply.

Security problems go through
[the private advisory form](https://github.com/charles8051/frame-flow/security/advisories/new),
not the issue tracker — see [SECURITY.md](SECURITY.md).

## License

Copyright 2026 Charles Lee. Licensed under the [GNU Affero General Public License, version 3 only](LICENSE.md), with an
[additional permission](LICENSE-EXCEPTION.md) to combine it with a few proprietary and Ms-PL components.

To use FrameFlow in a product that can't meet the AGPL's terms, ask for a commercial license by opening a
[GitHub issue](https://github.com/charles8051/frame-flow/issues).

Packages released before this change keep the PolyForm Small Business 1.0.0 license they shipped with.

### Third-party components

FrameFlow's own license does not extend to the components it builds on. The
significant ones:

| Component | License | How it is distributed |
|---|---|---|
| FFmpeg (LGPL build) | LGPL-3.0-or-later | Native libraries, fetched at build time by `scripts/fetch-ffmpeg.cs`; **not** committed to this repository |
| OpenAL Soft (via `Silk.NET.OpenAL.Soft.Native`) | LGPL-2.1 | NuGet package dependency |
| ONNX Runtime, DirectML, CUDA/cuDNN | vendor terms | NuGet package dependencies; CUDA redistributables are not published with the package |
| YOLO / Ultralytics weights | AGPL-3.0 | **Not redistributed.** Models are fetched at runtime into a local cache; you are responsible for your own use of them |

The pinned FFmpeg build is a prebuilt LGPL archive from BtbN/FFmpeg-Builds, not
a build this repository configures. What makes it LGPL is that neither
`--enable-gpl` nor `--enable-nonfree` is present in its `ffmpeg -buildconf`.
See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for the full reasoning,
the pinned build identity, and where to obtain its corresponding source. It
ships inside every package.

Three packages pack FFmpeg's binaries — `FrameFlow.Native`,
`FrameFlow.Native.Runtime` and the `FrameFlow.MotionClip` tool — and all ship the operative licence texts
alongside: LGPL-3.0, the GPL-3.0 it incorporates by reference, Apache-2.0 for
the OpenCORE codecs inside `avcodec`, and LGPL-2.1 as the record of the
upstream grant. `FrameFlow.Audio.OpenAL` packs no natives but receives OpenAL Soft
at publish time, and ships the LGPL-2.1 text that governs it.

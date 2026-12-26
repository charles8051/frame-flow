# FrameFlow

Cross-platform **.NET 10** media playback, dataflow graph, and real-time inference engine built on FFmpeg 9.0.

- **Paced playback & unpaced passes** — `FrameFlowPlayer` provides queues, clips, seeking, frame-accurate stepping, and audio-mastered A/V sync; `FrameFlowPass` runs single-shot sources at decode speed for batch analysis.
- **Composable media graphs** — Ref-counted `FrameFlow.Graph` pipelines with additive `WithVideoBranch` / `WithAudioBranch` fan-out for inline transforms, YOLOv8 / BlazeFace detection, and Whisper speech transcription.
- **Hardware-accelerated end to end** — Hardware video decode, zero-copy D3D11/D3D12 Avalonia presentation on Windows, cross-platform Avalonia/SDL video and OpenAL audio, and ONNX Runtime inference across CPU, CUDA, DirectML, OpenVINO, and Windows ML.
- **Capture & encoding** — Live camera ingest (`FrameFlow.Camera`), H.264/MP4 output (`FrameFlow.Encoding`), and a motion-triggered pre-roll recorder CLI (`FrameFlow.MotionClip`).

## Quickstart

### Paced Playback with Live Inference

```csharp
using FrameFlow.Audio.OpenAL;
using FrameFlow.Avalonia;
using FrameFlow.Inference;
using FrameFlow.Player;

await using var audio = new OpenAlAudioSink();
await using var player = await FrameFlowPlayer.Create()
    .WithMedia("movie.mp4")
    .WithAvaloniaVideoView(videoView)
    .WithAudioSink(audio)
    .WithVideoBranch(chain => chain.Infer("yolo", detector, detections.Post))
    .BuildPlayerAsync();

await player.PlayAsync();
```

`FrameFlowPlayer` returns an `IMediaPlayer` (extending `IMediaTransport`) for `PlayAsync`, `PauseAsync`, `SeekAsync`, `SeekToFrameAsync`, `StepAsync`, playlist edits (`AddAsync`, `ReplaceAsync`, `JumpToAsync`), and observable state/diagnostics streams.

### Unpaced Decode-Speed Pass

```csharp
using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Player;

await using var pass = await FrameFlowPass.Create("clip.mp4")
    .WithRange(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30))
    .WithDecodeDiscard(DecodeDiscardLevel.KeyframesOnly)
    .WithVideoBranch(chain => chain
        .Branch(EdgeOptions.Buffered(4))
        .ToSink("keyframes", frame => SaveThumbnail(frame)))
    .BuildAsync();

await pass.RunToCompletionAsync(ct);
```

See [`examples/`](examples/) for runnable Avalonia, SDL, zero-copy D3D11/D3D12, multicast inference, live captioning, camera, and Generic Host samples.

## Packages

| Package | Purpose |
| --- | --- |
| `FrameFlow.Player` | Fluent `FrameFlowPlayer` (paced queue/transport) and `FrameFlowPass` (unpaced analysis) builders |
| `FrameFlow.Playback` | `PlaybackController`, A/V sync clocks, pacing, seeking, and paused-frame cache |
| `FrameFlow.Graph` | Ref-counted dataflow runtime (`Graph`, `GraphChain<T>`, `EdgeOptions`, fan-out/join, frame budgets) |
| `FrameFlow.Media` | Core media contracts (`IVideoFrame`, `PcmAudioBuffer`, `IMediaSource`, sinks), exact-bucket pools, diagnostics |
| `FrameFlow.Decoding` | FFmpeg demuxer, software/hardware video & audio decoders, and bounded packet pump |
| `FrameFlow.Encoding` | H.264 encoder and MP4 muxer (`Mp4VideoWriter`) |
| `FrameFlow.Native` | FFmpeg 9.0 library resolver, bootstrapper, hardware probe, and DI/host extensions |
| `FrameFlow.Video`, `FrameFlow.Audio` | `swscale` pixel-format/resize and `swresample` audio resampling graph operators |
| `FrameFlow.Audio.OpenAL` | Cross-platform OpenAL audio sink and master playback clock |
| `FrameFlow.Avalonia` | Avalonia `FrameFlowVideoView`, transport chrome controls, and builder extensions |
| `FrameFlow.Avalonia.Windows` | Zero-copy D3D11/D3D12 compositor interop video presenter for Windows |
| `FrameFlow.Sdl` | Cross-platform SDL2 video sink and window event loop |
| `FrameFlow.Camera` | Live camera capture bridge from `Periphery.Camera` into `FrameFlow.Graph` |
| `FrameFlow.Inference.Abstractions`, `FrameFlow.Inference.Ort` | Provider-agnostic model contracts (`IImageModel<T>`, `Infer`, `PresentedResults<T>`) and shared ONNX Runtime managed staging |
| `FrameFlow.Inference.{Cpu, Cuda, Dml, OpenVino, WinML}` | ONNX Runtime execution provider packages (reference **one** per app), plus `FrameFlow.Inference.D3D12` for GPU image-to-tensor shaders |
| `FrameFlow.Yolo`, `FrameFlow.Face`, `FrameFlow.Whisper` | YOLOv8 detection, BlazeFace detection, and Whisper.net streaming caption operators |
| `FrameFlow.MotionClip` | Global .NET CLI tool (`motionclip`) for motion-triggered pre-roll H.264/MP4 camera recording |

## Prerequisites, Building & Testing

- **.NET 10 SDK** (`global.json` pins `10.0.100` with `rollForward: latestFeature`).
- **FFmpeg 9.0 LGPL shared libraries** (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-arm64`), primed once per clone into gitignored `runtimes/{rid}/native/`:

```bash
# 1. Fetch pinned FFmpeg 9.0 shared libraries for the current platform (or -- --rid <rid> / -- --all)
dotnet run scripts/fetch-ffmpeg.cs

# 2. Build the solution
dotnet build ./FrameFlow.slnx --nologo

# 3. Generate the synthetic FFmpeg test corpus (add -- --include-benchmarks for long-clip fixtures)
dotnet run scripts/generate-test-corpus.cs

# 4. Run the test suite in parallel across test projects
#    Options: --build, -c Release|Debug, --project <regex>, --filter <expr>, --blame, --check-corpus, --show-skips
bash scripts/run-tests.sh

# 5. On-demand Stryker.NET mutation testing over pure-core targets
#    Targets: graph, media-core, decoding-core, playback-core, player-core, all
bash scripts/run-mutation.sh --target player-core
```

`scripts/run-tests.sh` applies `tests/frameflow.runsettings`; SDL window tests stay skipped unless `FRAMEFLOW_VISUAL_TESTS=1` is set.

## Architecture at a Glance

- **Functional core, imperative shell** — State machines, timeline tracking, sync logic, and buffer-sizing policies live as pure types under `*.Core` namespaces tested with deterministic `TimeProvider`s; FFmpeg interop, device handles, and threads stay at the shell.
- **Explicit refcounting & exact-bucket pooling** — Graph items implement `IRefCounted` (`AddRef`/`Dispose`) with statically computed `FrameBudget` bounds for hardware surface pools and `ExactBucketSizing` array pools that eliminate power-of-2 LOH waste on high-resolution frames.
- **Zero-copy GPU paths** — Under `HardwareDecodeMode.Auto`, decoded surfaces stay in GPU memory whenever downstream nodes and sinks declare GPU domain support, feeding Windows D3D11/D3D12 presentation and GPU inference without CPU readback.

## Documentation

- [Architecture Overview](docs/ARCHITECTURE.md)
- [Architecture Decision Records](docs/adr/)
- [Breaking Changes](docs/BREAKING-CHANGES.md)
- [Test Corpus](docs/CORPUS.md)
- [Contributing & Build Guide](CONTRIBUTING.md) *(contributions are currently closed; bug reports are welcome)*
- [Security Policy](SECURITY.md)

## License

FrameFlow is licensed under the **GNU Affero General Public License v3.0 only** ([LICENSE.md](LICENSE.md)) with an **Additional Permission under AGPLv3 Section 7** ([LICENSE-EXCEPTION.md](LICENSE-EXCEPTION.md)) allowing linking and combining with DirectML, Windows ML, NVIDIA CUDA Toolkit/cuDNN/TensorRT, RJCP.SerialPortStream, and Avalonia UI. Commercial licensing is also available; see [CONTRIBUTING.md](CONTRIBUTING.md) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

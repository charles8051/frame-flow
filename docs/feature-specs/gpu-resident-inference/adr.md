---
id: gpu-resident-inference-adr
type: feature-adr
---

# GPU-resident inference: decisions

The decisions behind [the spec](spec.md). Append-only: a decision that changes is superseded by a
new one, not rewritten. A decision a second feature starts citing graduates to a numbered ADR.

## Decision 1: a GPU-resident frame is preprocessed by a D3D12 compute shader

**Date:** 2026-09-27
**Status:** Accepted
**Issue:** #291

### Context

#291 asked where resize, normalize and layout run for an inference model. It was opened on the
claim that preprocessing was the largest stage, at 5.3 ms. That figure was a Debug build. In
Release the CPU preprocess is 0.7 ms since `ImageToTensor` vectorised it (#363), and the download
and NV12 conversion are the cost.

The question still needs an answer, for a different reason: a GPU-resident frame has no CPU pixels
to preprocess, and downloading them is the cost this feature removes.

The two spikes measured the answer on an RTX 3080 Ti:

- **#420, DirectML.** A compute shader reads the D3D12VA NV12 texture after a GPU wait on the
  frame's fence and writes the model input into a D3D12 buffer in 0.18 ms. DirectML binds the
  buffer as the tensor.
- **#421, TensorRT-RTX.** The same buffer, imported into CUDA, is TensorRT-RTX's input.

Both bindings give outputs identical to the CPU path's for identical input.

### Decision

- **One kernel on the device.** A GPU-resident frame is preprocessed by one D3D12 compute shader,
  the device side of `ImageToTensor`. It is configured by the same `ImageToTensorOptions`: crop,
  fit, sampling, normalization, layout and channel order. Its queue waits on the frame's fence
  (`TryGetD3D12Texture`, #424) before it reads.
- **One binding per provider.** The buffer it writes is handed to the execution provider per
  backend: DirectML reads it directly, and TensorRT-RTX reads it through a CUDA import. Everything
  before the binding is shared.
- **The CPU path is unchanged.** A CPU frame keeps the CPU `ImageToTensor`.

### Why D3D12, not a kernel per backend

HLSL compiles to vendor-neutral bytecode, which each vendor's D3D12 driver compiles for its own
hardware. So one kernel serves NVIDIA, AMD and Intel. A CUDA kernel serves NVIDIA only and would
need a second implementation for the others. The per-provider part is the binding, which is a few
calls, not a kernel.

### Rejected for now: folding preprocessing into the model

ORT would run the transform on the provider, with no kernel of ours. But each model would need
editing, the providers take tensors rather than textures, so the NV12 texture would still need
copying into a buffer, and it is untested. `ImageToTensorOptions` already describes the transform
once for every model.

### Consequences

- **Colour becomes an option.** The colour matrix and the chroma filter are `ImageToTensorOptions`
  choices on the device. The spike used BT.601 limited range and nearest chroma, and matched the
  swscale CPU path to p99 12.6/255, with the differences on colour edges. Frames that carry their
  colour metadata (#388) would supply the matrix.
- **Frame lifetime.** The frame stays alive until the GPU work that reads it completes.
- **Only Windows.** This path covers D3D12 hardware decode on Windows. Other platforms need their
  own device side, starting with a CUDA path on Linux, where there is no D3D12.
- **#298 decides which bindings are built.** It does not change the kernel.

## Decision 2: backend handles are `TryGet` accessors; the CUDA pointer waits for a CUDA decode path

**Date:** 2026-09-27
**Status:** Accepted
**Issue:** #289

### Context

#289 asked two things. Should `GpuVideoFrame` expose backend handles as per-backend
sub-interfaces or as `TryGet` methods? And it asked for the CUDA device pointer of an NVDEC frame,
to feed `CudaInferenceSession`'s device-pointer binding.

### Decision

- **`TryGet` methods, one per backend.** `TryGetD3D11Texture` and `TryGetD3D12Texture` (#424)
  set the shape. A caller can hold a frame without knowing its backend, and a `false` return covers
  the frame another backend decoded.
- **The NVDEC CUDA pointer is deferred.** TensorRT-RTX already gets CUDA memory from a D3D12VA
  frame by importing the preprocessed buffer (#421), with no NVDEC frame involved. The accessor
  matters once a path decodes with CUDA directly, which is the Linux path in decision 1's
  consequences.

### Consequences

#289 narrows to the CUDA pointer and drops in priority until a CUDA decode path is planned.

## Decision 3: the device-side stage is its own Windows-only package

**Date:** 2026-09-27
**Status:** Accepted
**Issue:** #425

### Context

Decision 1's shader needs Direct3D 12. `FrameFlow.Inference.Abstractions` has no native dependency
and every execution-provider package references it. The shader's output is bound by the DirectML
package and, through a CUDA import, by the Windows ML package (#423), so it belongs to neither.

### Decision

`FrameFlow.Inference.D3D12` holds `D3D12ImageToTensor`. It is `net10.0` with Vortice, and so
Windows-only at runtime, as `FrameFlow.Avalonia.Windows` is. It compiles its shader at runtime with
the in-box D3DCompiler, as that package does. It reads `ImageToTensorPlan` from
`FrameFlow.Inference.Abstractions` through `InternalsVisibleTo`, so both stages compute the same
plan and return the same `TensorTransform`.

### Consequences

- **The API takes native pointers.** A device and queue come in as `ID3D12Device*` and
  `ID3D12CommandQueue*`, and the tensor and completion fence go out the same way, matching
  `TryGetD3D12Texture`. A consumer is not tied to Vortice's version.
- **Its tensor buffer is on a shared heap.** A CUDA consumer can import it with no copy.
- **The stage holds device references.** With a TensorRT-RTX session loaded, it has to be
  disposed before the decoder's last frame is freed (#422).


## Decision 4: a device input is a `DeviceTensor`, bound by a session that implements `IDeviceInputSession`

**Date:** 2026-09-27
**Status:** Accepted
**Issue:** #427

### Context

`D3D12ImageToTensor` writes a model input into a D3D12 buffer. ADR-0049 §3 keeps
`IInferenceSession` host-memory only and puts device binding on each concrete session, as
`CudaInferenceSession.Run(IReadOnlyDictionary<string, OrtValue>, ...)` does. That shape makes a
consumer that routes frames, such as the operator #436 asks for, depend on each execution
provider's package and on ORT's types. The #420 spike showed the binding itself works: a DirectML
session built on the decoder's device takes the buffer through `CreateGPUAllocationFromD3DResource`.

### Decision

- `FrameFlow.Inference.Abstractions` gains `DeviceTensor`, a value naming the GPU API
  (`DeviceTensorKind`), the buffer, its device, its shape and element type, and a fence with the
  value it reaches once the buffer is written. The handles are native pointers, as in Decision 3.
- `IDeviceInputSession : IInferenceSession` adds `CanBind(in DeviceTensor)` and a `Run` that takes
  device inputs and writes host outputs. `IInferenceSession` stays host-only, as ADR-0049 §3 has it.
- `DmlInferenceSession.OnDevice(model, device, commandQueue)` builds the DirectML provider on the
  caller's device and queue through the C API's `OrtDmlApi`, which the managed binding lacks. It
  asks the loaded runtime for its own C API version and refuses one older than 1.24.
- The session's queue waits on each input's fence on the GPU before DirectML reads it, so the
  stage and the session need not share a queue.
- `D3D12ImageToTensor.DeviceTensor` describes the stage's last write.

### Consequences

- **A router needs no provider package.** It asks `CanBind` and falls back to the host path when
  the answer is no.
- **Other APIs extend the enum.** A CUDA pointer (#289), a Vulkan buffer or a Metal buffer is a new
  `DeviceTensorKind`, and Windows ML (#423) can implement the same interface.
- **Outputs stay on the host.** A run returns once they are written, so the buffer can be
  rewritten when `Run` returns.
- **The wait has no GPU-level test.** Telling a queue blocked on the fence from one that has not
  run yet needs a clock, which ADR-0072 keeps out of tests. The pure plan of which waits a run
  makes is tested, and a cross-queue run is checked end to end.

## Decision 5: Windows ML is its own execution-provider package, choosing by policy unless told

**Date:** 2026-09-27
**Status:** Accepted
**Issue:** #423

### Context

The 2026-09-09 investigation found Windows ML reaches vendor providers DirectML cannot, TensorRT-RTX
at about 1.9 times DirectML's speed on yolov8n, and that a session can inherit
`OrtInferenceSessionBase` unchanged. It left open how the session chooses a provider: Windows ML's
selection policy or an explicit device. Both reached the same steady-state speed.

### Decision

- `FrameFlow.Inference.WinML` holds `WinMLInferenceSession`, targeting
  `net10.0-windows10.0.18362.0` with `Microsoft.Windows.AI.MachineLearning`, self-contained. Like
  the DirectML and CUDA packages, it brings its own `onnxruntime.dll`, so an app picks one.
- The constructors choose by `WinMLDevicePolicy`, `PreferGpu` by default, which follows the
  providers Windows installs. `OnProvider(model, name, adapterLuid)` names one, and its adapter, for
  a predictable choice and for matching a decoder's device.
- `WinMLProviders.RegisterInstalledAsync` registers what is installed, once per process, and
  downloads nothing. `InstallAndRegisterAsync` installs system-wide and is separate, because it
  changes the machine and is not transactional. `CreateAsync` registers, then opens on the thread
  pool, since a TensorRT-RTX session builds its engine as it opens.
- The package loads its own runtime by path before any ONNX Runtime call. Windows carries an older
  `onnxruntime.dll` in System32, and an app built without a runtime identifier otherwise loads that
  one, which the managed runtime refuses by crashing the process.
- `ExecutionProvider.WindowsML` joins the enum so a session factory can register it.

### Consequences

- **Host input only, for now.** A device input needs TensorRT-RTX's CUDA import (#421); with the
  borrowed device (#445) the teardown hazard that blocked it is gone.
- **Below Windows 11 24H2 it adds nothing.** The vendor catalog needs build 26100; below that the
  package offers CPU and DirectML, which `FrameFlow.Inference.Dml` already does.
- **First-open cost is unmeasured under the compile API.** ORT's `OrtModelCompilationOptions` may
  amortise the engine build; that is still open.

## Decision 6: OpenVINO is its own execution-provider package, and refuses a partial graph

**Date:** 2026-09-29
**Status:** Accepted
**Issue:** #523

### Context

The 2026-09-29 investigation ran ONNX Runtime's standalone OpenVINO build, Intel's
`Intel.ML.OnnxRuntime.OpenVino`, through `OrtInferenceSessionBase` on a Gen9 Intel GPU below the
Windows ML floor: about twice DirectML's speed, the whole graph on OpenVINO. #523 left open whether
the session refuses a model OpenVINO can take only in part, where the provider ranks in the
factory's default fallback, and how an app picks the device per model.

### Decision

- `FrameFlow.Inference.OpenVino` holds `OpenVinoInferenceSession`, on Intel's package pinned at
  1.24.1 (ONNX Runtime 1.24.1, OpenVINO 2025.4.1), Windows x64 only. It brings its own
  `onnxruntime.dll`, so an app picks it or one of the other execution-provider packages.
- `OpenVinoInferenceSessionOptions` carries the investigation's defaults: the `GPU` device, a
  compiled-model cache under local app data, the GPU queue throttle at `LOW`, and OpenVINO's own
  precision hint, with `f32` the opt-out. The device is set per session, so per model.
- A model OpenVINO takes only in part fails to open (`session.disable_cpu_ep_fallback`), unless
  `AllowCpuFallback` is set. A split model copies tensors between OpenVINO and ONNX Runtime's CPU
  provider at every boundary, and nothing reports the split. Refused at open, the failure is one
  the factory handles per model: that model opens on the next provider, and the next model tries
  OpenVINO first (#497). `DmlInferenceSession` allows fallback; this session does not follow it.
- The mapping from options to the provider's options, `load_config` included, is a pure function
  in `FrameFlow.Inference.OpenVino.Core`. The provider reads a device's properties by its name
  without an index, so `GPU.1` takes the `GPU` entry.
- `ExecutionProvider.OpenVino` ranks after CUDA and before Windows ML and DirectML in the default
  fallback. It serves one vendor's hardware, as CUDA does; Windows ML chooses among vendors and
  reaches OpenVINO only from 24H2; and it ran about twice as fast as DirectML.
- ONNX Runtime reports a device OpenVINO does not have as "Failed to load provider", which the
  factory now reads as the provider being unavailable, as it reads a missing library.

### Consequences

- **The meta devices are not accepted.** `AUTO`, `HETERO` and `MULTI` would need the throttle and
  the other properties spread across the devices they name.
- **One GPU among several is chosen by OpenVINO's index**, `GPU.1`, not by adapter LUID, which the
  provider can also take.
- **A consumer gets Intel's natives less TBB's debug DLLs and `onnxruntime.lib`**, which the
  package's build target drops from the output and deps.json. OpenVINO's frontends for other model
  formats (PyTorch, TensorFlow, Paddle), about 9 MB, stay: whether OpenVINO needs them when ONNX
  Runtime hands it a graph was not checked.

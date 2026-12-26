// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Inference.Dml.Tests;
using FrameFlow.Tests.Shared;

namespace FrameFlow.Inference.Cpu.Tests;

public sealed class CpuInferenceProviderContractTests : InferenceProviderContractTests
{
    protected override bool SupportsAllocatingOutputs => true;

    protected override IInferenceSession CreateNegateSession() =>
        new CpuInferenceSession(OnnxModel.Negate(ModelShape));
}

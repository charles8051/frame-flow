// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Inference.Dml.Tests;
using FrameFlow.Tests.Shared;

namespace FrameFlow.Inference.Cuda.Tests;

public sealed class CudaInferenceProviderContractTests : InferenceProviderContractTests
{
    protected override bool SupportsAllocatingOutputs => true;

    protected override IInferenceSession CreateNegateSession() =>
        new CudaInferenceSession(OnnxModel.Negate(ModelShape));

    [RequiresCudaFact]
    public override void Metadata_DeclaresInputAndOutputNamesAndShapes() =>
        base.Metadata_DeclaresInputAndOutputNamesAndShapes();

    [RequiresCudaFact]
    public override void Run_ComputesExpectedNegateOutput_AndPreservesCallerOwnedTensors() =>
        base.Run_ComputesExpectedNegateOutput_AndPreservesCallerOwnedTensors();

    [RequiresCudaFact]
    public override void Run_SingleTensorConvenienceOverload_MatchesDictionaryRun() =>
        base.Run_SingleTensorConvenienceOverload_MatchesDictionaryRun();

    [RequiresCudaFact]
    public override void Run_WithUnknownInputOrOutputName_ThrowsArgumentException() =>
        base.Run_WithUnknownInputOrOutputName_ThrowsArgumentException();

    [RequiresCudaFact]
    public override void Dispose_IsIdempotent_AndSubsequentRunThrowsObjectDisposedException() =>
        base.Dispose_IsIdempotent_AndSubsequentRunThrowsObjectDisposedException();

    [RequiresCudaFact]
    public override void RunAllocating_ReturnsOwnedOutputs_WhenSupported() =>
        base.RunAllocating_ReturnsOwnedOutputs_WhenSupported();

    [RequiresCudaFact]
    public override void Factory_CachesActiveProvider_AndClassifiesOutOfMemoryWithoutFallback() =>
        base.Factory_CachesActiveProvider_AndClassifiesOutOfMemoryWithoutFallback();
}

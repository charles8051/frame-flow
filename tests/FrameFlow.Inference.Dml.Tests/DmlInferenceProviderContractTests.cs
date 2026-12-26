// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Tests.Shared;

namespace FrameFlow.Inference.Dml.Tests;

public sealed class DmlInferenceProviderContractTests : InferenceProviderContractTests
{
    protected override bool SupportsAllocatingOutputs => true;

    protected override IInferenceSession CreateNegateSession() =>
        new DmlInferenceSession(OnnxModel.Negate(ModelShape));

    [RequiresDirectMLFact]
    public override void Metadata_DeclaresInputAndOutputNamesAndShapes() =>
        base.Metadata_DeclaresInputAndOutputNamesAndShapes();

    [RequiresDirectMLFact]
    public override void Run_ComputesExpectedNegateOutput_AndPreservesCallerOwnedTensors() =>
        base.Run_ComputesExpectedNegateOutput_AndPreservesCallerOwnedTensors();

    [RequiresDirectMLFact]
    public override void Run_SingleTensorConvenienceOverload_MatchesDictionaryRun() =>
        base.Run_SingleTensorConvenienceOverload_MatchesDictionaryRun();

    [RequiresDirectMLFact]
    public override void Run_WithUnknownInputOrOutputName_ThrowsArgumentException() =>
        base.Run_WithUnknownInputOrOutputName_ThrowsArgumentException();

    [RequiresDirectMLFact]
    public override void Dispose_IsIdempotent_AndSubsequentRunThrowsObjectDisposedException() =>
        base.Dispose_IsIdempotent_AndSubsequentRunThrowsObjectDisposedException();

    [RequiresDirectMLFact]
    public override void RunAllocating_ReturnsOwnedOutputs_WhenSupported() =>
        base.RunAllocating_ReturnsOwnedOutputs_WhenSupported();

    [RequiresDirectMLFact]
    public override void Factory_CachesActiveProvider_AndClassifiesOutOfMemoryWithoutFallback() =>
        base.Factory_CachesActiveProvider_AndClassifiesOutOfMemoryWithoutFallback();
}

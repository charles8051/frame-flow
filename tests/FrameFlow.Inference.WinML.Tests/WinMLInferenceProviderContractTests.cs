// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Inference.Dml.Tests;
using FrameFlow.Tests.Shared;

namespace FrameFlow.Inference.WinML.Tests;

public sealed class WinMLInferenceProviderContractTests : InferenceProviderContractTests
{
    protected override bool SupportsAllocatingOutputs => true;

    protected override IInferenceSession CreateNegateSession() =>
        new WinMLInferenceSession(OnnxModel.Negate(ModelShape), WinMLDevicePolicy.PreferCpu);

    [WindowsFact]
    public override void Metadata_DeclaresInputAndOutputNamesAndShapes() =>
        base.Metadata_DeclaresInputAndOutputNamesAndShapes();

    [WindowsFact]
    public override void Run_ComputesExpectedNegateOutput_AndPreservesCallerOwnedTensors() =>
        base.Run_ComputesExpectedNegateOutput_AndPreservesCallerOwnedTensors();

    [WindowsFact]
    public override void Run_SingleTensorConvenienceOverload_MatchesDictionaryRun() =>
        base.Run_SingleTensorConvenienceOverload_MatchesDictionaryRun();

    [WindowsFact]
    public override void Run_WithUnknownInputOrOutputName_ThrowsArgumentException() =>
        base.Run_WithUnknownInputOrOutputName_ThrowsArgumentException();

    [WindowsFact]
    public override void Dispose_IsIdempotent_AndSubsequentRunThrowsObjectDisposedException() =>
        base.Dispose_IsIdempotent_AndSubsequentRunThrowsObjectDisposedException();

    [WindowsFact]
    public override void RunAllocating_ReturnsOwnedOutputs_WhenSupported() =>
        base.RunAllocating_ReturnsOwnedOutputs_WhenSupported();

    [WindowsFact]
    public override void Factory_CachesActiveProvider_AndClassifiesOutOfMemoryWithoutFallback() =>
        base.Factory_CachesActiveProvider_AndClassifiesOutOfMemoryWithoutFallback();
}

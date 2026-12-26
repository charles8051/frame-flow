// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Inference.Dml.Tests;
using FrameFlow.Tests.Shared;

namespace FrameFlow.Inference.OpenVino.Tests;

public sealed class OpenVinoInferenceProviderContractTests : InferenceProviderContractTests
{
    private static readonly OpenVinoInferenceSessionOptions Cpu = new() { Device = "CPU", CacheDirectory = null };

    protected override bool SupportsAllocatingOutputs => true;

    protected override IInferenceSession CreateNegateSession() =>
        new OpenVinoInferenceSession(OnnxModel.Negate(ModelShape), Cpu);

    [WindowsX64Fact]
    public override void Metadata_DeclaresInputAndOutputNamesAndShapes() =>
        base.Metadata_DeclaresInputAndOutputNamesAndShapes();

    [WindowsX64Fact]
    public override void Run_ComputesExpectedNegateOutput_AndPreservesCallerOwnedTensors() =>
        base.Run_ComputesExpectedNegateOutput_AndPreservesCallerOwnedTensors();

    [WindowsX64Fact]
    public override void Run_SingleTensorConvenienceOverload_MatchesDictionaryRun() =>
        base.Run_SingleTensorConvenienceOverload_MatchesDictionaryRun();

    [WindowsX64Fact]
    public override void Run_WithUnknownInputOrOutputName_ThrowsArgumentException() =>
        base.Run_WithUnknownInputOrOutputName_ThrowsArgumentException();

    [WindowsX64Fact]
    public override void Dispose_IsIdempotent_AndSubsequentRunThrowsObjectDisposedException() =>
        base.Dispose_IsIdempotent_AndSubsequentRunThrowsObjectDisposedException();

    [WindowsX64Fact]
    public override void RunAllocating_ReturnsOwnedOutputs_WhenSupported() =>
        base.RunAllocating_ReturnsOwnedOutputs_WhenSupported();

    [WindowsX64Fact]
    public override void Factory_CachesActiveProvider_AndClassifiesOutOfMemoryWithoutFallback() =>
        base.Factory_CachesActiveProvider_AndClassifiesOutOfMemoryWithoutFallback();
}

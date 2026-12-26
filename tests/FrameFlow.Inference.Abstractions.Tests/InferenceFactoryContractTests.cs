// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph;
using FrameFlow.Tests.Shared;

namespace FrameFlow.Inference.Abstractions.Tests;

public sealed class InferenceFactoryContractTests : InferenceProviderContractTests
{
    protected override IInferenceSession CreateNegateSession() => new ContractNegateFakeSession(ModelShape);

    private sealed class ContractNegateFakeSession(long[] shape) : IInferenceSession
    {
        private bool _disposed;

        public IReadOnlyList<string> InputNames { get; } = ["x"];
        public IReadOnlyList<string> OutputNames { get; } = ["y"];
        public IReadOnlyList<IReadOnlyList<long>> InputShapes { get; } = [shape];
        public IReadOnlyList<IReadOnlyList<long>> OutputShapes { get; } = [shape];

        public void Run(
            IReadOnlyDictionary<string, ICpuTensor> inputs,
            IReadOnlyDictionary<string, ICpuTensor> outputs
        )
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!inputs.TryGetValue("x", out var input))
                throw new ArgumentException("Missing input 'x'.", nameof(inputs));
            if (!outputs.TryGetValue("y", out var output))
                throw new ArgumentException("Missing output 'y'.", nameof(outputs));

            var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(input.Bytes.Span);
            var dst = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(
                System.Runtime.InteropServices.MemoryMarshal.AsMemory(output.Bytes).Span
            );
            for (int i = 0; i < src.Length; i++)
                dst[i] = -src[i];
        }

        public void Dispose() => _disposed = true;
    }
}

// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Decoding.Core;
using FrameFlow.Decoding.Internal;
using Xunit;

namespace FrameFlow.Decoding.Tests;

/// <summary>Deterministic allocation-budget assertions for FrameFlow.Decoding hot paths.</summary>
public sealed class AllocationBudgetTests
{
    [Fact]
    public void ChromaSplit_Nv12Row_AllocatesZeroBytes()
    {
        const int Samples = 960;
        var uv = new byte[Samples * 2];
        var u = new byte[Samples];
        var v = new byte[Samples];
        for (int i = 0; i < uv.Length; i++)
            uv[i] = (byte)(i & 0xFF);

        // Warm up SIMD/scalar dispatch.
        ChromaSplit.Nv12Row(uv, u, v, Samples);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
            ChromaSplit.Nv12Row(uv, u, v, Samples);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void DecodeProtocol_Advance_AllocatesZeroBytes()
    {
        // Warm up.
        var s0 = DecodeProtocol.Begin().State;
        _ = DecodeProtocol.Advance(s0, CodecReturn.Ok);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            var feeding = DecodeProtocol.Begin().State;
            var draining = DecodeProtocol.Advance(feeding, CodecReturn.Ok).State;
            var frame = DecodeProtocol.Advance(draining, CodecReturn.Ok).State;
            _ = DecodeProtocol.Advance(frame, CodecReturn.Again);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }
}

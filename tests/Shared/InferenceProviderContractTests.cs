// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph;
using FrameFlow.Inference;
using Xunit;

namespace FrameFlow.Tests.Shared;

/// <summary>
/// Shared contract suite for <see cref="IInferenceSession"/> and
/// <see cref="IInferenceSessionFactory"/> providers (#916).
/// </summary>
/// <remarks>
/// Contract test methods are <see langword="virtual"/> so hardware-gated subclasses can override
/// them with their existing skip attributes (e.g. DirectML, CUDA, Windows/x64).
/// </remarks>
public abstract class InferenceProviderContractTests
{
    /// <summary>Shape of the single-input/single-output <c>y = -x</c> contract model.</summary>
    protected virtual long[] ModelShape => [1, 3, 2, 2];

    /// <summary>Creates a fresh session running <c>y = -x</c> on <see cref="ModelShape"/>.</summary>
    protected abstract IInferenceSession CreateNegateSession();

    /// <summary>Creates a factory producing the provider's negate session.</summary>
    protected virtual IInferenceSessionFactory CreateFactory() =>
        InferenceSessionFactoryBuilder.Create(
            ExecutionProvider.Cpu,
            new Dictionary<ExecutionProvider, Func<string, IInferenceSession>>
            {
                [ExecutionProvider.Cpu] = _ => CreateNegateSession(),
            }
        );

    /// <summary>Whether the session implements <see cref="IAllocatingSession"/>.</summary>
    protected virtual bool SupportsAllocatingOutputs => false;

    /// <summary>Whether <see cref="IInferenceSession.Run"/> validates input and output names.</summary>
    protected virtual bool ValidatesBindingNames => true;

    [Fact]
    public virtual void Metadata_DeclaresInputAndOutputNamesAndShapes()
    {
        using var session = CreateNegateSession();

        Assert.Single(session.InputNames);
        Assert.Single(session.OutputNames);
        Assert.Single(session.InputShapes);
        Assert.Single(session.OutputShapes);
        Assert.False(string.IsNullOrWhiteSpace(session.InputNames[0]));
        Assert.False(string.IsNullOrWhiteSpace(session.OutputNames[0]));
        Assert.Equal(ModelShape, session.InputShapes[0].ToArray());
        Assert.Equal(ModelShape, session.OutputShapes[0].ToArray());
    }

    [Fact]
    public virtual void Run_ComputesExpectedNegateOutput_AndPreservesCallerOwnedTensors()
    {
        using var session = CreateNegateSession();
        using var pool = new CpuTensorPool();
        var shape = CreateTensorShape();
        using var input = pool.Rent<float>(shape);
        using var output = pool.Rent<float>(shape);
        var values = FillInput(input.Span);

        session.Run(
            new Dictionary<string, ICpuTensor> { [session.InputNames[0]] = input },
            new Dictionary<string, ICpuTensor> { [session.OutputNames[0]] = output }
        );

        Assert.Equal(values, input.ReadOnlySpan.ToArray());
        Assert.Equal(values.Select(v => -v), output.ReadOnlySpan.ToArray());
    }

    [Fact]
    public virtual void Run_SingleTensorConvenienceOverload_MatchesDictionaryRun()
    {
        using var session = CreateNegateSession();
        using var pool = new CpuTensorPool();
        var shape = CreateTensorShape();
        using var input = pool.Rent<float>(shape);
        using var output = pool.Rent<float>(shape);
        var values = FillInput(input.Span);

        session.Run(input, output);

        Assert.Equal(values.Select(v => -v), output.ReadOnlySpan.ToArray());
    }

    [Fact]
    public virtual void Run_WithUnknownInputOrOutputName_ThrowsArgumentException()
    {
        if (!ValidatesBindingNames)
            return;

        using var session = CreateNegateSession();
        using var pool = new CpuTensorPool();
        var shape = CreateTensorShape();
        using var input = pool.Rent<float>(shape);
        using var output = pool.Rent<float>(shape);

        Assert.Throws<ArgumentException>(() =>
            session.Run(
                new Dictionary<string, ICpuTensor> { ["__unknown_input__"] = input },
                new Dictionary<string, ICpuTensor> { [session.OutputNames[0]] = output }
            )
        );

        Assert.Throws<ArgumentException>(() =>
            session.Run(
                new Dictionary<string, ICpuTensor> { [session.InputNames[0]] = input },
                new Dictionary<string, ICpuTensor> { ["__unknown_output__"] = output }
            )
        );
    }

    [Fact]
    public virtual void Dispose_IsIdempotent_AndSubsequentRunThrowsObjectDisposedException()
    {
        var session = CreateNegateSession();
        using var pool = new CpuTensorPool();
        var shape = CreateTensorShape();
        using var input = pool.Rent<float>(shape);
        using var output = pool.Rent<float>(shape);

        session.Dispose();
        session.Dispose();

        Assert.Throws<ObjectDisposedException>(() => session.Run(input, output));
    }

    [Fact]
    public virtual void RunAllocating_ReturnsOwnedOutputs_WhenSupported()
    {
        if (!SupportsAllocatingOutputs)
            return;

        using var session = CreateNegateSession();
        var allocating = Assert.IsAssignableFrom<IAllocatingSession>(session);
        using var pool = new CpuTensorPool();
        var shape = CreateTensorShape();
        using var input = pool.Rent<float>(shape);
        var values = FillInput(input.Span);

        using var outputs = allocating.RunAllocating(
            new Dictionary<string, ICpuTensor> { [session.InputNames[0]] = input }
        );

        Assert.True(outputs.ContainsKey(session.OutputNames[0]));
        var result = outputs[session.OutputNames[0]];
        Assert.Equal(shape, result.Shape);
        var floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(result.Bytes.Span).ToArray();
        Assert.Equal(values.Select(v => -v), floats);
    }

    [Fact]
    public virtual void Factory_CachesActiveProvider_AndClassifiesOutOfMemoryWithoutFallback()
    {
        var factory = CreateFactory();
        Assert.Null(factory.ActiveProvider);

        using (var first = factory.Open("contract-model-1.onnx"))
        {
            Assert.NotNull(first);
            Assert.NotNull(factory.ActiveProvider);
        }

        var cached = factory.ActiveProvider;
        using (var second = factory.Open("contract-model-2.onnx"))
        {
            Assert.NotNull(second);
            Assert.Equal(cached, factory.ActiveProvider);
        }

        var fallbackCalls = 0;
        var oomFactory = InferenceSessionFactoryBuilder.Create(
            ExecutionProvider.Cuda,
            new Dictionary<ExecutionProvider, Func<string, IInferenceSession>>
            {
                [ExecutionProvider.Cuda] = _ => throw new OutOfMemoryException("simulated OOM"),
                [ExecutionProvider.Cpu] = _ =>
                {
                    fallbackCalls++;
                    return CreateNegateSession();
                },
            }
        );

        Assert.Throws<ProviderOutOfMemoryException>(() => oomFactory.Open("contract-oom.onnx"));
        Assert.Null(oomFactory.ActiveProvider);
        Assert.Equal(0, fallbackCalls);
    }

    private TensorShape CreateTensorShape() => new(Array.ConvertAll(ModelShape, static d => (int)d));

    private static float[] FillInput(Span<float> target)
    {
        var values = new float[target.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = i - (values.Length / 2f) + 0.5f;
        values.CopyTo(target);
        return values;
    }
}

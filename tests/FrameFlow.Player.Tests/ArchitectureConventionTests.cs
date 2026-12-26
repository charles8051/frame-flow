// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using System.Reflection;
using System.Runtime.CompilerServices;
using FrameFlow.Audio;
using FrameFlow.Decoding;
using FrameFlow.Graph;
using FrameFlow.Graph.Core;
using FrameFlow.Media;
using FrameFlow.Media.Core;
using FrameFlow.Native;
using FrameFlow.Playback;
using FrameFlow.Playback.Core;
using FrameFlow.Player;
using FrameFlow.Player.Core;
using FrameFlow.Video;

namespace FrameFlow.Player.Tests;

/// <summary>
/// Guard-the-guard convention sweeps across the core FrameFlow assemblies:
/// pure-core namespaces stay free of mutable static state and async/IO signatures,
/// and concrete <see cref="IRefCounted"/> types are explicitly tracked for
/// ref-counting conformance (ADR-0080).
/// </summary>
public sealed class ArchitectureConventionTests
{
    private static readonly Assembly[] CoreAssemblies =
    [
        typeof(Graph.Graph).Assembly,
        typeof(IVideoFrame).Assembly,
        typeof(FrameFlowBootstrapper).Assembly,
        typeof(VideoDecoder).Assembly,
        typeof(VideoOperators).Assembly,
        typeof(AudioOperators).Assembly,
        typeof(PlaybackController).Assembly,
        typeof(FrameFlowPlayer).Assembly,
    ];

    private static readonly HashSet<string> CoveredRefCountedTypes =
    [
        "FrameFlow.Graph.RefBox`1",
        "FrameFlow.Media.PcmAudioBuffer",
        "FrameFlow.Media.CpuVideoFrame",
        "FrameFlow.Decoding.GpuVideoFrame",
    ];

    private static readonly HashSet<string> AllowListedRefCountedTypes = [];

    [Fact]
    public void CoreNamespaces_HaveNoMutableStaticState_OrAsyncIoSignatures()
    {
        var coreTypes = CoreAssemblies
            .SelectMany(GetLoadableTypes)
            .Where(IsCoreType)
            .ToArray();

        // Guard the scanner against silently discovering zero types.
        Assert.NotEmpty(coreTypes);
        Assert.Contains(typeof(ItemRuntimeProtocol), coreTypes);
        Assert.Contains(typeof(PresentedTimeline), coreTypes);
        Assert.Contains(coreTypes, t => t.FullName == "FrameFlow.Media.Core.ExactBucketSizing");
        Assert.Contains(typeof(SinkFailureRun), coreTypes);
        Assert.Contains(typeof(PassRange), coreTypes);
        Assert.Contains(coreTypes, t => t.FullName == "FrameFlow.Decoding.Core.DecodeProtocol");
        Assert.Contains(typeof(ClockSelectProtocol), coreTypes);
        Assert.Contains(typeof(PlaybackCoordinationProtocol), coreTypes);

        var violations = coreTypes.SelectMany(FindCoreViolations).ToArray();
        Assert.Empty(violations);
    }

    [Fact]
    public void CorePurityChecker_DetectsSyntheticViolations()
    {
        var violations = FindCoreViolations(typeof(SyntheticImpureCore));
        Assert.Contains(violations, v => v.Contains("mutable static field", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("mutable static property", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("async/IO/cancellation type", StringComparison.Ordinal));
    }

    [Fact]
    public void RefCountedTypes_AreTrackedForConformance()
    {
        var concreteRefCounted = CoreAssemblies
            .SelectMany(GetLoadableTypes)
            .Where(t =>
                t is { IsClass: true, IsAbstract: false }
                && !t.IsNestedPrivate
                && typeof(IRefCounted).IsAssignableFrom(t)
                && t.FullName is not null
            )
            .Select(t => t.FullName!)
            .Order(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(concreteRefCounted);
        Assert.Contains("FrameFlow.Media.CpuVideoFrame", concreteRefCounted);
        Assert.Contains("FrameFlow.Media.PcmAudioBuffer", concreteRefCounted);
        Assert.Contains("FrameFlow.Decoding.GpuVideoFrame", concreteRefCounted);
        Assert.Contains("FrameFlow.Graph.RefBox`1", concreteRefCounted);

        var untracked = concreteRefCounted
            .Where(name => !CoveredRefCountedTypes.Contains(name) && !AllowListedRefCountedTypes.Contains(name))
            .ToArray();
        Assert.True(
            untracked.Length == 0,
            $"Untracked IRefCounted type(s) missing from RefCountConformance coverage or allow-list: {string.Join(", ", untracked)}"
        );

        var staleCovered = CoveredRefCountedTypes.Except(concreteRefCounted).ToArray();
        Assert.True(
            staleCovered.Length == 0,
            $"Stale RefCountConformance entries: {string.Join(", ", staleCovered)}"
        );
    }

    private static bool IsCoreType(Type t) =>
        t.Namespace is { } ns
        && (ns.EndsWith(".Core", StringComparison.Ordinal) || ns.Contains(".Core.", StringComparison.Ordinal))
        && !Attribute.IsDefined(t, typeof(CompilerGeneratedAttribute));

    private static IEnumerable<string> FindCoreViolations(Type type)
    {
        const BindingFlags StaticFlags =
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var field in type.GetFields(StaticFlags))
        {
            if (Attribute.IsDefined(field, typeof(CompilerGeneratedAttribute)))
                continue;
            if (!field.IsInitOnly && !field.IsLiteral)
                yield return $"{type.FullName}.{field.Name}: mutable static field";
        }

        foreach (var prop in type.GetProperties(StaticFlags))
        {
            if (prop.GetSetMethod(nonPublic: true) is not null)
                yield return $"{type.FullName}.{prop.Name}: mutable static property";
        }

        const BindingFlags MemberFlags =
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var method in type.GetMethods(MemberFlags))
        {
            if (method.IsSpecialName || Attribute.IsDefined(method, typeof(CompilerGeneratedAttribute)))
                continue;
            if (IsForbiddenCoreType(method.ReturnType))
                yield return $"{type.FullName}.{method.Name}: returns async/IO/cancellation type {method.ReturnType.Name}";
            foreach (var p in method.GetParameters())
            {
                if (IsForbiddenCoreType(p.ParameterType))
                    yield return $"{type.FullName}.{method.Name}({p.Name}): uses async/IO/cancellation type {p.ParameterType.Name}";
            }
        }
    }

    private static bool IsForbiddenCoreType(Type t)
    {
        if (t == typeof(Task) || t == typeof(ValueTask) || t == typeof(CancellationToken))
            return true;
        if (typeof(Stream).IsAssignableFrom(t))
            return true;
        if (t.IsGenericType)
        {
            var def = t.GetGenericTypeDefinition();
            if (def == typeof(Task<>) || def == typeof(ValueTask<>))
                return true;
        }
        return false;
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.OfType<Type>();
        }
    }

    private static class SyntheticImpureCore
    {
#pragma warning disable CS0649, CA2211
        public static int Counter;
#pragma warning restore CS0649, CA2211

        public static int MutableProperty { get; set; }

        public static Task DoWorkAsync(CancellationToken ct) => Task.CompletedTask;
    }
}

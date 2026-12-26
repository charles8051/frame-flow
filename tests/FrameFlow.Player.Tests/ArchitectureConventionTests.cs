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
        Assert.Contains(typeof(PlaylistSessionProtocol), coreTypes);
        Assert.Contains(typeof(PlaybackProtocol), coreTypes);
        Assert.Contains(typeof(PlaylistFailureGuard), coreTypes);
        Assert.Contains(typeof(ClipSpan), coreTypes);
        Assert.Contains(coreTypes, t => t.FullName == "FrameFlow.Decoding.Core.PoolGuardState");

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

    private const int NonCoreFileLineBudget = 800;

    // Ratcheted ceilings for pre-existing non-Core shells above NonCoreFileLineBudget (#922).
    // Entries may shrink or be removed as logic moves into Core/, never raised without review.
    private static readonly Dictionary<string, int> NonCoreLineCeilings = new(StringComparer.Ordinal)
    {
        ["src/FrameFlow.Audio.OpenAL/OpenAlAudioSink.cs"] = 1492,
        ["src/FrameFlow.Avalonia.Windows/CompositionInteropVideoView.cs"] = 2574,
        ["src/FrameFlow.Avalonia.Windows/D3D11Nv12SharedConverter.cs"] = 1550,
        ["src/FrameFlow.Avalonia.Windows/D3D12YuvSharedConverter.cs"] = 1108,
        ["src/FrameFlow.Avalonia/FrameFlowVideoView.cs"] = 1165,
        ["src/FrameFlow.Decoding/AudioDecoder.cs"] = 1032,
        ["src/FrameFlow.Decoding/DemuxSession.cs"] = 1032,
        ["src/FrameFlow.Decoding/VideoDecoder.cs"] = 1783,
        ["src/FrameFlow.Decoding/VideoDecoder.HwAccel.cs"] = 1092,
        ["src/FrameFlow.Graph/NodePumps.cs"] = 875,
        ["src/FrameFlow.Graph/SyncJoin.cs"] = 899,
        ["src/FrameFlow.Inference.Ort/OrtInferenceSessionBase.cs"] = 922,
        ["src/FrameFlow.Playback/ClockSelectVideoSink.cs"] = 1959,
        ["src/FrameFlow.Playback/PlaybackControllerCore.cs"] = 2346,
        ["src/FrameFlow.Playback/PlaylistSession.cs"] = 1521,
        ["src/FrameFlow.Playback/SubstrateMedia.cs"] = 1316,
        ["src/FrameFlow.Playback/SubstrateSession.cs"] = 1733,
    };

    [Fact]
    public void NonCoreSourceFiles_RespectLineCountBudget()
    {
        var repoRoot = FindRepoRoot();
        var srcDir = Path.Combine(repoRoot, "src");
        var actualLines = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var parts = rel.Split('/');
            if (parts.Any(p =>
                    string.Equals(p, "obj", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p, "bin", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p, "Core", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (rel.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
                continue;

            actualLines[rel] = File.ReadLines(file).Count();
        }

        Assert.True(actualLines.Count > 50, $"Expected > 50 non-Core source files, found {actualLines.Count}.");

        var violations = FindNonCoreLineBudgetViolations(actualLines, NonCoreFileLineBudget, NonCoreLineCeilings);
        Assert.True(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void NonCoreLineBudgetChecker_DetectsGrowthNewOverflowAndStaleEntries()
    {
        var ceilings = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["src/A/ExistingOk.cs"] = 1000,
            ["src/A/ExistingGrew.cs"] = 900,
            ["src/A/ShrunkBelowBudget.cs"] = 850,
            ["src/A/MissingFile.cs"] = 950,
        };
        var actual = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["src/A/ExistingOk.cs"] = 980,
            ["src/A/ExistingGrew.cs"] = 901,
            ["src/A/ShrunkBelowBudget.cs"] = 800,
            ["src/A/NewTooBig.cs"] = 801,
            ["src/A/Small.cs"] = 120,
        };

        var violations = FindNonCoreLineBudgetViolations(actual, 800, ceilings);
        Assert.Equal(4, violations.Length);
        Assert.Contains(violations, v => v.Contains("src/A/NewTooBig.cs", StringComparison.Ordinal) && v.Contains("exceeds 800-line", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("src/A/ExistingGrew.cs", StringComparison.Ordinal) && v.Contains("ceiling of 900", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("src/A/ShrunkBelowBudget.cs", StringComparison.Ordinal) && v.Contains("stale allowlist entry", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("src/A/MissingFile.cs", StringComparison.Ordinal) && v.Contains("stale allowlist entry", StringComparison.Ordinal));
    }

    private static string[] FindNonCoreLineBudgetViolations(
        IReadOnlyDictionary<string, int> actualLines,
        int budget,
        IReadOnlyDictionary<string, int> ceilings
    )
    {
        var violations = new List<string>();

        foreach (var (path, lines) in actualLines.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (ceilings.TryGetValue(path, out var ceiling))
            {
                if (lines > ceiling)
                    violations.Add($"{path}: {lines} lines grew past its ratcheted ceiling of {ceiling} lines");
            }
            else if (lines > budget)
            {
                violations.Add($"{path}: {lines} lines exceeds {budget}-line non-Core shell budget — extract pure logic to Core/");
            }
        }

        foreach (var path in ceilings.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            if (!actualLines.TryGetValue(path, out var lines) || lines <= budget)
                violations.Add($"{path}: stale allowlist entry — remove it from NonCoreLineCeilings");
        }

        return [.. violations];
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "FrameFlow.slnx"))
                && Directory.Exists(Path.Combine(dir.FullName, "src")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException($"Could not locate FrameFlow repo root above '{AppContext.BaseDirectory}'.");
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

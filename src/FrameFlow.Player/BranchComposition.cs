// Copyright 2026 Charles Lee
// SPDX-License-Identifier: AGPL-3.0-only

using FrameFlow.Graph;
using FrameFlow.Media;

namespace FrameFlow.Player;

/// <summary>
/// Composes additive <c>WithVideoBranch</c> / <c>WithAudioBranch</c> callbacks ahead of the
/// trunk configurator so branches observe the raw decoded source chain (preserving native
/// resolution and GPU domain) without overwriting each other or <c>ConfigureVideo</c>/<c>ConfigureAudio</c>.
/// </summary>
internal static class BranchComposition
{
    public static IVideoSink? ResolveVideoSink(IVideoSink? explicitSink, int branchCount) =>
#pragma warning disable CA2000 // Stateless per-build drain sink; borrowed by the pass/player and holds no resources.
        explicitSink ?? (branchCount > 0 ? new NullVideoSink() : null);
#pragma warning restore CA2000

    public static IAudioSink? ResolveAudioSink(IAudioSink? explicitSink, int branchCount) =>
#pragma warning disable CA2000 // Stateless per-build drain sink; borrowed by the pass/player and holds no resources.
        explicitSink ?? (branchCount > 0 ? new DrainAudioSink() : null);
#pragma warning restore CA2000

    public static Func<GraphChain<T>, GraphChain<T>>? Compose<T>(
        List<Action<GraphChain<T>>> branches,
        Func<GraphChain<T>, GraphChain<T>>? trunk
    )
        where T : class, IRefCounted
    {
        if (branches.Count == 0)
            return trunk;

        var snapshot = branches.ToArray();
        return chain =>
        {
            for (int i = 0; i < snapshot.Length; i++)
                snapshot[i](chain);
            return trunk is null ? chain : trunk(chain);
        };
    }

    /// <summary>
    /// No-op drain sink attached implicitly when <c>WithAudioBranch</c> is used without an
    /// explicit <c>WithAudioSink</c>, so ADR-0059 still decodes the audio stream.
    /// </summary>
    internal sealed class DrainAudioSink : IAudioSink
    {
        public ValueTask PresentAsync(IAudioBuffer buffer, CancellationToken ct)
        {
            buffer.Dispose();
            return ValueTask.CompletedTask;
        }

        public ValueTask ActivateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DeactivateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

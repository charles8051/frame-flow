using FrameFlow.Graph;
using FrameFlow.Media;
using Xunit;

namespace FrameFlow.Player.Tests;

public sealed class BuilderBranchTests
{
    [Fact]
    public void BranchComposition_PreservesMultipleBranches_AheadOfTrunk()
    {
        var log = new List<string>();
        var branches = new List<Action<GraphChain<RefBox<int>>>>
        {
            c =>
            {
                log.Add("branch1");
                c.BranchLatest().ToSink("b1", _ => { });
            },
            c =>
            {
                log.Add("branch2");
                c.BranchLatest().ToSink("b2", _ => { });
            },
        };
        Func<GraphChain<RefBox<int>>, GraphChain<RefBox<int>>> trunk = c =>
        {
            log.Add("trunk");
            return c.Filter("f", _ => true);
        };

        var composed = BranchComposition.Compose(branches, trunk);
        Assert.NotNull(composed);

        var graph = new Graph.Graph();
        var src = new SourceNode<RefBox<int>>("src", _ => ValueTask.FromResult<RefBox<int>?>(null));
        var outChain = composed(graph.Pipeline(src));
        outChain.ToSink("sink", _ => { });

        Assert.Equal(["branch1", "branch2", "trunk"], log);
        Assert.NotNull(graph.FrameBudgetFor(src.Output).Frames);
    }

    [Fact]
    public async Task WithVideoBranch_WithoutVideoSink_IsAllowedAndComposesWithConfigureVideo()
    {
        // Calling ConfigureVideo alone without WithVideoSink or WithVideoBranch still refuses.
        var badBuilder = FrameFlowPlayer.Create()
            .ConfigureVideo(c => c);
        await Assert.ThrowsAsync<InvalidOperationException>(() => badBuilder.BuildPlayerAsync());

        // Calling WithVideoBranch without WithVideoSink passes builder validation (drains via NullVideoSink).
        var passBad = FrameFlowPass.Create("nonexistent-does-not-matter.mp4")
            .ConfigureVideo(c => c);
        await Assert.ThrowsAsync<InvalidOperationException>(() => passBad.BuildAsync());

        // PassBuilder with WithVideoBranch does NOT fail RequireASink; it proceeds to bootstrap/open.
        var passBranchOnly = FrameFlowPass.Create("does-not-exist-854.mp4")
            .WithHardwareDecode(HardwareDecodeMode.Disabled)
            .WithVideoBranch(c => c.BranchLatest().ToSink("b", _ => { }));
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => passBranchOnly.BuildAsync());
        Assert.DoesNotContain("No sinks attached", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ConfigureVideo was called without WithVideoSink", ex.Message, StringComparison.Ordinal);
    }
}

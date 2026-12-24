using CsCheck;
using FrameFlow.Media.Core;

namespace FrameFlow.Media.Tests;

/// <summary>What holds of <see cref="ScrubSeekState"/> after any sequence of its inputs.</summary>
public sealed class ScrubSeekStateTests
{
    private enum Input
    {
        Drag,
        Commit,
        EndDrag,
        CurrentEnds,
        AbandonedEnds,
    }

    private static readonly Gen<(Input, int)[]> Inputs = Gen.Select(Gen.Enum<Input>(), Gen.Int[0, 9]).Array[0, 40];

    [Fact]
    public void AfterAnyInputs_OneSeekIsInFlight_AndTheLatestTargetIsTheLastSent() =>
        Inputs.Sample(inputs =>
        {
            var state = default(ScrubSeekState);
            ScrubSeek? sent = null;
            var latest = TimeSpan.Zero;
            var final = true; // whether the latest target is one nothing may hold back
            var abandoned = new List<long>();

            foreach (var (input, at) in inputs)
            {
                var target = TimeSpan.FromSeconds(at);
                var before = state;
                var step = input switch
                {
                    Input.Drag => state.Drag(target),
                    Input.Commit => state.Commit(target),
                    Input.EndDrag => state.EndDrag(),
                    Input.CurrentEnds => state.Ended(state.InFlight?.Number ?? -1),
                    _ => state.Ended(abandoned.Count == 0 ? -1 : abandoned[at % abandoned.Count]),
                };
                state = step.State;
                if (input is Input.Drag or Input.Commit)
                    latest = target;
                final = input switch
                {
                    Input.Drag => false,
                    Input.Commit or Input.EndDrag => true,
                    _ => final,
                };

                // Only a drag's frame is given up, and only for a target that waits for none.
                if (step.AbandonsWait)
                {
                    Assert.True(before.InFlight is { AwaitsFrame: true } && step.Send is { AwaitsFrame: false });
                    abandoned.Add(before.InFlight.Value.Number);
                }
                if (step.Send is { } seek)
                {
                    Assert.True(before.InFlight is null || step.AbandonsWait || input == Input.CurrentEnds);
                    Assert.True(sent is null || seek.Number > sent.Value.Number);
                    Assert.Equal(seek, state.InFlight);
                    sent = seek;
                }
                if (input == Input.AbandonedEnds)
                    Assert.Equal(before, state);

                Assert.Equal(latest, state.LastRequested);
                Assert.True(state.Pending is null || state.InFlight is not null);
                if (final)
                    Assert.False(state.InFlight is { AwaitsFrame: true }, "a frame holds a final target back");
            }

            // Each seek ends in turn: the latest target has been sent, and as what it is.
            while (state.InFlight is { } running)
            {
                var step = state.Ended(running.Number);
                state = step.State;
                sent = step.Send ?? sent;
            }
            Assert.Null(state.Pending);
            if (sent is { } last)
                Assert.Equal((latest, !final), (last.Target, last.AwaitsFrame));
        });
}

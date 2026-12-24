using CsCheck;
using FrameFlow.Playback.Core;

namespace FrameFlow.Playback.Tests;

/// <summary>Which frame a numbered request presents, and when it has none (frame-step decision 4).</summary>
public sealed class StillFrameDeliveryTests
{
    private static readonly StillFrameRequest First = new(Number: 7, After: null);
    private static readonly StillFrameRequest StepFrom20 = new(Number: 8, After: Ms(20));

    [Fact]
    public void TheFirstFrameOfARun_IsTheEarliestInTheRing()
    {
        Assert.Equal(Present(release: 0, answers: 7), Decide(First, [10, 20]));
    }

    [Fact]
    public void AStep_ReleasesTheFramesNotLaterThanTheOneShown_AndPresentsTheNext()
    {
        Assert.Equal(Present(release: 2, answers: 8), Decide(StepFrom20, [10, 20, 30, 40]));
    }

    [Fact]
    public void WithNothingToPresent_ItWaitsForInput_AndAnswersNoneWhenThereIsNoMore()
    {
        Assert.Equal(Wait(release: 0), Decide(First, []));
        Assert.Equal(None(release: 0, answers: 7), Decide(First, [], inputComplete: true));
    }

    [Fact]
    public void AStepThatWaits_StillReleasesWhatItPassedOver()
    {
        // Held, they could fill the ring and keep out the frame it waits for.
        Assert.Equal(Wait(release: 2), Decide(StepFrom20, [20, 20]));
        Assert.Equal(None(release: 2, answers: 8), Decide(StepFrom20, [20, 20], inputComplete: true));
    }

    [Fact]
    public void APresentInFlight_IsWaitedFor_AndTheRingIsLeftAlone()
    {
        Assert.Equal(Wait(release: 0), Decide(StepFrom20, [20, 30], presentInFlight: true));
        Assert.Equal(Wait(release: 0), Decide(StepFrom20, [], presentInFlight: true, inputComplete: true));
    }

    [Fact]
    public void WithNoRequest_NothingIsPresentedOrAnswered()
    {
        Assert.Equal(Wait(release: 0), Decide(null, [10, 20]));
        Assert.Equal(Wait(release: 0), Decide(null, [], inputComplete: true));
    }

    [Fact]
    public void AFrameWithNoTime_AnswersNoRequest()
    {
        Assert.Equal(Present(release: 1, answers: 7), Decide(First, [null, 10]));
        Assert.Equal(None(release: 1, answers: 8), Decide(StepFrom20, [null], inputComplete: true));
    }

    [Fact]
    public void ForAnyRing_ItPresentsTheFirstFrameThatAnswers_AndPassesOverOnlyThoseThatDoNot()
    {
        var genTime = Gen.Int[-2, 9].Select(ms => ms < 0 ? (int?)null : ms);
        Gen.Select(genTime.Array[0, 6], genTime, Gen.Bool, Gen.Bool, Gen.Bool)
            .Sample((ring, after, asked, presentInFlight, inputComplete) =>
            {
                StillFrameRequest? request = asked ? new(3, after is { } ms ? Ms(ms) : null) : null;
                var answers = ring.Select(t => t is not null && (after is null || t > after)).ToList();
                var expected =
                    !asked || presentInFlight ? Wait(release: 0)
                    : answers.Contains(true) ? Present(answers.IndexOf(true), answers: 3)
                    : inputComplete ? None(ring.Length, answers: 3)
                    : Wait(ring.Length);

                Assert.Equal(expected, Decide(request, ring, presentInFlight, inputComplete));
            }, iter: Iterations);
    }

    private const int Iterations = 10_000;

    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);

    private static StillFrameDeliveryDecision Decide(
        StillFrameRequest? request,
        int?[] ringMs,
        bool presentInFlight = false,
        bool inputComplete = false)
    {
        TimeSpan?[] ring = [.. ringMs.Select(ms => ms is { } known ? Ms(known) : (TimeSpan?)null)];
        return StillFrameDelivery.Decide(request, ring, presentInFlight, inputComplete);
    }

    private static StillFrameDeliveryDecision Present(int release, long answers) =>
        new(StillFrameDeliveryAction.Present, release, answers);

    private static StillFrameDeliveryDecision None(int release, long answers) =>
        new(StillFrameDeliveryAction.None, release, answers);

    private static StillFrameDeliveryDecision Wait(int release) =>
        new(StillFrameDeliveryAction.Wait, release, Answers: null);
}

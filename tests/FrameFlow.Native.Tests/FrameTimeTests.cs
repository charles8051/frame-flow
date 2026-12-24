using FrameFlow.Native.Core;

namespace FrameFlow.Native.Tests;

/// <summary>The time a decoded frame reports, from its timestamp and time base. Pure.</summary>
public sealed class FrameTimeTests
{
    [Theory]
    [InlineData(0, 1, 24, 0)]
    // 2.6666666... s: the fraction of a microsecond is cut, not rounded.
    [InlineData(64, 1, 24, 2_666_666)]
    [InlineData(240_000, 1, 90_000, 2_666_666)]
    [InlineData(1, 1001, 30_000, 33_366)]
    [InlineData(1_999, 1, 1_000_000_000, 1)]
    // Toward zero, as for a positive time.
    [InlineData(-64, 1, 24, -2_666_666)]
    public void FromTimestamp_IsWholeMicroseconds(long timestamp, int num, int den, long microseconds) =>
        Assert.Equal(TimeSpan.FromMicroseconds(microseconds), FrameTime.FromTimestamp(timestamp, num, den));

    /// <summary>Ten hours in nanoseconds: the product with the 64-bit microsecond scale wraps.</summary>
    [Fact]
    public void FromTimestamp_DoesNotWrap_OnANanosecondTimeBase() =>
        Assert.Equal(TimeSpan.FromHours(10), FrameTime.FromTimestamp(36_000_000_000_000, 1, 1_000_000_000));

    [Fact]
    public void FromTimestamp_PastWhatATimeSpanHolds_IsTheNearestOneItDoes()
    {
        Assert.Equal(TimeSpan.MaxValue, FrameTime.FromTimestamp(long.MaxValue, 1, 1));
        Assert.Equal(TimeSpan.MinValue, FrameTime.FromTimestamp(-long.MaxValue, 1, 1));
    }
}

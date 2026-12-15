using SmartFriends.Covers.Models;
using SmartFriends.Covers.Positioning;
using SmartFriends.Covers.Tests.TestDoubles;
using Xunit;

namespace SmartFriends.Covers.Tests;

public sealed class TimedCoverEstimatorTests
{
    [Fact]
    public void OpeningAndClosingUseSeparateFractionalDurationsAndMonotonicTime()
    {
        var time = new ManualTimeProvider();
        var start = time.GetTimestamp();
        time.Advance(TimeSpan.FromSeconds(2.5));
        time.AdjustWallClock(TimeSpan.FromDays(4));

        var opening = TimedCoverEstimator.EstimatePosition(25, CoverMotionState.Opening, start,
            time.GetTimestamp(), 20, time);
        var closing = TimedCoverEstimator.EstimatePosition(75, CoverMotionState.Closing, start,
            time.GetTimestamp(), 10, time);

        Assert.Equal(37.5, opening);
        Assert.Equal(50, closing);
    }

    [Fact]
    public void EstimatorClampsEndpointsAndPreservesUnknownStartingPosition()
    {
        var time = new ManualTimeProvider();
        var start = time.GetTimestamp();
        time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(100, TimedCoverEstimator.EstimatePosition(90, CoverMotionState.Opening, start, time.GetTimestamp(), 10, time));
        Assert.Equal(0, TimedCoverEstimator.EstimatePosition(10, CoverMotionState.Closing, start, time.GetTimestamp(), 10, time));
        Assert.Null(TimedCoverEstimator.EstimatePosition(null, CoverMotionState.Opening, start, time.GetTimestamp(), 10, time));
    }

    [Fact]
    public void TravelDurationUsesAbsoluteDistanceWithoutRounding()
    {
        var duration = TimedCoverEstimator.GetTravelDuration(12.5, 37.5, 18);

        Assert.Equal(TimeSpan.FromSeconds(4.5), duration);
    }
}

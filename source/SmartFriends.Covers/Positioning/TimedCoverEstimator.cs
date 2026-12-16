using SmartFriends.Covers.Models;

namespace SmartFriends.Covers.Positioning;

public static class TimedCoverEstimator
{
    public static double? EstimatePosition(
        double? startingPosition,
        CoverMotionState direction,
        long startTimestamp,
        long currentTimestamp,
        double travelDurationSeconds,
        TimeProvider timeProvider,
        double startDelaySeconds = 0)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (startingPosition == null || direction is not (CoverMotionState.Opening or CoverMotionState.Closing)) return startingPosition;
        if (!double.IsFinite(startingPosition.Value) || startingPosition is < 0 or > 100) return null;
        if (!double.IsFinite(travelDurationSeconds) || travelDurationSeconds <= 0
            || !double.IsFinite(startDelaySeconds) || startDelaySeconds < 0) return null;

        var elapsedSeconds = Math.Max(0, timeProvider.GetElapsedTime(startTimestamp, currentTimestamp).TotalSeconds - startDelaySeconds);
        var change = elapsedSeconds / travelDurationSeconds * 100;
        return Math.Clamp(direction == CoverMotionState.Opening
            ? startingPosition.Value + change
            : startingPosition.Value - change, 0, 100);
    }

    public static TimeSpan GetTravelDuration(double startPosition, double targetPosition, double fullTravelDurationSeconds)
    {
        if (!double.IsFinite(startPosition) || startPosition is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(startPosition));
        if (!double.IsFinite(targetPosition) || targetPosition is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(targetPosition));
        if (!double.IsFinite(fullTravelDurationSeconds) || fullTravelDurationSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(fullTravelDurationSeconds));

        return TimeSpan.FromSeconds(Math.Abs(targetPosition - startPosition) / 100 * fullTravelDurationSeconds);
    }
}

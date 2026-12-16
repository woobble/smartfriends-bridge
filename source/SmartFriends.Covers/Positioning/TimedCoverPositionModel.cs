using SmartFriends.Covers.Models;

namespace SmartFriends.Covers.Positioning;

/// <summary>
/// A direction-specific mapping between normalized physical travel time and visible opening.
/// Opening coordinates run from closed (0) to open (1); closing coordinates run from open (0)
/// to closed (1).
/// </summary>
public sealed class TimedCoverPositionModel
{
    public const int MaximumCalibrationPoints = 101;

    private readonly CoverPositionModelKind _kind;
    private readonly IReadOnlyList<PositionCurvePoint> _opening;
    private readonly IReadOnlyList<PositionCurvePoint> _closing;

    public TimedCoverPositionModel(TimedCoverSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _kind = settings.PositionModel;
        _opening = settings.OpeningCurve;
        _closing = settings.ClosingCurve;
        if (_kind == CoverPositionModelKind.PiecewiseLinear)
        {
            ValidateCurve(_opening, CoverMotionState.Opening);
            ValidateCurve(_closing, CoverMotionState.Closing);
        }
        else if (_kind != CoverPositionModelKind.Linear)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "Unsupported cover position model.");
        }
    }

    public CoverPositionModelKind Kind => _kind;

    public double GetPosition(CoverMotionState direction, double normalizedTravelCoordinate)
    {
        ValidateDirection(direction);
        if (!double.IsFinite(normalizedTravelCoordinate))
            throw new ArgumentOutOfRangeException(nameof(normalizedTravelCoordinate));

        var coordinate = Math.Clamp(normalizedTravelCoordinate, 0, 1);
        if (_kind == CoverPositionModelKind.Linear)
            return direction == CoverMotionState.Opening ? coordinate * 100 : 100 - coordinate * 100;

        var curve = CurveFor(direction);
        var timePercent = coordinate * 100;
        for (var index = 1; index < curve.Count; index++)
        {
            var right = curve[index];
            if (timePercent > right.TimePercent) continue;
            var left = curve[index - 1];
            var fraction = (timePercent - left.TimePercent) / (right.TimePercent - left.TimePercent);
            return ClampPosition(left.PositionPercent + fraction * (right.PositionPercent - left.PositionPercent));
        }

        return curve[^1].PositionPercent;
    }

    /// <summary>Returns every normalized time coordinate consistent with a physical position.</summary>
    public TravelCoordinateRange GetCoordinateRange(CoverMotionState direction, double positionPercent)
    {
        ValidateDirection(direction);
        ValidatePosition(positionPercent, nameof(positionPercent));

        if (_kind == CoverPositionModelKind.Linear)
        {
            var coordinate = direction == CoverMotionState.Opening
                ? positionPercent / 100
                : (100 - positionPercent) / 100;
            return new TravelCoordinateRange(coordinate, coordinate);
        }

        var minimum = double.PositiveInfinity;
        var maximum = double.NegativeInfinity;
        var curve = CurveFor(direction);
        for (var index = 1; index < curve.Count; index++)
        {
            var left = curve[index - 1];
            var right = curve[index];
            var leftTime = left.TimePercent / 100;
            var rightTime = right.TimePercent / 100;

            if (left.PositionPercent == right.PositionPercent)
            {
                if (positionPercent == left.PositionPercent)
                {
                    minimum = Math.Min(minimum, leftTime);
                    maximum = Math.Max(maximum, rightTime);
                }
                continue;
            }

            var lowPosition = Math.Min(left.PositionPercent, right.PositionPercent);
            var highPosition = Math.Max(left.PositionPercent, right.PositionPercent);
            if (positionPercent < lowPosition || positionPercent > highPosition) continue;
            var fraction = (positionPercent - left.PositionPercent)
                / (right.PositionPercent - left.PositionPercent);
            var coordinate = leftTime + fraction * (rightTime - leftTime);
            minimum = Math.Min(minimum, coordinate);
            maximum = Math.Max(maximum, coordinate);
        }

        if (double.IsPositiveInfinity(minimum))
        {
            // Endpoints and monotonic segments are validated, so this is only a floating-point
            // boundary fallback. It clamps to the endpoint and never extrapolates.
            var endpointCoordinate = positionPercent == (direction == CoverMotionState.Opening ? 0 : 100) ? 0 : 1;
            return new TravelCoordinateRange(endpointCoordinate, endpointCoordinate);
        }

        return new TravelCoordinateRange(Math.Clamp(minimum, 0, 1), Math.Clamp(maximum, 0, 1));
    }

    public double GetTargetTravelCoordinate(
        CoverMotionState direction,
        double targetPosition,
        double currentTravelCoordinate)
    {
        ValidateDirection(direction);
        ValidatePosition(targetPosition, nameof(targetPosition));
        if (!double.IsFinite(currentTravelCoordinate) || currentTravelCoordinate is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(currentTravelCoordinate));

        var startingEndpoint = direction == CoverMotionState.Opening ? 0d : 100d;
        var farEndpoint = direction == CoverMotionState.Opening ? 100d : 0d;
        if (targetPosition == startingEndpoint) return 0;
        if (targetPosition == farEndpoint) return 1;

        var range = GetCoordinateRange(direction, targetPosition);
        // A plateau target is reached at its first coordinate in the current direction. If
        // already inside that plateau, the requested physical position is already reached.
        if (currentTravelCoordinate >= range.Minimum && currentTravelCoordinate <= range.Maximum)
            return currentTravelCoordinate;
        if (range.Maximum < currentTravelCoordinate)
            throw new InvalidOperationException("The target position is behind the current travel coordinate for this direction.");
        return range.Minimum;
    }

    public TimeSpan GetTravelDuration(
        CoverMotionState direction,
        double startingPosition,
        double targetPosition,
        double fullTravelDurationSeconds,
        double? knownStartingCoordinate = null)
    {
        ValidateDirection(direction);
        ValidatePosition(startingPosition, nameof(startingPosition));
        ValidatePosition(targetPosition, nameof(targetPosition));
        if (!double.IsFinite(fullTravelDurationSeconds) || fullTravelDurationSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(fullTravelDurationSeconds));

        var startRange = GetCoordinateRange(direction, startingPosition);
        var startingEndpoint = direction == CoverMotionState.Opening ? 0d : 100d;
        var startCoordinate = knownStartingCoordinate
            ?? (startingPosition == startingEndpoint ? 0 : startRange.IsUnique ? startRange.Minimum : double.NaN);
        if (!double.IsFinite(startCoordinate) || startCoordinate is < 0 or > 1)
            throw new InvalidOperationException(
                "The starting position lies on a flat calibration segment and its travel coordinate is ambiguous. " +
                "Reference the cover at an endpoint or provide a known movement coordinate before intermediate positioning.");
        if (Math.Abs(GetPosition(direction, startCoordinate) - startingPosition) > 1e-8)
            throw new ArgumentException("The supplied starting travel coordinate does not map to the supplied physical position.", nameof(knownStartingCoordinate));

        var targetCoordinate = GetTargetTravelCoordinate(direction, targetPosition, startCoordinate);
        return TimeSpan.FromSeconds(Math.Max(0, targetCoordinate - startCoordinate) * fullTravelDurationSeconds);
    }

    private IReadOnlyList<PositionCurvePoint> CurveFor(CoverMotionState direction) =>
        direction == CoverMotionState.Opening ? _opening : _closing;

    private static double ClampPosition(double position) => Math.Clamp(position, 0, 100);

    private static void ValidateDirection(CoverMotionState direction)
    {
        if (direction is not (CoverMotionState.Opening or CoverMotionState.Closing))
            throw new ArgumentOutOfRangeException(nameof(direction), "A position model requires Opening or Closing direction.");
    }

    private static void ValidatePosition(double position, string parameterName)
    {
        if (!double.IsFinite(position) || position is < 0 or > 100)
            throw new ArgumentOutOfRangeException(parameterName, "Position must be finite and between 0 and 100 percent.");
    }

    private static void ValidateCurve(IReadOnlyList<PositionCurvePoint> curve, CoverMotionState direction)
    {
        if (curve.Count is < 2 or > MaximumCalibrationPoints)
            throw new ArgumentException($"A {direction} calibration curve must contain 2 to {MaximumCalibrationPoints} points.");

        var expectedStart = direction == CoverMotionState.Opening ? 0d : 100d;
        var expectedEnd = direction == CoverMotionState.Opening ? 100d : 0d;
        if (curve[0] != new PositionCurvePoint(0, expectedStart)
            || curve[^1] != new PositionCurvePoint(100, expectedEnd))
            throw new ArgumentException($"A {direction} calibration curve must include its required (0, endpoint) and (100, endpoint) points.");

        for (var index = 0; index < curve.Count; index++)
        {
            var point = curve[index];
            if (!double.IsFinite(point.TimePercent) || point.TimePercent is < 0 or > 100
                || !double.IsFinite(point.PositionPercent) || point.PositionPercent is < 0 or > 100)
                throw new ArgumentException($"A {direction} calibration curve contains a non-finite or out-of-range point.");
            if (index == 0) continue;
            var previous = curve[index - 1];
            if (point.TimePercent <= previous.TimePercent)
                throw new ArgumentException($"A {direction} calibration curve time coordinates must be strictly increasing.");
            if (direction == CoverMotionState.Opening
                    ? point.PositionPercent < previous.PositionPercent
                    : point.PositionPercent > previous.PositionPercent)
                throw new ArgumentException($"A {direction} calibration curve positions must be monotonic in the movement direction.");
        }
    }
}

public readonly record struct TravelCoordinateRange(double Minimum, double Maximum)
{
    public bool IsUnique => Minimum == Maximum;
}

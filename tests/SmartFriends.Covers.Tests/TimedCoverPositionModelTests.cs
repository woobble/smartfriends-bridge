using SmartFriends.Covers.Models;
using SmartFriends.Covers.Positioning;
using Xunit;

namespace SmartFriends.Covers.Tests;

public sealed class TimedCoverPositionModelTests
{
    private static readonly IReadOnlyList<PositionCurvePoint> Opening =
    [
        new(0, 0), new(25, 10), new(50, 10), new(75, 55), new(100, 100)
    ];

    private static readonly IReadOnlyList<PositionCurvePoint> Closing =
    [
        new(0, 100), new(20, 72), new(55, 38), new(100, 0)
    ];

    [Fact]
    public void PiecewiseForwardInterpolationIsDirectionSpecificAndExactAtKnots()
    {
        var model = CreatePiecewiseModel();

        Assert.Equal(10, model.GetPosition(CoverMotionState.Opening, 0.25), 10);
        Assert.Equal(10, model.GetPosition(CoverMotionState.Opening, 0.4), 10);
        Assert.Equal(32.5, model.GetPosition(CoverMotionState.Opening, 0.625), 10);
        Assert.Equal(72, model.GetPosition(CoverMotionState.Closing, 0.2), 10);
        Assert.Equal(100, model.GetPosition(CoverMotionState.Closing, 0), 10);
        Assert.Equal(0, model.GetPosition(CoverMotionState.Closing, 1), 10);
    }

    [Fact]
    public void InverseMappingReturnsAWholeRangeForAFlatSegment()
    {
        var model = CreatePiecewiseModel();

        var plateau = model.GetCoordinateRange(CoverMotionState.Opening, 10);
        var unique = model.GetCoordinateRange(CoverMotionState.Opening, 32.5);

        Assert.Equal(0.25, plateau.Minimum, 10);
        Assert.Equal(0.5, plateau.Maximum, 10);
        Assert.False(plateau.IsUnique);
        Assert.True(unique.IsUnique);
        Assert.Equal(0.625, unique.Minimum, 10);
    }

    [Fact]
    public void InverseRangesContainEveryForwardCoordinateIncludingFlatSegments()
    {
        var model = CreatePiecewiseModel();

        foreach (var direction in new[] { CoverMotionState.Opening, CoverMotionState.Closing })
        {
            for (var index = 0; index <= 1_000; index++)
            {
                var coordinate = index / 1_000d;
                var position = model.GetPosition(direction, coordinate);
                var range = model.GetCoordinateRange(direction, position);
                Assert.InRange(coordinate, range.Minimum - 1e-12, range.Maximum + 1e-12);
            }
        }
    }

    [Fact]
    public void FirstPlateauArrivalAndKnownCoordinateResumeAreDeterministic()
    {
        var model = CreatePiecewiseModel();
        var firstArrival = model.GetTargetTravelCoordinate(CoverMotionState.Opening, 10, 0.1);
        var alreadyOnPlateau = model.GetTargetTravelCoordinate(CoverMotionState.Opening, 10, 0.4);
        var resume = model.GetTravelDuration(CoverMotionState.Opening, 10, 32.5, 20, knownStartingCoordinate: 0.4);

        Assert.Equal(0.25, firstArrival, 10);
        Assert.Equal(0.4, alreadyOnPlateau, 10);
        Assert.Equal(TimeSpan.FromSeconds(4.5), resume);
        Assert.Throws<InvalidOperationException>(() => model.GetTravelDuration(
            CoverMotionState.Opening, 10, 32.5, 20));
    }

    [Fact]
    public void LinearAndIdentityPiecewiseModelsHaveEquivalentMappingsAndDurations()
    {
        var linear = new TimedCoverPositionModel(CreateSettings(CoverPositionModelKind.Linear));
        var identity = new TimedCoverPositionModel(CreateSettings(CoverPositionModelKind.PiecewiseLinear,
            [new(0, 0), new(100, 100)], [new(0, 100), new(100, 0)]));

        foreach (var direction in new[] { CoverMotionState.Opening, CoverMotionState.Closing })
        {
            foreach (var coordinate in new[] { 0d, 0.1, 0.375, 0.5, 0.999, 1 })
                Assert.Equal(linear.GetPosition(direction, coordinate), identity.GetPosition(direction, coordinate), 10);
        }

        Assert.Equal(linear.GetTravelDuration(CoverMotionState.Opening, 12, 72, 20),
            identity.GetTravelDuration(CoverMotionState.Opening, 12, 72, 20));
    }

    [Fact]
    public void CoordinateAndPositionInputsAreClampedOrRejectedWithoutNonFiniteResults()
    {
        var model = CreatePiecewiseModel();

        Assert.Equal(0, model.GetPosition(CoverMotionState.Opening, -1));
        Assert.Equal(100, model.GetPosition(CoverMotionState.Opening, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.GetPosition(CoverMotionState.Opening, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.GetCoordinateRange(CoverMotionState.Opening, double.PositiveInfinity));
    }

    [Fact]
    public void DeterministicSamplesRemainMonotonicAndWithinOpeningRange()
    {
        var model = CreatePiecewiseModel();
        var random = new Random(0x05D);
        var previous = 0d;

        foreach (var coordinate in Enumerable.Range(0, 1_000).Select(_ => random.NextDouble()).OrderBy(x => x))
        {
            var position = model.GetPosition(CoverMotionState.Opening, coordinate);
            Assert.InRange(position, 0, 100);
            Assert.True(position >= previous);
            previous = position;
        }
    }

    private static TimedCoverPositionModel CreatePiecewiseModel() =>
        new(CreateSettings(CoverPositionModelKind.PiecewiseLinear, Opening, Closing));

    private static TimedCoverSettings CreateSettings(
        CoverPositionModelKind kind,
        IReadOnlyList<PositionCurvePoint>? opening = null,
        IReadOnlyList<PositionCurvePoint>? closing = null) =>
        new(100, 20, 20, 1, 500, CoverEndpointStrategy.TimedStop, 0, 0, 0, "fingerprint")
        {
            PositionModel = kind,
            OpeningCurve = opening ?? Array.Empty<PositionCurvePoint>(),
            ClosingCurve = closing ?? Array.Empty<PositionCurvePoint>()
        };
}

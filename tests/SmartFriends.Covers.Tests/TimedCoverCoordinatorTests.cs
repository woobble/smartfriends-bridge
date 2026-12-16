using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using SmartFriends.Covers;
using SmartFriends.Covers.Configuration;
using SmartFriends.Covers.Models;
using SmartFriends.Covers.Persistence;
using SmartFriends.Covers.Tests.TestDoubles;
using Xunit;

namespace SmartFriends.Covers.Tests;

public sealed class TimedCoverCoordinatorTests
{
    [Fact]
    public async Task FiveCoversCanMoveIndependentlyAndPublishFractionalEstimates()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, Enumerable.Range(100, 5));
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession(Enumerable.Range(100, 5));
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        var corrections = Enumerable.Range(100, 5)
            .Select(id => coordinator.CorrectPositionAsync(id, 0, TestContext.Current.CancellationToken));
        Assert.All(await Task.WhenAll(corrections), Assert.True);

        var starts = Enumerable.Range(100, 5)
            .Select(id => coordinator.HandleCommandAsync(id, "rollingShutter", "Up", TestContext.Current.CancellationToken))
            .ToArray();
        Assert.All(await Task.WhenAll(starts), Assert.True);
        Assert.Equal(5, session.Commands.Count(x => x.Command == "Up"));

        foreach (var id in Enumerable.Range(100, 5))
            Assert.Equal(CoverPositionConfidence.Estimated, coordinator.GetState(id)!.Confidence);

        time.Advance(TimeSpan.FromSeconds(2.5));
        Assert.All(Enumerable.Range(100, 5), id => Assert.Equal(25, coordinator.GetState(id)!.Position));
        Assert.All(Enumerable.Range(100, 5), id => Assert.Equal(CoverMotionState.Opening, coordinator.GetState(id)!.Motion));
    }

    [Fact]
    public async Task PiecewiseLinearIntermediateMoveUsesInverseCurveForEstimationAndStopDeadline()
    {
        using var directory = new TemporaryDirectory();
        WritePiecewiseMap(directory.Path, 100, 10, 12,
            [new(0, 0), new(50, 20), new(75, 60), new(100, 100)],
            [new(0, 100), new(25, 80), new(50, 40), new(100, 0)]);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));

        Assert.True(await coordinator.HandleCommandAsync(100, "position", "20", TestContext.Current.CancellationToken));
        Assert.Equal(50, coordinator.GetState(100)!.TargetTravelCoordinatePercent);
        time.Advance(TimeSpan.FromSeconds(2.5));
        Assert.Equal(10, coordinator.GetState(100)!.Position!.Value, precision: 6);
        time.Advance(TimeSpan.FromSeconds(2.5));
        await WaitUntilAsync(() => session.Commands.Any(x => x.Command == "Stop"));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Stopped);

        Assert.Equal(20, coordinator.GetState(100)!.Position);
        Assert.Equal(["Up", "Stop"], session.Commands.Select(x => x.Command).ToArray());
    }

    [Fact]
    public async Task ClosingMovementUsesItsIndependentCurveAndTravelDuration()
    {
        using var directory = new TemporaryDirectory();
        WritePiecewiseMap(directory.Path, 100, 10, 12,
            [new(0, 0), new(50, 20), new(75, 60), new(100, 100)],
            [new(0, 100), new(25, 80), new(50, 40), new(100, 0)]);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 100, TestContext.Current.CancellationToken));

        Assert.True(await coordinator.HandleCommandAsync(100, "position", "80", TestContext.Current.CancellationToken));
        Assert.Equal(25, coordinator.GetState(100)!.TargetTravelCoordinatePercent);
        time.Advance(TimeSpan.FromSeconds(1.5));
        Assert.Equal(90, coordinator.GetState(100)!.Position!.Value, precision: 6);
        time.Advance(TimeSpan.FromSeconds(1.5));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Stopped);

        Assert.Equal(80, coordinator.GetState(100)!.Position);
        Assert.Equal(["Down", "Stop"], session.Commands.Select(x => x.Command).ToArray());
    }

    [Fact]
    public async Task ActiveTargetChangeUsesNonlinearTargetCoordinateFromTheOriginalTransmission()
    {
        using var directory = new TemporaryDirectory();
        WritePiecewiseMap(directory.Path, 100, 10, 12,
            [new(0, 0), new(50, 20), new(75, 60), new(100, 100)],
            [new(0, 100), new(25, 80), new(50, 40), new(100, 0)]);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));

        Assert.True(await coordinator.HandleCommandAsync(100, "position", "20", TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await coordinator.HandleCommandAsync(100, "position", "60", TestContext.Current.CancellationToken));
        Assert.Equal(75, coordinator.GetState(100)!.TargetTravelCoordinatePercent);

        time.Advance(TimeSpan.FromSeconds(6.5));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Stopped);

        Assert.Equal(60, coordinator.GetState(100)!.Position);
        Assert.Equal(["Up", "Stop"], session.Commands.Select(x => x.Command).ToArray());
    }

    [Fact]
    public async Task LatePiecewiseStopUsesActualTransmissionCompletionThroughTheCurve()
    {
        using var directory = new TemporaryDirectory();
        WritePiecewiseMap(directory.Path, 100, 10, 12,
            [new(0, 0), new(50, 20), new(75, 60), new(100, 100)],
            [new(0, 100), new(25, 80), new(50, 40), new(100, 0)]);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, "position", "20", TestContext.Current.CancellationToken));

        // The fake clock advances past the requested 5 second stop deadline before dispatch.
        time.Advance(TimeSpan.FromSeconds(6));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Stopped);

        Assert.Equal(36, coordinator.GetState(100)!.Position!.Value, precision: 6);
        Assert.Equal(1_000, coordinator.GetState(100)!.StopDeadlineLatenessMilliseconds);
    }

    [Fact]
    public async Task NonlinearEstimatorPausesForConfiguredPhysicalStartupDelay()
    {
        using var directory = new TemporaryDirectory();
        WritePiecewiseMap(directory.Path, 100, 10, 12,
            [new(0, 0), new(50, 20), new(75, 60), new(100, 100)],
            [new(0, 100), new(25, 80), new(50, 40), new(100, 0)],
            openStartDelayMilliseconds: 1_000);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, "position", "20", TestContext.Current.CancellationToken));

        time.Advance(TimeSpan.FromSeconds(0.9));
        Assert.Equal(0, coordinator.GetState(100)!.Position);
        time.Advance(TimeSpan.FromSeconds(2.6));
        Assert.Equal(10, coordinator.GetState(100)!.Position!.Value, precision: 6);
    }

    [Fact]
    public async Task NonlinearDirectionReversalMapsThroughTheNewDirectionCurve()
    {
        using var directory = new TemporaryDirectory();
        WritePiecewiseMap(directory.Path, 100, 10, 12,
            [new(0, 0), new(50, 20), new(75, 60), new(100, 100)],
            [new(0, 100), new(25, 80), new(50, 40), new(100, 0)]);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, "position", "60", TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(3.75));
        Assert.Equal(15, coordinator.GetState(100)!.Position!.Value, precision: 6);

        Assert.True(await coordinator.HandleCommandAsync(100, null, "Close", TestContext.Current.CancellationToken));
        Assert.Equal(CoverMotionState.Closing, coordinator.GetState(100)!.Motion);
        Assert.Equal(100, coordinator.GetState(100)!.TargetTravelCoordinatePercent);
        time.Advance(TimeSpan.FromSeconds(2.25));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Closed);

        Assert.Equal(0, coordinator.GetState(100)!.Position);
        Assert.Equal(["Up", "Down", "Stop"], session.Commands.Select(x => x.Command).ToArray());
    }

    [Fact]
    public async Task NonlinearStopLatencyCompensationUsesPhysicalStopTimeOnTheCurve()
    {
        using var directory = new TemporaryDirectory();
        WritePiecewiseMap(directory.Path, 100, 10, 12,
            [new(0, 0), new(50, 20), new(75, 60), new(100, 100)],
            [new(0, 100), new(25, 80), new(50, 40), new(100, 0)],
            stopDelayMilliseconds: 500);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, "position", "20", TestContext.Current.CancellationToken));

        time.Advance(TimeSpan.FromSeconds(4.5));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Stopped);

        Assert.Equal(20, coordinator.GetState(100)!.Position!.Value, precision: 6);
        Assert.Equal(["Up", "Stop"], session.Commands.Select(x => x.Command).ToArray());
    }

    [Fact]
    public async Task ChangingNonlinearCalibrationInvalidatesSavedTravelCoordinate()
    {
        using var directory = new TemporaryDirectory();
        var opening = new[] { new PositionCurvePoint(0, 0), new PositionCurvePoint(50, 20), new PositionCurvePoint(100, 100) };
        var closing = new[] { new PositionCurvePoint(0, 100), new PositionCurvePoint(50, 40), new PositionCurvePoint(100, 0) };
        WritePiecewiseMap(directory.Path, 100, 10, 12, opening, closing);
        var priorSettings = new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path)[100].TimedSettings!;
        await new PositionStateStore(directory.Path, NullLogger.Instance).SaveAsync(100,
            new PersistedCoverState(20, CoverMotionState.Stopped, CoverPositionConfidence.Estimated,
                null, null, null, DateTimeOffset.UnixEpoch, 0.5, CoverMotionState.Opening),
            priorSettings.ConfigurationFingerprint, TestContext.Current.CancellationToken);

        var changedOpening = new[] { new PositionCurvePoint(0, 0), new PositionCurvePoint(50, 25), new PositionCurvePoint(100, 100) };
        WritePiecewiseMap(directory.Path, 100, 10, 12, changedOpening, closing);
        var time = new ManualTimeProvider();
        await using var coordinator = CreateCoordinator(directory.Path, new FakeCoverSession([100]), time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        var state = coordinator.GetState(100)!;
        Assert.Equal(CoverMotionState.Uncertain, state.Motion);
        Assert.Equal(CoverPositionConfidence.Uncertain, state.Confidence);
        Assert.Null(state.EstimatedTravelCoordinatePercent);
        Assert.True(state.TravelCoordinateAmbiguous);
        Assert.Contains("calibration changed", state.Diagnostic);
    }

    [Fact]
    public async Task ExactTravelCoordinateOnPlateauSurvivesPersistenceAndAllowsResume()
    {
        using var directory = new TemporaryDirectory();
        var opening = new[] { new PositionCurvePoint(0, 0), new PositionCurvePoint(25, 10),
            new PositionCurvePoint(50, 10), new PositionCurvePoint(75, 55), new PositionCurvePoint(100, 100) };
        var closing = new[] { new PositionCurvePoint(0, 100), new PositionCurvePoint(25, 75),
            new PositionCurvePoint(75, 20), new PositionCurvePoint(100, 0) };
        WritePiecewiseMap(directory.Path, 100, 10, 12, opening, closing);
        var time = new ManualTimeProvider();
        var firstSession = new FakeCoverSession([100]);
        var firstCoordinator = CreateCoordinator(directory.Path, firstSession, time);
        await firstCoordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await firstCoordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));
        Assert.True(await firstCoordinator.HandleCommandAsync(100, "position", "10", TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(2.5));
        await WaitUntilAsync(() => firstCoordinator.GetState(100)!.Motion == CoverMotionState.Stopped);
        Assert.Equal(25, firstCoordinator.GetState(100)!.EstimatedTravelCoordinatePercent);
        await firstCoordinator.DisposeAsync();

        var resumedSession = new FakeCoverSession([100]);
        await using var resumedCoordinator = CreateCoordinator(directory.Path, resumedSession, time);
        await resumedCoordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.Equal(CoverMotionState.Stopped, resumedCoordinator.GetState(100)!.Motion);
        Assert.Equal(25, resumedCoordinator.GetState(100)!.EstimatedTravelCoordinatePercent);
        Assert.True(await resumedCoordinator.HandleCommandAsync(100, "position", "32.5", TestContext.Current.CancellationToken));
        Assert.Equal(62.5, resumedCoordinator.GetState(100)!.TargetTravelCoordinatePercent);
        Assert.Equal(["Up"], resumedSession.Commands.Select(x => x.Command).ToArray());
    }

    [Fact]
    public async Task ManualCorrectionOnFlatSegmentDoesNotInventAUniqueTravelCoordinate()
    {
        using var directory = new TemporaryDirectory();
        WritePiecewiseMap(directory.Path, 100, 10, 12,
            [new(0, 0), new(25, 10), new(50, 10), new(75, 55), new(100, 100)],
            [new(0, 100), new(25, 10), new(50, 10), new(75, 5), new(100, 0)]);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 10, TestContext.Current.CancellationToken));

        Assert.False(await coordinator.HandleCommandAsync(100, "position", "30", TestContext.Current.CancellationToken));

        Assert.Empty(session.Commands);
        Assert.True(coordinator.GetState(100)!.TravelCoordinateAmbiguous);
        Assert.Contains("multiple", coordinator.GetState(100)!.Diagnostic);
    }

    [Fact]
    public async Task AmbiguousReverseCoordinatePreservesKnownPriorDirectionCoordinate()
    {
        using var directory = new TemporaryDirectory();
        WritePiecewiseMap(directory.Path, 100, 10, 12,
            [new(0, 0), new(25, 10), new(50, 20), new(75, 60), new(100, 100)],
            [new(0, 100), new(25, 70), new(50, 20), new(75, 20), new(100, 0)]);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, "position", "20", TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Stopped);

        Assert.False(await coordinator.HandleCommandAsync(100, "position", "10", TestContext.Current.CancellationToken));
        Assert.True(coordinator.GetState(100)!.TravelCoordinateAmbiguous);
        var persisted = await new PositionStateStore(directory.Path, NullLogger.Instance).LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0.5, persisted.Devices[100].TravelCoordinate);
        Assert.Equal(CoverMotionState.Opening, persisted.Devices[100].TravelCoordinateDirection);
        Assert.True(persisted.Devices[100].TravelCoordinateAmbiguous);

        Assert.True(await coordinator.HandleCommandAsync(100, "position", "40", TestContext.Current.CancellationToken));
        Assert.Equal(["Up", "Stop", "Up"], session.Commands.Select(x => x.Command).ToArray());
    }

    [Fact]
    public async Task NonlinearHardwareEndstopStillObservesFullTravelAndSendsNoAutomaticStop()
    {
        using var directory = new TemporaryDirectory();
        WritePiecewiseMap(directory.Path, 100, 10, 12,
            [new(0, 0), new(50, 20), new(75, 60), new(100, 100)],
            [new(0, 100), new(25, 80), new(50, 40), new(100, 0)], "HardwareEndstop", margin: 1);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 20, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Open", TestContext.Current.CancellationToken));

        time.Advance(TimeSpan.FromSeconds(10.9));
        Assert.Equal(CoverMotionState.Opening, coordinator.GetState(100)!.Motion);
        time.Advance(TimeSpan.FromMilliseconds(100));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Open);

        Assert.Equal(100, coordinator.GetState(100)!.Position);
        Assert.Equal(CoverPositionConfidence.Estimated, coordinator.GetState(100)!.Confidence);
        Assert.Equal(["Up"], session.Commands.Select(x => x.Command).ToArray());
    }

    [Fact]
    public async Task ConcurrentHeterogeneousCoversKeepIndependentTravelAndLatencyModels()
    {
        using var directory = new TemporaryDirectory();
        var settings = new (int Id, double Open, double Close, int StartDelay, string Strategy)[]
        {
            (100, 10, 14, 500, "HardwareEndstop"),
            (101, 20, 22, 1_000, "TimedStop"),
            (102, 8, 11, 0, "HardwareEndstop"),
            (103, 12, 16, 2_000, "TimedStop"),
            (104, 25, 30, 250, "HardwareEndstop")
        };
        var entries = new JArray(settings.Select(item => new JObject
        {
            ["Id"] = item.Id,
            ["Type"] = "cover",
            ["PositionTracking"] = new JObject
            {
                ["Mode"] = "Timed",
                ["OpenDurationSeconds"] = item.Open,
                ["CloseDurationSeconds"] = item.Close,
                ["EndstopMarginSeconds"] = 0,
                ["UpdateIntervalMilliseconds"] = 500,
                ["EndpointStrategy"] = item.Strategy,
                ["OpenStartDelayMilliseconds"] = item.StartDelay
            }
        }));
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile), entries.ToString());

        var time = new ManualTimeProvider();
        var session = new FakeCoverSession(settings.Select(x => x.Id));
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.All(await Task.WhenAll(settings.Select(item =>
            coordinator.CorrectPositionAsync(item.Id, 0, TestContext.Current.CancellationToken))), Assert.True);
        Assert.All(await Task.WhenAll(settings.Select(item =>
            coordinator.HandleCommandAsync(item.Id, null, "Up", TestContext.Current.CancellationToken))), Assert.True);

        time.Advance(TimeSpan.FromSeconds(2));

        var expectedPositions = new[] { 15d, 5d, 25d, 0d, 7d };
        for (var index = 0; index < settings.Length; index++)
            Assert.Equal(expectedPositions[index], coordinator.GetState(settings[index].Id)!.Position!.Value, precision: 6);
        Assert.All(settings, item => Assert.Equal(CoverPositionConfidence.Estimated, coordinator.GetState(item.Id)!.Confidence));
        Assert.Equal(5, session.Commands.Count(x => x.Command == "Up"));
    }

    [Fact]
    public async Task TargetChangeExtendsTheSameMovementWithoutAnObsoleteScheduledStop()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 20);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));

        Assert.True(await coordinator.HandleCommandAsync(100, "position", "20", TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, "position", "20", TestContext.Current.CancellationToken));
        Assert.Single(session.Commands);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await coordinator.HandleCommandAsync(100, "position", "80", TestContext.Current.CancellationToken));

        time.Advance(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Opening);
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");
        Assert.Equal(30, coordinator.GetState(100)!.Position);

        time.Advance(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => session.Commands.Any(x => x.Command == "Stop"));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Stopped);
        Assert.Equal(CoverMotionState.Stopped, coordinator.GetState(100)!.Motion);
        Assert.Equal(80, coordinator.GetState(100)!.Position);

        Assert.True(await coordinator.HandleCommandAsync(100, "position", "90", TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => session.Commands.Count(x => x.Command == "Stop") == 2);
        Assert.Equal(90, coordinator.GetState(100)!.Position);
    }

    [Fact]
    public async Task ReversalStartsFromTheCurrentEstimateAndUsesClosingTravelTime()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 20);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 20, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(40, coordinator.GetState(100)!.Position);
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Down", TestContext.Current.CancellationToken));
        Assert.Equal(CoverMotionState.Closing, coordinator.GetState(100)!.Motion);
        Assert.Equal(40, coordinator.GetState(100)!.Position);

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(30, coordinator.GetState(100)!.Position);
        Assert.Equal(["Up", "Down"], session.Commands.Select(x => x.Command).ToArray());
    }

    [Fact]
    public async Task StartDelayPausesEstimationAndStopLatencyUsesActualStopCompletion()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 12,
            openStartDelayMilliseconds: 1_000, stopDelayMilliseconds: 1_000);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100])
        {
            SendHandler = (deviceId, kind, command, _) =>
            {
                if (command == "Stop") time.Advance(TimeSpan.FromSeconds(2));
                return Task.FromResult(true);
            }
        };
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, "position", "50", TestContext.Current.CancellationToken));

        time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(0, coordinator.GetState(100)!.Position);
        time.Advance(TimeSpan.FromMilliseconds(1_001));
        Assert.Equal(10, coordinator.GetState(100)!.Position);
        time.Advance(TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Stopped);

        Assert.Equal(70, coordinator.GetState(100)!.Position);
        Assert.Equal(0, coordinator.GetState(100)!.StopDeadlineLatenessMilliseconds);
        Assert.Contains(session.Commands, x => x.Command == "Stop");
    }

    [Fact]
    public async Task HardwareEndstopObservationIncludesConfiguredStartupDelayAndSendsNoStop()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 3, endpointStrategy: "HardwareEndstop",
            openStartDelayMilliseconds: 2_000);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(await coordinator.HandleCommandAsync(100, null, "Open", TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(CoverMotionState.Opening, coordinator.GetState(100)!.Motion);
        Assert.Null(coordinator.GetState(100)!.Position);
        time.Advance(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Open);
        Assert.Equal(100, coordinator.GetState(100)!.Position);
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");
    }

    [Fact]
    public async Task ManualStopCancelsAnUntransmittedQueuedMovementAndTransmitsStop()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], endpointStrategy: "HardwareEndstop");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new FakeCoverSession([100])
        {
            SendHandler = async (_, _, command, token) =>
            {
                if (command == "Up")
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return true;
            }
        };
        await using var coordinator = CreateCoordinator(directory.Path, session, new ManualTimeProvider());
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(await coordinator.HandleCommandAsync(100, null, "Open", TestContext.Current.CancellationToken));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal("Queued", coordinator.GetState(100)!.CommandDispatchState);

        Assert.True(await coordinator.HandleCommandAsync(100, null, "Stop", TestContext.Current.CancellationToken));

        Assert.Equal(["Up", "Stop"], session.Commands.Select(x => x.Command).ToArray());
        Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
        Assert.Equal(CoverPositionConfidence.Uncertain, coordinator.GetState(100)!.Confidence);
    }

    [Fact]
    public async Task RequestCancellationAfterTransmissionDoesNotCancelMovementTrackingOrScheduledStop()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 1, closeSeconds: 1);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));

        using var request = new CancellationTokenSource();
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Open", request.Token));
        request.Cancel();
        Assert.Equal(CoverMotionState.Opening, coordinator.GetState(100)!.Motion);

        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => session.Commands.Any(x => x.Command == "Stop"));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Open);
        Assert.Equal(["Up", "Stop"], session.Commands.Select(x => x.Command).ToArray());
        Assert.Equal(CoverPositionConfidence.Estimated, coordinator.GetState(100)!.Confidence);
    }

    [Fact]
    public async Task TargetAtTheCurrentEstimateDoesNotStartUnnecessaryMovement()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100]);
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, new ManualTimeProvider());
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 50, TestContext.Current.CancellationToken));

        Assert.True(await coordinator.HandleCommandAsync(100, "position", "50", TestContext.Current.CancellationToken));

        Assert.Empty(session.Commands);
        Assert.Equal(50, coordinator.GetState(100)!.Position);
        Assert.Equal(CoverMotionState.Stopped, coordinator.GetState(100)!.Motion);
    }

    [Fact]
    public async Task ConcurrentCommandsForOneCoverAreSerializedAndEachNewDirectionSupersedesThePriorTimer()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100]);
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, new ManualTimeProvider());
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 50, TestContext.Current.CancellationToken));

        var commands = new[] { "Up", "Down", "Up" }
            .Select(command => coordinator.HandleCommandAsync(100, null, command, TestContext.Current.CancellationToken));
        Assert.All(await Task.WhenAll(commands), Assert.True);

        Assert.Equal(3, session.Commands.Count);
        Assert.True(new[] { CoverMotionState.Opening, CoverMotionState.Closing }.Contains(coordinator.GetState(100)!.Motion));
        Assert.All(session.Commands, command => Assert.True(new[] { "Up", "Down" }.Contains(command.Command)));
    }

    [Fact]
    public async Task UnknownPositionAllowsEndpointMotionAndEndstopCalibrationRemainsEstimated()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 1, closeSeconds: 1);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));
        Assert.Null(coordinator.GetState(100)!.Position);
        Assert.Equal(CoverMotionState.Opening, coordinator.GetState(100)!.Motion);
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => session.Commands.Any(x => x.Command == "Stop"));
        Assert.Equal(100, coordinator.GetState(100)!.Position);
        Assert.Equal(CoverPositionConfidence.Estimated, coordinator.GetState(100)!.Confidence);

        Assert.True(await coordinator.CalibrateToEndstopAsync(100, CoverEndpoint.Closed, TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => session.Commands.Count(x => x.Command == "Stop") == 2);
        Assert.Equal(0, coordinator.GetState(100)!.Position);
        Assert.Equal(CoverPositionConfidence.Estimated, coordinator.GetState(100)!.Confidence);
        Assert.Equal(time.GetUtcNow(), coordinator.GetState(100)!.LastEndstopCalibration);
    }

    [Fact]
    public async Task DisconnectDuringCalibrationClearsTheInProgressDiagnostic()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100]);
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, new ManualTimeProvider());
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(await coordinator.CalibrateToEndstopAsync(100, CoverEndpoint.Open, TestContext.Current.CancellationToken));
        Assert.StartsWith("Endstop calibration", coordinator.GetState(100)!.Diagnostic);

        session.SetReady(false);

        var state = coordinator.GetState(100)!;
        Assert.Equal(CoverMotionState.Uncertain, state.Motion);
        Assert.False(state.Diagnostic?.StartsWith("Endstop calibration", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Contains("disconnected", state.Diagnostic);
    }

    [Fact]
    public async Task FailedScheduledStopLeavesPositionUncertain()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 1, closeSeconds: 1);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100])
        {
            SendHandler = (_, _, command, _) => Task.FromResult(command != "Stop")
        };
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));

        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => session.Commands.Any(x => x.Command == "Stop"));

        Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
        Assert.Equal(CoverPositionConfidence.Uncertain, coordinator.GetState(100)!.Confidence);
        Assert.Contains("may have continued", coordinator.GetState(100)!.Diagnostic);
    }

    [Fact]
    public async Task ShutdownSendsBestEffortStopForActiveMotionAndPersistsUncertainty()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], endpointStrategy: "HardwareEndstop");
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 30, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));

        await coordinator.StopAsync(TestContext.Current.CancellationToken);

        Assert.Contains(session.Commands, x => x.Command == "Stop");
        Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
        var loaded = await new PositionStateStore(directory.Path, NullLogger.Instance).LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(CoverMotionState.Uncertain, loaded.Devices[100].Motion);
    }

    [Fact]
    public async Task MissingMotorCommandsProduceAnActionableDiagnosticAndNoCommandIsSent()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100]);
        var session = new FakeCoverSession([100], supportsRequiredCommands: false);
        await using var coordinator = CreateCoordinator(directory.Path, session, new ManualTimeProvider());
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(coordinator.IsTimedCover(100));
        Assert.Contains("Up, Down, and Stop", coordinator.GetConfigurationError(100));
        Assert.False(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));
        Assert.Empty(session.Commands);
    }

    [Fact]
    public async Task UserStopAndSmartFriendsDisconnectLeaveAnUncertainEstimateWithoutReplayingMovement()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100]);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Stop", TestContext.Current.CancellationToken));
        Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
        Assert.Contains(session.Commands, x => x.Command == "Stop");

        Assert.True(await coordinator.CorrectPositionAsync(100, 35, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Down", TestContext.Current.CancellationToken));
        session.SetReady(false);
        Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
        var commandCountAfterDisconnect = session.Commands.Count;

        session.SetReady(true);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Equal(commandCountAfterDisconnect, session.Commands.Count);
        Assert.Equal(CoverPositionConfidence.Uncertain, coordinator.GetState(100)!.Confidence);
    }

    [Fact]
    public async Task FailedMovementCommandIsPersistedAsUncertainAndIntermediateMovesRequireKnownPosition()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100]);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100])
        {
            SendHandler = (_, _, _, _) => Task.FromResult(false)
        };
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        Assert.False(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));
        Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
        Assert.False(await coordinator.HandleCommandAsync(100, "position", "40", TestContext.Current.CancellationToken));

        var loaded = await new PositionStateStore(directory.Path, NullLogger.Instance).LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(CoverMotionState.Uncertain, loaded.Devices[100].Motion);
    }

    [Fact]
    public async Task StartupMarksPersistedMovementUncertainAndNeverResumesIt()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100]);
        var settings = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values).TimedSettings!;
        var store = new PositionStateStore(directory.Path, NullLogger.Instance);
        await store.SaveAsync(100,
            new PersistedCoverState(22, CoverMotionState.Opening, CoverPositionConfidence.Estimated, 80,
                null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            settings.ConfigurationFingerprint, TestContext.Current.CancellationToken);
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, new ManualTimeProvider());

        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
        Assert.Equal(CoverPositionConfidence.Uncertain, coordinator.GetState(100)!.Confidence);
        Assert.Equal(DateTimeOffset.UnixEpoch, coordinator.GetState(100)!.LastEndstopCalibration);
        Assert.Empty(session.Commands);
        Assert.False(await coordinator.HandleCommandAsync(100, "position", "50", TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));
        Assert.Single(session.Commands);
    }

    [Fact]
    public async Task StationaryPositionRestoresWithoutSendingAnUnsolicitedCommand()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100]);
        var settings = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values).TimedSettings!;
        await new PositionStateStore(directory.Path, NullLogger.Instance).SaveAsync(100,
            new PersistedCoverState(42.25, CoverMotionState.Stopped, CoverPositionConfidence.Estimated,
                null, null, null, DateTimeOffset.UnixEpoch),
            settings.ConfigurationFingerprint, TestContext.Current.CancellationToken);
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, new ManualTimeProvider());

        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        var restored = coordinator.GetState(100)!;
        Assert.Equal(42.25, restored.Position);
        Assert.Equal(CoverMotionState.Stopped, restored.Motion);
        Assert.Equal(CoverPositionConfidence.Estimated, restored.Confidence);
        Assert.Empty(session.Commands);
    }

    [Fact]
    public async Task ChangingTrackingModeAwayAndBackInvalidatesTheSavedPosition()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 12);
        var timedSettings = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values).TimedSettings!;
        await new PositionStateStore(directory.Path, NullLogger.Instance).SaveAsync(100,
            new PersistedCoverState(50, CoverMotionState.Stopped, CoverPositionConfidence.Estimated,
                null, null, null, DateTimeOffset.UnixEpoch),
            timedSettings.ConfigurationFingerprint, TestContext.Current.CancellationToken);
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile),
            "[{\"Id\":100,\"Type\":\"cover\",\"PositionTracking\":{\"Mode\":\"Native\"}}]");

        var nativeSession = new FakeCoverSession([100]);
        await using (var nativeCoordinator = CreateCoordinator(directory.Path, nativeSession, new ManualTimeProvider()))
        {
            await nativeCoordinator.StartAsync(TestContext.Current.CancellationToken);
            Assert.False(nativeCoordinator.IsTimedCover(100));
            Assert.Empty(nativeSession.Commands);
        }

        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 12);
        var timedSession = new FakeCoverSession([100]);
        await using var restoredCoordinator = CreateCoordinator(directory.Path, timedSession, new ManualTimeProvider());
        await restoredCoordinator.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(CoverMotionState.Uncertain, restoredCoordinator.GetState(100)!.Motion);
        Assert.Equal(CoverPositionConfidence.Uncertain, restoredCoordinator.GetState(100)!.Confidence);
        Assert.Empty(timedSession.Commands);
    }

    [Fact]
    public async Task ChangedTravelCalibrationInvalidatesTheEstimateAndOldEndstopTimestamp()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 12);
        var oldSettings = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values).TimedSettings!;
        var store = new PositionStateStore(directory.Path, NullLogger.Instance);
        await store.SaveAsync(100,
            new PersistedCoverState(50, CoverMotionState.Stopped, CoverPositionConfidence.Estimated,
                null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            oldSettings.ConfigurationFingerprint, TestContext.Current.CancellationToken);

        WriteMap(directory.Path, [100], openSeconds: 11, closeSeconds: 12);
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, new ManualTimeProvider());
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(CoverPositionConfidence.Uncertain, coordinator.GetState(100)!.Confidence);
        Assert.Null(coordinator.GetState(100)!.LastEndstopCalibration);
        var saved = await new PositionStateStore(directory.Path, NullLogger.Instance).LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(CoverMotionState.Uncertain, saved.Devices[100].Motion);
        Assert.Null(saved.Devices[100].LastEndstopCalibration);
    }

    [Fact]
    public async Task RepeatedExternalMotorNotificationsDoNotCreateRepeatedStateChanges()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100]);
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, new ManualTimeProvider());
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        var changes = System.Threading.Channels.Channel.CreateUnbounded<TimedCoverSnapshot>();
        coordinator.StateChanged += (_, state) => changes.Writer.TryWrite(state);

        session.PublishDeviceUpdate(100, 1L, counter: 1, valueTimestamp: 10);
        var firstChange = await changes.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Contains("external Up", firstChange.Diagnostic);
        session.PublishDeviceUpdate(100, 1L, counter: 1, valueTimestamp: 10);
        session.PublishDeviceUpdate(100, 2L, counter: 2, valueTimestamp: 11);
        var secondChange = await changes.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        Assert.Contains("external Down", secondChange.Diagnostic);
        Assert.False(changes.Reader.TryRead(out _));
        Assert.Empty(session.Commands);
    }

    [Fact]
    public async Task OutOfOrderSmartFriendsUpdatesDoNotOverrideNewerCorrections()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100]);
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, new ManualTimeProvider());
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 50, TestContext.Current.CancellationToken));

        session.PublishDeviceUpdate(100, 1L, counter: 1, valueTimestamp: 20);
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Uncertain);
        Assert.True(await coordinator.CorrectPositionAsync(100, 50, TestContext.Current.CancellationToken));
        var changes = System.Threading.Channels.Channel.CreateUnbounded<TimedCoverSnapshot>();
        coordinator.StateChanged += (_, state) => changes.Writer.TryWrite(state);

        session.PublishDeviceUpdate(100, 2L, counter: 2, valueTimestamp: 19);
        session.PublishDeviceUpdate(100, 1L, counter: 3, valueTimestamp: 21);
        var acceptedUpdate = await changes.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        Assert.Contains("external Up", acceptedUpdate.Diagnostic);
        Assert.False(changes.Reader.TryRead(out _));
        Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
    }

    [Fact]
    public async Task HardwareEndstopUsesFullTravelAndCompletesWithoutAutomaticStop()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 12,
            endpointStrategy: "HardwareEndstop", endstopMarginSeconds: 1);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 40, TestContext.Current.CancellationToken));

        Assert.True(await coordinator.HandleCommandAsync(100, null, "Open", TestContext.Current.CancellationToken));
        Assert.Equal(["Up"], session.Commands.Select(x => x.Command));
        Assert.Equal(100, coordinator.GetState(100)!.TargetPosition);

        time.Advance(TimeSpan.FromSeconds(10.99));
        await WaitUntilAsync(() => coordinator.GetState(100)!.LastUpdated == time.GetUtcNow());
        Assert.Equal(CoverMotionState.Opening, coordinator.GetState(100)!.Motion);
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");
        time.Advance(TimeSpan.FromMilliseconds(10));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Open);

        var opened = coordinator.GetState(100)!;
        Assert.Equal(100, opened.Position);
        Assert.Equal(CoverPositionConfidence.Estimated, opened.Confidence);
        Assert.Null(opened.TargetPosition);
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Close", TestContext.Current.CancellationToken));
        Assert.Equal(["Up", "Down"], session.Commands.Select(x => x.Command));
        time.Advance(TimeSpan.FromSeconds(13));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Closed);

        var closed = coordinator.GetState(100)!;
        Assert.Equal(0, closed.Position);
        Assert.Equal(CoverPositionConfidence.Estimated, closed.Confidence);
        Assert.Null(closed.TargetPosition);
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");
        Assert.True(await coordinator.CorrectPositionAsync(100, 50, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Close", TestContext.Current.CancellationToken));
        Assert.Equal(CoverMotionState.Closing, coordinator.GetState(100)!.Motion);
        time.Advance(TimeSpan.FromSeconds(13));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Closed);
        Assert.Equal(0, coordinator.GetState(100)!.Position);
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");
        var stateStore = new PositionStateStore(directory.Path, NullLogger.Instance);
        CoverStateLoadResult persisted = await stateStore.LoadAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(async () =>
        {
            persisted = await stateStore.LoadAsync(TestContext.Current.CancellationToken);
            return persisted.Devices.TryGetValue(100, out var saved) && saved.Motion == CoverMotionState.Closed;
        });
        Assert.Equal(CoverMotionState.Closed, persisted.Devices[100].Motion);
        Assert.Equal(CoverPositionConfidence.Estimated, persisted.Devices[100].Confidence);
        Assert.Null(persisted.Devices[100].TargetPosition);
    }

    [Fact]
    public async Task HardwareEndstopReferencesStationaryEndpointsAndAppliesToPositionAndCalibrationCommands()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 2, closeSeconds: 3,
            endpointStrategy: "HardwareEndstop", endstopMarginSeconds: 1);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 100, TestContext.Current.CancellationToken));

        Assert.True(await coordinator.HandleCommandAsync(100, "position", "100", TestContext.Current.CancellationToken));
        Assert.True(await coordinator.CalibrateToEndstopAsync(100, CoverEndpoint.Open, TestContext.Current.CancellationToken));
        Assert.Equal(["Up", "Up"], session.Commands.Select(x => x.Command));
        time.Advance(TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Open
            && coordinator.GetState(100)!.LastEndstopCalibration != null);
        Assert.Equal(CoverPositionConfidence.Estimated, coordinator.GetState(100)!.Confidence);

        Assert.True(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));
        Assert.Equal(["Up", "Up", "Up"], session.Commands.Select(x => x.Command));
        Assert.Equal(CoverMotionState.Opening, coordinator.GetState(100)!.Motion);
        time.Advance(TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Open);

        Assert.True(await coordinator.HandleCommandAsync(100, "position", "0", TestContext.Current.CancellationToken));
        Assert.Equal(["Up", "Up", "Up", "Down"], session.Commands.Select(x => x.Command));
        time.Advance(TimeSpan.FromSeconds(4));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Closed);
        Assert.Equal(0, coordinator.GetState(100)!.Position);
        var priorCalibration = coordinator.GetState(100)!.LastEndstopCalibration;
        Assert.True(await coordinator.CalibrateToEndstopAsync(100, CoverEndpoint.Closed, TestContext.Current.CancellationToken));
        Assert.Equal(["Up", "Up", "Up", "Down", "Down"], session.Commands.Select(x => x.Command));
        time.Advance(TimeSpan.FromSeconds(4));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Closed
            && coordinator.GetState(100)!.LastEndstopCalibration is DateTimeOffset calibration
            && (priorCalibration == null || calibration > priorCalibration.Value));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Down", TestContext.Current.CancellationToken));
        Assert.Equal(["Up", "Up", "Up", "Down", "Down", "Down"], session.Commands.Select(x => x.Command));
        time.Advance(TimeSpan.FromSeconds(4));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Closed);
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");
    }

    [Fact]
    public async Task HardwareEndpointFromUnknownAndUncertainPositionsDoesNotInventAStartingEstimate()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100, 101], openSeconds: 2, closeSeconds: 3,
            endpointStrategy: "HardwareEndstop", endstopMarginSeconds: 1);
        var setting = new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path)[101].TimedSettings!;
        await new PositionStateStore(directory.Path, NullLogger.Instance).SaveAsync(101,
            new PersistedCoverState(55, CoverMotionState.Uncertain, CoverPositionConfidence.Uncertain,
                null, null, null, DateTimeOffset.UnixEpoch), setting.ConfigurationFingerprint,
            TestContext.Current.CancellationToken);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100, 101]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(await coordinator.HandleCommandAsync(100, null, "Open", TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(101, null, "Close", TestContext.Current.CancellationToken));
        Assert.Null(coordinator.GetState(100)!.Position);
        Assert.Null(coordinator.GetState(101)!.Position);
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");

        time.Advance(TimeSpan.FromSeconds(4));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Open
            && coordinator.GetState(101)!.Motion == CoverMotionState.Closed);
        Assert.Equal((100d, CoverPositionConfidence.Estimated),
            (coordinator.GetState(100)!.Position, coordinator.GetState(100)!.Confidence));
        Assert.Equal((0d, CoverPositionConfidence.Estimated),
            (coordinator.GetState(101)!.Position, coordinator.GetState(101)!.Confidence));
        Assert.Equal(["Up", "Down"], session.Commands.Select(x => x.Command));
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");
    }

    [Fact]
    public async Task SwitchingBetweenHardwareEndpointsAndIntermediateTargetsChangesTerminationPolicy()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 12,
            endpointStrategy: "HardwareEndstop");
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));

        Assert.True(await coordinator.HandleCommandAsync(100, "position", "40", TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Open", TestContext.Current.CancellationToken));
        Assert.Equal(["Up", "Up"], session.Commands.Select(x => x.Command));
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");
        time.Advance(TimeSpan.FromSeconds(7));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Open);
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");

        Assert.True(await coordinator.CorrectPositionAsync(100, 0, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Open", TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(await coordinator.HandleCommandAsync(100, "position", "80", TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => session.Commands.Count(x => x.Command == "Stop") == 1);
        Assert.Equal(CoverMotionState.Stopped, coordinator.GetState(100)!.Motion);
        Assert.Equal(80, coordinator.GetState(100)!.Position);
    }

    [Fact]
    public async Task HardwareObservationStartsAfterSuccessfulTransmissionAndInProgressStateIsPersistedFirst()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 12,
            endpointStrategy: "HardwareEndstop", endstopMarginSeconds: 1);
        var time = new ManualTimeProvider();
        var persistedBeforeSend = false;
        var session = new FakeCoverSession([100])
        {
            SendHandler = (_, _, command, _) =>
            {
                if (command == "Up")
                {
                    var state = Newtonsoft.Json.Linq.JObject.Parse(
                        File.ReadAllText(Path.Combine(directory.Path, PositionStateStore.FileName)));
                    persistedBeforeSend = state["Devices"]!["100"]!.Value<string>("Movement") == "Opening"
                        && state["Devices"]!["100"]!.Value<double?>("TargetPosition") == 100;
                    time.Advance(TimeSpan.FromSeconds(8));
                }
                return Task.FromResult(true);
            }
        };
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 25, TestContext.Current.CancellationToken));

        Assert.True(await coordinator.HandleCommandAsync(100, null, "Open", TestContext.Current.CancellationToken));
        Assert.True(persistedBeforeSend);
        Assert.Equal(25, coordinator.GetState(100)!.Position);
        time.Advance(TimeSpan.FromSeconds(10.99));
        await WaitUntilAsync(() => coordinator.GetState(100)!.LastUpdated == time.GetUtcNow());
        Assert.Equal(CoverMotionState.Opening, coordinator.GetState(100)!.Motion);
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");
        time.Advance(TimeSpan.FromMilliseconds(10));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Open);
        Assert.Equal(["Up"], session.Commands.Select(x => x.Command));
    }

    [Fact]
    public async Task ManualStopIsTransmittedDuringAndAfterHardwareEndpointObservation()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 2, closeSeconds: 3,
            endpointStrategy: "HardwareEndstop", endstopMarginSeconds: 1);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Stop", TestContext.Current.CancellationToken));
        Assert.Equal(["Up", "Stop"], session.Commands.Select(x => x.Command));
        Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(session.Commands.Skip(2), x => x.Command == "Stop");

        Assert.True(await coordinator.CorrectPositionAsync(100, 100, TestContext.Current.CancellationToken));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Open", TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Open);
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Stop", TestContext.Current.CancellationToken));
        Assert.Equal(["Up", "Stop", "Up", "Stop"], session.Commands.Select(x => x.Command));
        Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
    }

    [Fact]
    public async Task HardwareEndpointDirectionReversalsSupersedeThePriorObservation()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 2, closeSeconds: 3,
            endpointStrategy: "HardwareEndstop", endstopMarginSeconds: 1);
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using var coordinator = CreateCoordinator(directory.Path, session, time);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 20, TestContext.Current.CancellationToken));

        Assert.True(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Down", TestContext.Current.CancellationToken));
        Assert.Equal(["Up", "Down"], session.Commands.Select(x => x.Command));
        time.Advance(TimeSpan.FromSeconds(4));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Closed);

        Assert.True(await coordinator.HandleCommandAsync(100, null, "Down", TestContext.Current.CancellationToken));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));
        Assert.Equal(["Up", "Down", "Down", "Up"], session.Commands.Select(x => x.Command));
        time.Advance(TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => coordinator.GetState(100)!.Motion == CoverMotionState.Open);
        Assert.DoesNotContain(session.Commands, x => x.Command == "Stop");
    }

    [Fact]
    public async Task HardwareEndpointTransmissionFailureAndAmbiguousCancellationRemainUncertain()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], endpointStrategy: "HardwareEndstop");
        var failedSession = new FakeCoverSession([100])
        {
            SendHandler = (_, _, _, _) => Task.FromResult(false)
        };
        await using (var failedCoordinator = CreateCoordinator(directory.Path, failedSession, new ManualTimeProvider()))
        {
            await failedCoordinator.StartAsync(TestContext.Current.CancellationToken);
            Assert.False(await failedCoordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));
            Assert.Equal(CoverMotionState.Uncertain, failedCoordinator.GetState(100)!.Motion);
            Assert.Null(failedCoordinator.GetState(100)!.Position);
            Assert.DoesNotContain(failedSession.Commands, x => x.Command == "Stop");
        }

        var enteredTransmission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelSession = new FakeCoverSession([100])
        {
            SendHandler = async (_, _, _, cancellationToken) =>
            {
                enteredTransmission.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return true;
            }
        };
        await using var cancelCoordinator = CreateCoordinator(directory.Path, cancelSession, new ManualTimeProvider());
        await cancelCoordinator.StartAsync(TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        var request = cancelCoordinator.HandleCommandAsync(100, null, "Down", cancellation.Token);
        Assert.True(await request);
        await enteredTransmission.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await WaitUntilAsync(() => cancelCoordinator.GetState(100)!.Motion == CoverMotionState.Uncertain);

        Assert.Equal(CoverMotionState.Uncertain, cancelCoordinator.GetState(100)!.Motion);
        Assert.Null(cancelCoordinator.GetState(100)!.Position);
        Assert.Equal(["Down"], cancelSession.Commands.Select(x => x.Command));
        Assert.DoesNotContain(cancelSession.Commands, x => x.Command == "Stop");
    }

    [Fact]
    public async Task HardwareSessionLossAndRestartDoNotCompleteOrReplayAnInterruptedEndpoint()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], endpointStrategy: "HardwareEndstop");
        var time = new ManualTimeProvider();
        var session = new FakeCoverSession([100]);
        await using (var coordinator = CreateCoordinator(directory.Path, session, time))
        {
            await coordinator.StartAsync(TestContext.Current.CancellationToken);
            Assert.True(await coordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));
            time.Advance(TimeSpan.FromSeconds(2));
            session.SetReady(false);
            Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
            Assert.Contains("hardware-endstop observation", coordinator.GetState(100)!.Diagnostic);
            session.SetReady(true);
            time.Advance(TimeSpan.FromSeconds(20));
            Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
            Assert.Equal(["Up"], session.Commands.Select(x => x.Command));
        }

        var restartedSession = new FakeCoverSession([100]);
        await using var restarted = CreateCoordinator(directory.Path, restartedSession, new ManualTimeProvider());
        await restarted.StartAsync(TestContext.Current.CancellationToken);
        Assert.Equal(CoverMotionState.Uncertain, restarted.GetState(100)!.Motion);
        Assert.Equal(CoverPositionConfidence.Uncertain, restarted.GetState(100)!.Confidence);
        Assert.Empty(restartedSession.Commands);
    }

    [Fact]
    public async Task HardwareEndpointPersistenceFailuresPreventTransmissionOrLeaveCompletionUncertain()
    {
        using var beforeDirectory = new TemporaryDirectory();
        WriteMap(beforeDirectory.Path, [100], endpointStrategy: "HardwareEndstop");
        var beforeSession = new FakeCoverSession([100]);
        await using (var beforeCoordinator = CreateCoordinator(beforeDirectory.Path, beforeSession, new ManualTimeProvider()))
        {
            await beforeCoordinator.StartAsync(TestContext.Current.CancellationToken);
            var positionFile = Path.Combine(beforeDirectory.Path, PositionStateStore.FileName);
            File.Delete(positionFile);
            Directory.CreateDirectory(positionFile);

            Assert.False(await beforeCoordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));
            Assert.Empty(beforeSession.Commands);
            Assert.Equal(CoverMotionState.Unknown, beforeCoordinator.GetState(100)!.Motion);
        }

        using var completionDirectory = new TemporaryDirectory();
        WriteMap(completionDirectory.Path, [100], openSeconds: 1, endpointStrategy: "HardwareEndstop");
        var completionTime = new ManualTimeProvider();
        var completionSession = new FakeCoverSession([100]);
        await using var completionCoordinator = CreateCoordinator(completionDirectory.Path, completionSession, completionTime);
        await completionCoordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await completionCoordinator.HandleCommandAsync(100, null, "Up", TestContext.Current.CancellationToken));
        var completedPath = Path.Combine(completionDirectory.Path, PositionStateStore.FileName);
        File.Delete(completedPath);
        Directory.CreateDirectory(completedPath);

        completionTime.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => completionCoordinator.GetState(100)!.Motion == CoverMotionState.Uncertain);
        Assert.Equal(CoverPositionConfidence.Uncertain, completionCoordinator.GetState(100)!.Confidence);
        Assert.Equal(["Up", "Stop"], completionSession.Commands.Select(x => x.Command));
    }

    [Fact]
    public async Task ChangingEndpointStrategyInvalidatesEstimatesButLegacyTimedStopFingerprintRemainsCompatible()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 12);
        var priorSettings = new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path)[100].TimedSettings!;
        await new PositionStateStore(directory.Path, NullLogger.Instance).SaveAsync(100,
            new PersistedCoverState(65, CoverMotionState.Stopped, CoverPositionConfidence.Estimated,
                null, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch), priorSettings.ConfigurationFingerprint,
            TestContext.Current.CancellationToken);

        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 12, endpointStrategy: "HardwareEndstop");
        var hardwareCoordinator = CreateCoordinator(directory.Path, new FakeCoverSession([100]), new ManualTimeProvider());
        await using (hardwareCoordinator)
        {
            await hardwareCoordinator.StartAsync(TestContext.Current.CancellationToken);
            Assert.Equal(CoverMotionState.Uncertain, hardwareCoordinator.GetState(100)!.Motion);
            Assert.Equal(CoverPositionConfidence.Uncertain, hardwareCoordinator.GetState(100)!.Confidence);
            Assert.Null(hardwareCoordinator.GetState(100)!.LastEndstopCalibration);
        }

        using var legacyDirectory = new TemporaryDirectory();
        WriteMap(legacyDirectory.Path, [100], openSeconds: 10, closeSeconds: 12);
        var legacySettings = new CoverConfigurationLoader(NullLogger.Instance).Load(legacyDirectory.Path)[100].TimedSettings!;
        await new PositionStateStore(legacyDirectory.Path, NullLogger.Instance).SaveAsync(100,
            new PersistedCoverState(65, CoverMotionState.Stopped, CoverPositionConfidence.Estimated,
                null, null, null, DateTimeOffset.UnixEpoch), legacySettings.ConfigurationFingerprint,
            TestContext.Current.CancellationToken);
        WriteMap(legacyDirectory.Path, [100], openSeconds: 10, closeSeconds: 12, endpointStrategy: "TimedStop");
        await using var legacyCoordinator = CreateCoordinator(legacyDirectory.Path, new FakeCoverSession([100]), new ManualTimeProvider());
        await legacyCoordinator.StartAsync(TestContext.Current.CancellationToken);
        Assert.Equal(65, legacyCoordinator.GetState(100)!.Position);
        Assert.Equal(CoverPositionConfidence.Estimated, legacyCoordinator.GetState(100)!.Confidence);
    }

    [Fact]
    public async Task ChangingNonzeroLatencySettingsInvalidatesSavedPositionEstimates()
    {
        using var directory = new TemporaryDirectory();
        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 12);
        var priorSettings = new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path)[100].TimedSettings!;
        await new PositionStateStore(directory.Path, NullLogger.Instance).SaveAsync(100,
            new PersistedCoverState(65, CoverMotionState.Stopped, CoverPositionConfidence.Estimated,
                null, null, null, DateTimeOffset.UnixEpoch), priorSettings.ConfigurationFingerprint,
            TestContext.Current.CancellationToken);

        WriteMap(directory.Path, [100], openSeconds: 10, closeSeconds: 12,
            openStartDelayMilliseconds: 300, stopDelayMilliseconds: 150);
        await using var coordinator = CreateCoordinator(directory.Path, new FakeCoverSession([100]), new ManualTimeProvider());
        await coordinator.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(65, coordinator.GetState(100)!.Position);
        Assert.Equal(CoverMotionState.Uncertain, coordinator.GetState(100)!.Motion);
        Assert.Equal(CoverPositionConfidence.Uncertain, coordinator.GetState(100)!.Confidence);
    }

    private static TimedCoverCoordinator CreateCoordinator(string dataPath, FakeCoverSession session, TimeProvider time)
    {
        session.TimeProvider = time;
        return new TimedCoverCoordinator(session, new PositionStateStore(dataPath, NullLogger.Instance),
            new CoverConfigurationLoader(NullLogger.Instance), dataPath,
            NullLogger<TimedCoverCoordinator>.Instance, time);
    }

    private static void WriteMap(
        string dataPath,
        IEnumerable<int> ids,
        double openSeconds = 10,
        double closeSeconds = 12,
        string? endpointStrategy = null,
        double endstopMarginSeconds = 0,
        int openStartDelayMilliseconds = 0,
        int closeStartDelayMilliseconds = 0,
        int stopDelayMilliseconds = 0)
    {
        var entries = new JArray(ids.Select(id => new JObject
        {
            ["Id"] = id,
            ["Type"] = "cover",
            ["Class"] = "shutter",
            ["PositionTracking"] = new JObject
            {
                ["Mode"] = "Timed",
                ["OpenDurationSeconds"] = openSeconds,
                ["CloseDurationSeconds"] = closeSeconds,
                ["EndstopMarginSeconds"] = endstopMarginSeconds,
                ["UpdateIntervalMilliseconds"] = 500,
                ["OpenStartDelayMilliseconds"] = openStartDelayMilliseconds,
                ["CloseStartDelayMilliseconds"] = closeStartDelayMilliseconds,
                ["StopDelayMilliseconds"] = stopDelayMilliseconds
            }
        }));
        if (endpointStrategy != null)
        {
            foreach (var entry in entries)
                ((JObject)entry["PositionTracking"]!)["EndpointStrategy"] = endpointStrategy;
        }
        File.WriteAllText(Path.Combine(dataPath, CoverConfigurationLoader.DeviceMapFile), entries.ToString());
    }

    private static void WritePiecewiseMap(
        string dataPath,
        int deviceId,
        double openSeconds,
        double closeSeconds,
        IReadOnlyList<PositionCurvePoint> opening,
        IReadOnlyList<PositionCurvePoint> closing,
        string? endpointStrategy = null,
        double margin = 0,
        int openStartDelayMilliseconds = 0,
        int stopDelayMilliseconds = 0)
    {
        var tracking = new JObject
        {
            ["Mode"] = "Timed",
            ["OpenDurationSeconds"] = openSeconds,
            ["CloseDurationSeconds"] = closeSeconds,
            ["EndstopMarginSeconds"] = margin,
            ["UpdateIntervalMilliseconds"] = 500,
            ["OpenStartDelayMilliseconds"] = openStartDelayMilliseconds,
            ["StopDelayMilliseconds"] = stopDelayMilliseconds,
            ["PositionModel"] = "PiecewiseLinear",
            ["OpeningCurve"] = new JArray(opening.Select(point => new JObject
            {
                ["TimePercent"] = point.TimePercent,
                ["PositionPercent"] = point.PositionPercent
            })),
            ["ClosingCurve"] = new JArray(closing.Select(point => new JObject
            {
                ["TimePercent"] = point.TimePercent,
                ["PositionPercent"] = point.PositionPercent
            }))
        };
        if (endpointStrategy != null) tracking["EndpointStrategy"] = endpointStrategy;
        File.WriteAllText(Path.Combine(dataPath, CoverConfigurationLoader.DeviceMapFile), new JArray
        {
            new JObject { ["Id"] = deviceId, ["Type"] = "cover", ["PositionTracking"] = tracking }
        }.ToString());
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var timeout = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (!condition())
        {
            if (DateTime.UtcNow >= timeout) throw new TimeoutException("The expected timed-cover transition did not occur.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var timeout = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (!await condition())
        {
            if (DateTime.UtcNow >= timeout) throw new TimeoutException("The expected asynchronous state transition did not occur.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"cover-coordinator-{Guid.NewGuid():N}");
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}

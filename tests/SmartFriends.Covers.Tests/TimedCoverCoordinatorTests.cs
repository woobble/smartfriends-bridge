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
        WriteMap(directory.Path, [100]);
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

    private static TimedCoverCoordinator CreateCoordinator(string dataPath, FakeCoverSession session, TimeProvider time) =>
        new(session, new PositionStateStore(dataPath, NullLogger.Instance),
            new CoverConfigurationLoader(NullLogger.Instance), dataPath,
            NullLogger<TimedCoverCoordinator>.Instance, time);

    private static void WriteMap(string dataPath, IEnumerable<int> ids, double openSeconds = 10, double closeSeconds = 12)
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
                ["EndstopMarginSeconds"] = 0,
                ["UpdateIntervalMilliseconds"] = 500
            }
        }));
        File.WriteAllText(Path.Combine(dataPath, CoverConfigurationLoader.DeviceMapFile), entries.ToString());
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

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"cover-coordinator-{Guid.NewGuid():N}");
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}

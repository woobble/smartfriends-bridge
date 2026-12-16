using Microsoft.Extensions.Logging.Abstractions;
using SmartFriends.Covers.Models;
using SmartFriends.Covers.Persistence;
using Xunit;

namespace SmartFriends.Covers.Tests;

public sealed class PositionStateStoreTests
{
    [Fact]
    public async Task MissingFileStartsEmptyAndConcurrentWritesRoundTripEveryCover()
    {
        using var directory = new TemporaryDirectory();
        var store = new PositionStateStore(directory.Path, NullLogger.Instance);
        var missing = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Null(missing.Error);
        Assert.Empty(missing.Devices);

        var saves = Enumerable.Range(100, 25).Select(id => store.SaveAsync(id,
            new PersistedCoverState(id % 100, CoverMotionState.Stopped, CoverPositionConfidence.ManuallyCorrected,
                null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1), DateTimeOffset.UnixEpoch.AddDays(2)),
            $"fingerprint-{id}", TestContext.Current.CancellationToken));
        await Task.WhenAll(saves);

        var loaded = await new PositionStateStore(directory.Path, NullLogger.Instance).LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(25, loaded.Devices.Count);
        Assert.Equal(0, loaded.Devices[100].Position);
        Assert.Equal(CoverPositionConfidence.ManuallyCorrected, loaded.Devices[100].Confidence);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddDays(1), loaded.Devices[100].LastEndstopCalibration);
        Assert.Equal("fingerprint-124", loaded.ConfigurationFingerprints[124]);
    }

    [Fact]
    public async Task OptionalNonlinearTravelCoordinateRoundTripsWithoutChangingLegacyStateVersion()
    {
        using var directory = new TemporaryDirectory();
        var store = new PositionStateStore(directory.Path, NullLogger.Instance);
        await store.SaveAsync(100,
            new PersistedCoverState(10, CoverMotionState.Stopped, CoverPositionConfidence.Estimated,
                null, null, null, DateTimeOffset.UnixEpoch, 0.4, CoverMotionState.Opening),
            "piecewise-fingerprint", TestContext.Current.CancellationToken);
        await store.SaveAsync(101,
            new PersistedCoverState(10, CoverMotionState.Stopped, CoverPositionConfidence.ManuallyCorrected,
                null, DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch,
                TravelCoordinateAmbiguous: true),
            "piecewise-fingerprint", TestContext.Current.CancellationToken);
        await store.SaveAsync(102,
            new PersistedCoverState(10, CoverMotionState.Stopped, CoverPositionConfidence.Estimated,
                null, null, null, DateTimeOffset.UnixEpoch, 0.4, CoverMotionState.Opening,
                TravelCoordinateAmbiguous: true),
            "piecewise-fingerprint", TestContext.Current.CancellationToken);

        var loaded = await new PositionStateStore(directory.Path, NullLogger.Instance).LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0.4, loaded.Devices[100].TravelCoordinate);
        Assert.Equal(CoverMotionState.Opening, loaded.Devices[100].TravelCoordinateDirection);
        Assert.False(loaded.Devices[100].TravelCoordinateAmbiguous);
        Assert.Null(loaded.Devices[101].TravelCoordinate);
        Assert.True(loaded.Devices[101].TravelCoordinateAmbiguous);
        Assert.Equal(0.4, loaded.Devices[102].TravelCoordinate);
        Assert.Equal(CoverMotionState.Opening, loaded.Devices[102].TravelCoordinateDirection);
        Assert.True(loaded.Devices[102].TravelCoordinateAmbiguous);
        var document = Newtonsoft.Json.Linq.JObject.Parse(await File.ReadAllTextAsync(
            Path.Combine(directory.Path, PositionStateStore.FileName), TestContext.Current.CancellationToken));
        Assert.Equal(1, (int)document["Version"]!);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"Version\":1,\"Devices\":[],\"Configurations\":{}}")]
    [InlineData("{\"Version\":42,\"Devices\":{},\"Configurations\":{}}")]
    public async Task CorruptUnsupportedOrMalformedFilesArePreservedUntilAnExplicitOperatorAction(string contents)
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, PositionStateStore.FileName);
        await File.WriteAllTextAsync(path, contents, TestContext.Current.CancellationToken);
        var store = new PositionStateStore(directory.Path, NullLogger.Instance);

        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(loaded.Error);
        Assert.Empty(loaded.Devices);
        await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(100,
            new PersistedCoverState(50, CoverMotionState.Stopped, CoverPositionConfidence.Estimated,
                null, null, null, DateTimeOffset.UnixEpoch), "fingerprint", TestContext.Current.CancellationToken));
        Assert.Equal(contents, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));

        await store.SaveAsync(100,
            new PersistedCoverState(50, CoverMotionState.Stopped, CoverPositionConfidence.ManuallyCorrected,
                null, DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch),
            "fingerprint", TestContext.Current.CancellationToken, allowReplaceCorrupt: true);

        var backup = Assert.Single(Directory.GetFiles(directory.Path, "positions.json.unreadable-*.bak"));
        Assert.Equal(contents, await File.ReadAllTextAsync(backup, TestContext.Current.CancellationToken));
        var corrected = await new PositionStateStore(directory.Path, NullLogger.Instance).LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(50, corrected.Devices[100].Position);
    }

    [Fact]
    public async Task InvalidPerDeviceRecordSurvivesSavingAnotherCover()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, PositionStateStore.FileName);
        const string invalidRecord = "{\"Position\":101,\"Movement\":\"Stopped\",\"Confidence\":\"Estimated\",\"TargetPosition\":null,\"LastUpdated\":\"1970-01-01T00:00:00+00:00\"}";
        await File.WriteAllTextAsync(path,
            $"{{\"Version\":1,\"Devices\":{{\"100\":{invalidRecord}}},\"Configurations\":{{\"100\":\"old\"}}}}",
            TestContext.Current.CancellationToken);
        var store = new PositionStateStore(directory.Path, NullLogger.Instance);
        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Contains(100, loaded.InvalidDeviceIds);

        await store.SaveAsync(200,
            new PersistedCoverState(25, CoverMotionState.Stopped, CoverPositionConfidence.Estimated,
                null, null, null, DateTimeOffset.UnixEpoch), "new", TestContext.Current.CancellationToken);

        var saved = Newtonsoft.Json.Linq.JObject.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(101, (double)saved["Devices"]!["100"]!["Position"]!);
        Assert.Equal(25, (double)saved["Devices"]!["200"]!["Position"]!);
    }

    [Fact]
    public async Task StorageFailureDoesNotLeaveATemporaryPositionFileBehind()
    {
        using var directory = new TemporaryDirectory();
        var blockPath = Path.Combine(directory.Path, "not-a-directory");
        await File.WriteAllTextAsync(blockPath, "occupied", TestContext.Current.CancellationToken);
        var store = new PositionStateStore(blockPath, NullLogger.Instance);

        await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync(100,
            new PersistedCoverState(10, CoverMotionState.Stopped, CoverPositionConfidence.Estimated,
                null, null, null, DateTimeOffset.UnixEpoch), "fingerprint", TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"cover-state-{Guid.NewGuid():N}");
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}

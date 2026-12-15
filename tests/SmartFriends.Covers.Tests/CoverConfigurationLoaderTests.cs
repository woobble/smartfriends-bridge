using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using SmartFriends.Covers.Configuration;
using SmartFriends.Covers.Models;
using Xunit;

namespace SmartFriends.Covers.Tests;

public sealed class CoverConfigurationLoaderTests
{
    [Fact]
    public void MissingPositionTrackingRemainsNativeAndDoesNotCreateATimedCover()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile), """
            [{"Id":100,"Type":"cover","Class":"shutter"}]
            """);

        var result = new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path);

        var cover = Assert.Single(result.Values);
        Assert.Equal(CoverTrackingMode.Native, cover.Mode);
        Assert.False(cover.IsManaged);
        Assert.Null(cover.TimedSettings);
    }

    [Fact]
    public void TimedConfigurationLoadsAsymmetricFractionalTravelAndOptionalDefaults()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile), """
            [{"Id":100,"Type":"cover","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":24.5,"CloseDurationSeconds":22.8}}]
            """);

        var cover = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);

        Assert.True(cover.IsValidTimed);
        Assert.Equal(24.5, cover.TimedSettings!.OpenDurationSeconds);
        Assert.Equal(22.8, cover.TimedSettings.CloseDurationSeconds);
        Assert.Equal(1, cover.TimedSettings.EndstopMarginSeconds);
        Assert.Equal(500, cover.TimedSettings.UpdateIntervalMilliseconds);
        Assert.Equal("Timed|24.5|22.8|1", cover.ConfigurationFingerprint);
    }

    [Theory]
    [InlineData("{}", "OpenDurationSeconds")]
    [InlineData("{\"OpenDurationSeconds\":0,\"CloseDurationSeconds\":1}", "OpenDurationSeconds")]
    [InlineData("{\"OpenDurationSeconds\":1,\"CloseDurationSeconds\":-1}", "CloseDurationSeconds")]
    [InlineData("{\"OpenDurationSeconds\":1,\"CloseDurationSeconds\":2,\"EndstopMarginSeconds\":-0.1}", "EndstopMarginSeconds")]
    [InlineData("{\"OpenDurationSeconds\":1,\"CloseDurationSeconds\":2,\"UpdateIntervalMilliseconds\":99}", "UpdateIntervalMilliseconds")]
    [InlineData("{\"OpenDurationSeconds\":3601,\"CloseDurationSeconds\":2}", "OpenDurationSeconds")]
    [InlineData("{\"OpenDurationSeconds\":1,\"CloseDurationSeconds\":2,\"UpdateIntervalMilliseconds\":100.5}", "UpdateIntervalMilliseconds")]
    public void InvalidTimedConfigurationProducesDeviceSpecificDiagnostic(string settings, string messagePart)
    {
        using var directory = new TemporaryDirectory();
        var extraSettings = settings.Trim().TrimStart('{').TrimEnd('}');
        var tracking = JObject.Parse(extraSettings.Length == 0
            ? "{\"Mode\":\"Timed\"}"
            : $"{{\"Mode\":\"Timed\",{extraSettings}}}");
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile), new JArray
        {
            new JObject { ["Id"] = 100, ["Type"] = "cover", ["PositionTracking"] = tracking }
        }.ToString());

        var cover = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);

        Assert.False(cover.IsValidTimed);
        Assert.True(cover.IsManaged);
        Assert.Contains("Device 100", cover.Error);
        Assert.Contains(messagePart, cover.Error);
    }

    [Fact]
    public void TimedModeMustBeExplicitAndCoverMappingsCannotShareAnId()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile), """
            [
              {"Id":100,"Type":"cover","PositionTracking":{"OpenDurationSeconds":10,"CloseDurationSeconds":10}},
              {"Id":100,"Type":"cover","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":10,"CloseDurationSeconds":10}}
            ]
            """);

        var result = new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path);

        Assert.False(result[100].IsValidTimed);
        Assert.Contains("duplicate", result[100].Error, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"cover-config-{Guid.NewGuid():N}");
        public TemporaryDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}

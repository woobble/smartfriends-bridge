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
        Assert.Equal(CoverEndpointStrategy.TimedStop, cover.TimedSettings.EndpointStrategy);
        Assert.Equal(0, cover.TimedSettings.OpenStartDelayMilliseconds);
        Assert.Equal(0, cover.TimedSettings.CloseStartDelayMilliseconds);
        Assert.Equal(0, cover.TimedSettings.StopDelayMilliseconds);
        Assert.Equal(CoverPositionModelKind.Linear, cover.TimedSettings.PositionModel);
        Assert.Equal("Timed|24.5|22.8|1", cover.ConfigurationFingerprint);
    }

    [Fact]
    public void PiecewiseLinearConfigurationAcceptsIrregularDirectionSpecificCurvesAndFingerprintsThem()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile);
        File.WriteAllText(path, """
            [{"Id":100,"Type":"cover","PositionTracking":{
              "Mode":"Timed","OpenDurationSeconds":17.77,"CloseDurationSeconds":17.72,
              "PositionModel":"PiecewiseLinear",
              "OpeningCurve":[{"TimePercent":0,"PositionPercent":0},{"TimePercent":25,"PositionPercent":7},{"TimePercent":50,"PositionPercent":32},{"TimePercent":60,"PositionPercent":32},{"TimePercent":75,"PositionPercent":68},{"TimePercent":100,"PositionPercent":100}],
              "ClosingCurve":[{"TimePercent":0,"PositionPercent":100},{"TimePercent":30,"PositionPercent":76},{"TimePercent":70,"PositionPercent":19},{"TimePercent":100,"PositionPercent":0}]
            }}]
            """);

        var cover = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);

        Assert.True(cover.IsValidTimed, cover.Error);
        Assert.Equal(CoverPositionModelKind.PiecewiseLinear, cover.TimedSettings!.PositionModel);
        Assert.Equal(6, cover.TimedSettings.OpeningCurve.Count);
        Assert.Equal(4, cover.TimedSettings.ClosingCurve.Count);
        Assert.Contains("PositionModel|PiecewiseLinear", cover.ConfigurationFingerprint);
        Assert.StartsWith("sha256:", cover.TimedSettings.CalibrationFingerprint);

        File.WriteAllText(path, """
            [{"Id":100,"Type":"cover","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":17.77,"CloseDurationSeconds":17.72,"PositionModel":"PiecewiseLinear",
              "OpeningCurve":[{"TimePercent":0,"PositionPercent":0},{"TimePercent":25,"PositionPercent":7},{"TimePercent":50,"PositionPercent":32},{"TimePercent":75,"PositionPercent":69},{"TimePercent":100,"PositionPercent":100}],
              "ClosingCurve":[{"TimePercent":0,"PositionPercent":100},{"TimePercent":30,"PositionPercent":76},{"TimePercent":70,"PositionPercent":19},{"TimePercent":100,"PositionPercent":0}]}}]
            """);
        var changed = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);
        Assert.NotEqual(cover.ConfigurationFingerprint, changed.ConfigurationFingerprint);
        Assert.NotEqual(cover.TimedSettings!.CalibrationFingerprint, changed.TimedSettings!.CalibrationFingerprint);
    }

    [Fact]
    public void ExplicitLinearModelRetainsTheLegacyConfigurationFingerprint()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile);
        File.WriteAllText(path, """
            [{"Id":100,"Type":"cover","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":10,"CloseDurationSeconds":12}}]
            """);
        var legacy = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);
        File.WriteAllText(path, """
            [{"Id":100,"Type":"cover","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":10,"CloseDurationSeconds":12,"PositionModel":"Linear"}}]
            """);
        var explicitLinear = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);

        Assert.Equal("Timed|10|12|1", legacy.ConfigurationFingerprint);
        Assert.Equal(legacy.ConfigurationFingerprint, explicitLinear.ConfigurationFingerprint);
        Assert.Equal(legacy.TimedSettings!.CalibrationFingerprint, explicitLinear.TimedSettings!.CalibrationFingerprint);
    }

    [Theory]
    [InlineData("\"PositionModel\":\"Spline\"", "PositionModel")]
    [InlineData("\"PositionModel\":\"1\"", "PositionModel")]
    [InlineData("\"PositionModel\":\"PiecewiseLinear\",\"ClosingCurve\":[{\"TimePercent\":0,\"PositionPercent\":100},{\"TimePercent\":100,\"PositionPercent\":0}]", "OpeningCurve is required")]
    [InlineData("\"PositionModel\":\"PiecewiseLinear\",\"OpeningCurve\":[{\"TimePercent\":0,\"PositionPercent\":0},{\"TimePercent\":100,\"PositionPercent\":100}],\"ClosingCurve\":[{\"TimePercent\":0,\"PositionPercent\":100},{\"TimePercent\":100,\"PositionPercent\":100}]", "ClosingCurve must end")]
    [InlineData("\"PositionModel\":\"PiecewiseLinear\",\"OpeningCurve\":[{\"TimePercent\":0,\"PositionPercent\":0},{\"TimePercent\":0,\"PositionPercent\":50},{\"TimePercent\":100,\"PositionPercent\":100}],\"ClosingCurve\":[{\"TimePercent\":0,\"PositionPercent\":100},{\"TimePercent\":100,\"PositionPercent\":0}]", "strictly increasing")]
    [InlineData("\"PositionModel\":\"PiecewiseLinear\",\"OpeningCurve\":[{\"TimePercent\":0,\"PositionPercent\":0},{\"TimePercent\":50,\"PositionPercent\":90},{\"TimePercent\":75,\"PositionPercent\":80},{\"TimePercent\":100,\"PositionPercent\":100}],\"ClosingCurve\":[{\"TimePercent\":0,\"PositionPercent\":100},{\"TimePercent\":100,\"PositionPercent\":0}]", "monotonic")]
    [InlineData("\"PositionModel\":\"PiecewiseLinear\",\"OpeningCurve\":[{\"TimePercent\":0,\"PositionPercent\":0},{\"TimePercent\":50,\"PositionPercent\":101},{\"TimePercent\":100,\"PositionPercent\":100}],\"ClosingCurve\":[{\"TimePercent\":0,\"PositionPercent\":100},{\"TimePercent\":100,\"PositionPercent\":0}]", "PositionPercent must be between 0 and 100")]
    [InlineData("\"PositionModel\":\"PiecewiseLinear\",\"OpeningCurve\":[{\"TimePercent\":0,\"PositionPercent\":0},{\"TimePercent\":50,\"PositionPercent\":NaN},{\"TimePercent\":100,\"PositionPercent\":100}],\"ClosingCurve\":[{\"TimePercent\":0,\"PositionPercent\":100},{\"TimePercent\":100,\"PositionPercent\":0}]", "must be finite")]
    [InlineData("\"PositionModel\":\"Linear\",\"OpeningCurve\":[{\"TimePercent\":0,\"PositionPercent\":0},{\"TimePercent\":100,\"PositionPercent\":100}]", "require PositionModel='PiecewiseLinear'")]
    public void InvalidPositionModelSettingsAreRejectedWithCoverAndCurveDetails(string options, string messagePart)
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile),
            $"[{{\"Id\":100,\"Type\":\"cover\",\"PositionTracking\":{{\"Mode\":\"Timed\",\"OpenDurationSeconds\":10,\"CloseDurationSeconds\":12,{options}}}}}]");

        var cover = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);

        Assert.False(cover.IsValidTimed);
        Assert.Contains("Device 100", cover.Error);
        Assert.Contains(messagePart, cover.Error);
    }

    [Fact]
    public void CalibrationCurveMaximumIsEnforced()
    {
        using var directory = new TemporaryDirectory();
        var opening = new JArray();
        for (var index = 0; index <= 101; index++)
            opening.Add(new JObject { ["TimePercent"] = index * 100d / 101, ["PositionPercent"] = index == 101 ? 100 : 0 });
        var tracking = new JObject
        {
            ["Mode"] = "Timed",
            ["OpenDurationSeconds"] = 10,
            ["CloseDurationSeconds"] = 12,
            ["PositionModel"] = "PiecewiseLinear",
            ["OpeningCurve"] = opening,
            ["ClosingCurve"] = new JArray
            {
                new JObject { ["TimePercent"] = 0, ["PositionPercent"] = 100 },
                new JObject { ["TimePercent"] = 100, ["PositionPercent"] = 0 }
            }
        };
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile), new JArray
        {
            new JObject { ["Id"] = 100, ["Type"] = "cover", ["PositionTracking"] = tracking }
        }.ToString());

        var cover = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);

        Assert.False(cover.IsValidTimed);
        Assert.Contains("OpeningCurve must contain 2 to 101 points", cover.Error);
    }

    [Fact]
    public void NativeCoverRejectsTimedPositionModelSettingsWithoutAffectingLegacyNativeConfiguration()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile), """
            [
              {"Id":100,"Type":"cover","PositionTracking":{"Mode":"Native"}},
              {"Id":101,"Type":"cover","PositionTracking":{"Mode":"Native","PositionModel":"PiecewiseLinear"}}
            ]
            """);

        var result = new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path);

        Assert.Equal(CoverTrackingMode.Native, result[100].Mode);
        Assert.Null(result[100].Error);
        Assert.Contains("position model settings are supported only", result[101].Error);
    }

    [Fact]
    public void LatencySettingsAreOptionalAndChangeTheFingerprintOnlyWhenEffective()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile);
        File.WriteAllText(path, """
            [{"Id":100,"Type":"cover","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":10,"CloseDurationSeconds":12,"OpenStartDelayMilliseconds":0,"CloseStartDelayMilliseconds":0,"StopDelayMilliseconds":0}}]
            """);
        var zeroLatency = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);
        File.WriteAllText(path, """
            [{"Id":100,"Type":"cover","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":10,"CloseDurationSeconds":12,"OpenStartDelayMilliseconds":250,"CloseStartDelayMilliseconds":400,"StopDelayMilliseconds":150}}]
            """);
        var configuredLatency = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);

        Assert.Equal("Timed|10|12|1", zeroLatency.ConfigurationFingerprint);
        Assert.NotEqual(zeroLatency.ConfigurationFingerprint, configuredLatency.ConfigurationFingerprint);
        Assert.Equal(250, configuredLatency.TimedSettings!.OpenStartDelayMilliseconds);
        Assert.Equal(400, configuredLatency.TimedSettings.CloseStartDelayMilliseconds);
        Assert.Equal(150, configuredLatency.TimedSettings.StopDelayMilliseconds);
    }

    [Fact]
    public void ExplicitTimedStopRetainsTheLegacyFingerprintAndHardwareEndstopIsDistinct()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile);
        File.WriteAllText(path, """
            [{"Id":100,"Type":"cover","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":17.77,"CloseDurationSeconds":17.72,"EndstopMarginSeconds":1,"EndpointStrategy":"TimedStop"}}]
            """);
        var timedStop = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);
        File.WriteAllText(path, """
            [{"Id":100,"Type":"cover","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":17.77,"CloseDurationSeconds":17.72,"EndstopMarginSeconds":1,"EndpointStrategy":"HardwareEndstop"}}]
            """);
        var hardwareEndstop = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);

        Assert.Equal("Timed|17.77|17.72|1", timedStop.ConfigurationFingerprint);
        Assert.Equal(CoverEndpointStrategy.TimedStop, timedStop.TimedSettings!.EndpointStrategy);
        Assert.True(hardwareEndstop.IsValidTimed);
        Assert.Equal(CoverEndpointStrategy.HardwareEndstop, hardwareEndstop.TimedSettings!.EndpointStrategy);
        Assert.NotEqual(timedStop.ConfigurationFingerprint, hardwareEndstop.ConfigurationFingerprint);
    }

    [Theory]
    [InlineData("{}", "OpenDurationSeconds")]
    [InlineData("{\"OpenDurationSeconds\":0,\"CloseDurationSeconds\":1}", "OpenDurationSeconds")]
    [InlineData("{\"OpenDurationSeconds\":1,\"CloseDurationSeconds\":-1}", "CloseDurationSeconds")]
    [InlineData("{\"OpenDurationSeconds\":1,\"CloseDurationSeconds\":2,\"EndstopMarginSeconds\":-0.1}", "EndstopMarginSeconds")]
    [InlineData("{\"OpenDurationSeconds\":1,\"CloseDurationSeconds\":2,\"UpdateIntervalMilliseconds\":99}", "UpdateIntervalMilliseconds")]
    [InlineData("{\"OpenDurationSeconds\":3601,\"CloseDurationSeconds\":2}", "OpenDurationSeconds")]
    [InlineData("{\"OpenDurationSeconds\":1,\"CloseDurationSeconds\":2,\"UpdateIntervalMilliseconds\":100.5}", "UpdateIntervalMilliseconds")]
    [InlineData("{\"OpenDurationSeconds\":1,\"CloseDurationSeconds\":2,\"OpenStartDelayMilliseconds\":-1}", "OpenStartDelayMilliseconds")]
    [InlineData("{\"OpenDurationSeconds\":1,\"CloseDurationSeconds\":2,\"CloseStartDelayMilliseconds\":60001}", "CloseStartDelayMilliseconds")]
    [InlineData("{\"OpenDurationSeconds\":1,\"CloseDurationSeconds\":2,\"StopDelayMilliseconds\":1.5}", "StopDelayMilliseconds")]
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

    [Theory]
    [InlineData("\"Unknown\"")]
    [InlineData("17")]
    public void UnsupportedEndpointStrategyIsRejectedWithAnActionableError(string endpointStrategy)
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile),
            $"[{{\"Id\":100,\"Type\":\"cover\",\"PositionTracking\":{{\"Mode\":\"Timed\",\"OpenDurationSeconds\":10,\"CloseDurationSeconds\":12,\"EndpointStrategy\":{endpointStrategy}}}}}]");

        var cover = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);

        Assert.False(cover.IsValidTimed);
        Assert.Contains("EndpointStrategy", cover.Error);
        Assert.Contains("TimedStop", cover.Error);
        Assert.Contains("HardwareEndstop", cover.Error);
    }

    [Fact]
    public void HardwareEndstopIsRejectedForNativeTracking()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile), """
            [{"Id":100,"Type":"cover","PositionTracking":{"Mode":"Native","EndpointStrategy":"HardwareEndstop"}}]
            """);

        var cover = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);

        Assert.Contains("requires PositionTracking.Mode='Timed'", cover.Error);
        Assert.True(cover.IsManaged);
    }

    [Fact]
    public void LatencySettingsAreRejectedForNativeCovers()
    {
        using var directory = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(directory.Path, CoverConfigurationLoader.DeviceMapFile), """
            [{"Id":100,"Type":"cover","PositionTracking":{"Mode":"Native","OpenStartDelayMilliseconds":0}}]
            """);

        var cover = Assert.Single(new CoverConfigurationLoader(NullLogger.Instance).Load(directory.Path).Values);

        Assert.False(cover.IsValidTimed);
        Assert.Contains("supported only when PositionTracking.Mode='Timed'", cover.Error);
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

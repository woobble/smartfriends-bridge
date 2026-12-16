using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SmartFriends.Api.Models;
using Xunit;

namespace SmartFriends.Api.Tests;

public sealed class ProtocolDiagnosticRecorderTests
{
    [Fact]
    public void DisabledRecorderDoesNotStoreProtocolData()
    {
        var recorder = new ProtocolDiagnosticRecorder(enabled: false);

        recorder.Record(MessageWith("newDeviceValue", new JObject
        {
            ["deviceID"] = 100,
            ["value"] = "up"
        }));

        var snapshot = recorder.GetSnapshot();
        Assert.False(snapshot.Enabled);
        Assert.Empty(snapshot.Events);
    }

    [Fact]
    public void EnabledRecorderCapturesBoundedMetadataAndRedactsValuesAndIdentifiers()
    {
        var expectedTime = new DateTimeOffset(2026, 12, 16, 12, 30, 0, TimeSpan.Zero);
        var recorder = new ProtocolDiagnosticRecorder(true, new FixedTimeProvider(expectedTime));
        recorder.Record(MessageWith("newDeviceValue", new JObject
        {
            ["deviceID"] = 123456,
            ["MasterDeviceID"] = 654321,
            ["counter"] = 12,
            ["valueTimestamp"] = 20261216123000,
            ["value"] = "Up",
            ["sessionID"] = "secret-session",
            ["password"] = "secret-password",
            ["deviceName"] = "Personal room",
            ["newCompatibilityConfiguration"] = new JObject
            {
                ["compatibleRadioStandards"] = new JArray(new JObject
                {
                    ["deviceType"] = new JObject { ["kind"] = "rollingShutter" }
                })
            }
        }));

        var item = Assert.Single(recorder.GetSnapshot().Events);
        Assert.Equal(expectedTime, item.ReceivedAtUtc);
        Assert.Equal("newDeviceValue", item.MessageType);
        Assert.Contains(item.ResponseFields, field => string.Equals(field, "deviceID", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("up", item.ValueCategory);
        Assert.StartsWith("device-", item.DeviceAlias);
        Assert.Contains("newCompatibilityConfiguration.compatibleRadioStandards[].deviceType.kind", item.ResponseFields);
        Assert.DoesNotContain("123456", JsonConvert.SerializeObject(item));
        Assert.DoesNotContain("654321", JsonConvert.SerializeObject(item));
        Assert.DoesNotContain("secret", JsonConvert.SerializeObject(item));
        Assert.DoesNotContain("Personal room", JsonConvert.SerializeObject(item));
    }

    [Fact]
    public void RecorderKeepsOnlyMostRecentFixedCapacity()
    {
        var recorder = new ProtocolDiagnosticRecorder(true);
        for (var index = 0; index <= ProtocolDiagnosticRecorder.MaximumCapacity; index++)
        {
            recorder.Record(MessageWith($"unknown_{index}", new JObject { ["value"] = index }));
        }

        var snapshot = recorder.GetSnapshot();
        Assert.Equal(ProtocolDiagnosticRecorder.MaximumCapacity, snapshot.Events.Count);
        Assert.Equal(1, snapshot.DiscardedEventCount);
        Assert.Equal("unknown_1", snapshot.Events[0].MessageType);
    }

    [Fact]
    public void NewInfoResultParsesDeviceInformationAndValueArraysSeparately()
    {
        var result = JsonConvert.DeserializeObject<NewInfoResult>("""
            {
              "newDeviceInfos": [{ "deviceID": 10, "deviceName": "cover" }],
              "newDeviceValues": [{ "deviceID": 10, "MasterDeviceID": 10, "value": 100 }]
            }
            """);

        Assert.Equal(10, Assert.Single(result!.DeviceInfo!).DeviceId);
        Assert.Equal(100L, Assert.Single(result.DeviceValue!).Value.Value);
    }

    private static Message MessageWith(string? type, JObject response) => new()
    {
        Response = response,
        ResponseCode = 2,
        ResponseMessage = type
    };

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}

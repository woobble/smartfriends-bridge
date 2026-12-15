using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using SmartFriends.Api.Models;
using SmartFriends.Api.Models.Commands;
using Xunit;

namespace SmartFriends.Api.Tests;

public sealed class SessionTests
{
    [Fact]
    public async Task Open_PerformsFullRefreshBeforeReportingReady()
    {
        var client = new FakeSmartFriendsClient { ResponseHandler = (_, _) => Task.FromResult<Message?>(CreateFullRefresh(1)) };
        using var session = CreateSession(client);

        var opened = await session.Open(TestContext.Current.CancellationToken);

        Assert.True(opened);
        Assert.True(session.Ready);
        var device = Assert.Single(session.GetDeviceMastersSnapshot());
        Assert.Equal(100, device.Id);
        Assert.Equal("On", device.State?.Value);
        Assert.Single(client.SentCommands);
        Assert.IsType<GetAllNewInfos>(client.SentCommands[0]);
    }

    [Fact]
    public async Task Refresh_PreservesPushUpdateThatArrivesDuringRefresh()
    {
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<Message?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCount = 0;
        var client = new FakeSmartFriendsClient
        {
            ResponseHandler = (_, _) =>
            {
                if (Interlocked.Increment(ref refreshCount) == 1) return Task.FromResult<Message?>(CreateFullRefresh(1));
                refreshStarted.TrySetResult();
                return releaseRefresh.Task;
            }
        };
        using var session = CreateSession(client);
        Assert.True(await session.Open(TestContext.Current.CancellationToken));

        var refresh = session.RefreshDevices(TestContext.Current.CancellationToken);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        client.PublishDeviceUpdate(new DeviceValue
        {
            DeviceId = 100,
            MasterDeviceId = 100,
            Value = new FuzzyValue(0L)
        });
        releaseRefresh.TrySetResult(CreateFullRefresh(1));
        await refresh;

        Assert.Equal("Off", session.GetDevice(100)?.State?.Value);
    }

    [Fact]
    public async Task Open_CancellationDoesNotLeaveSessionReady()
    {
        var client = new FakeSmartFriendsClient
        {
            ResponseHandler = async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return null;
            }
        };
        using var session = CreateSession(client);
        using var cancellation = new CancellationTokenSource();

        var open = session.Open(cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open);
        Assert.False(session.Ready);
        Assert.False(client.Connected);
    }

    [Fact]
    public async Task Open_DoesNotReportReadyWhenConnectionClosesDuringInitialRefresh()
    {
        FakeSmartFriendsClient? client = null;
        client = new FakeSmartFriendsClient
        {
            ResponseHandler = (_, _) =>
            {
                client!.DisconnectUnexpectedly();
                return Task.FromResult<Message?>(CreateFullRefresh(1));
            }
        };
        using var session = CreateSession(client);

        await Assert.ThrowsAsync<IOException>(() => session.Open(TestContext.Current.CancellationToken));

        Assert.False(session.Ready);
        Assert.Empty(session.GetDeviceMastersSnapshot());
    }

    private static Session CreateSession(FakeSmartFriendsClient client) =>
        new(Options.Create(new Configuration()), NullLogger<Session>.Instance, client);

    private static Message CreateFullRefresh(long value)
    {
        var response = JObject.Parse("""
            {
              "currentTimestamp": 10,
              "newCompatibilityConfiguration": {
                "compatibleRadioStandards": [{
                  "compatibleDevices": [{
                    "deviceDesignation": "demo-switch",
                    "deviceType": {
                      "kind": "switch",
                      "switchingValues": [
                        { "name": "Off", "value": 0 },
                        { "name": "On", "value": 1 }
                      ]
                    }
                  }]
                }]
              },
              "newRoomInfos": [{ "roomID": 1, "roomName": "Room" }],
              "newDeviceInfos": [{
                "deviceID": 100,
                "deviceName": "Switch",
                "masterDeviceID": 0,
                "deviceDesignation": "demo-switch",
                "roomID": 1,
                "manufacturer": "Maker"
              }]
            }
            """);
        response["newDeviceValues"] = new JArray(new JObject
        {
            ["deviceID"] = 100,
            ["MasterDeviceID"] = 100,
            ["value"] = value
        });

        return new Message
        {
            Response = response
        };
    }
}

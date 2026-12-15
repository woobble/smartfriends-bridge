using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using MQTTnet.Server;
using SmartFriends.Api.Models;
using SmartFriends.Covers.Contracts;
using SmartFriends.Covers.Models;
using SmartFriends.Mqtt.Models;
using Xunit;
using BridgeMqttClient = SmartFriends.Mqtt.MqttClient;

namespace SmartFriends.Integration.Tests;

public sealed class MqttClientIntegrationTests
{
    [Fact]
    public void MqttClient_ValidatesTopicLevelsUsedForMappedDevicesAndSubdevices()
    {
        Assert.True(BridgeMqttClient.IsValidTopicLevel("cover"));
        Assert.True(BridgeMqttClient.IsValidTopicLevel("binary_sensor"));
        foreach (var value in new string?[] { null, "", "   ", "rolling/shutter", "switch+", "switch#", "invalid\nkind" })
            Assert.False(BridgeMqttClient.IsValidTopicLevel(value));
        Assert.False(BridgeMqttClient.IsValidTopicLevel(new string('x', 129)));
    }

    [Fact]
    public async Task InvalidDeviceMapTopicComponentsDoNotAuthorizeMqttCommands()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var broker = await IsolatedBroker.StartAsync();
        var dataPath = CreateDataDirectory();
        try
        {
            File.WriteAllText(Path.Combine(dataPath, BridgeMqttClient.DeviceMapFile), """
                [{"Id":100,"Type":"bad/type"},{"Id":101,"Type":"switch","Class":"bad/#"}]
                """);
            var options = Options.Create(new MqttConfiguration
            {
                Enabled = true,
                DataPath = dataPath,
                BaseTopic = "bridge",
                Server = IPAddress.Loopback.ToString(),
                Port = broker.Port,
                ProtocolVersion = "V500"
            });
            var bridge = new BridgeMqttClient(options, NullLogger<BridgeMqttClient>.Instance,
                new SmartFriends.Mqtt.TypeTemplateEngine(options));
            await using var bridgeLifetime = bridge;
            var connected = NewSignal();
            var commandReceived = NewSignal();
            bridge.ConnectionStateChanged += (_, state) =>
            {
                if (state) connected.TrySetResult();
            };
            bridge.RelayAction = (_, _, _) =>
            {
                commandReceived.TrySetResult();
                return Task.FromResult(true);
            };
            await bridge.Start(cancellationToken);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

            using var publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"invalid-map-publisher-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            foreach (var deviceId in new[] { 100, 101 })
            {
                await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                    .WithTopic($"bridge/sf_{deviceId}/set")
                    .WithPayload("on")
                    .Build(), cancellationToken);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            Assert.False(commandReceived.Task.IsCompleted);
            await publisher.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task BrokerInitiallyUnavailableAndGracefulShutdownPublishExpectedLifecycle()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        var port = ((IPEndPoint)portReservation.LocalEndpoint).Port;
        portReservation.Stop();

        var dataPath = CreateDataDirectory();
        var bridge = CreateBridge(port, dataPath);
        await using var bridgeLifetime = bridge;
        var firstFailure = NewSignal<Exception>();
        var connected = NewSignal();
        bridge.ConnectionAttemptFailed += (_, exception) => firstFailure.TrySetResult(exception);
        bridge.ConnectionStateChanged += (_, state) =>
        {
            if (state) connected.TrySetResult();
        };

        MqttServer? broker = null;
        try
        {
            await bridge.Start(cancellationToken);
            Assert.IsAssignableFrom<Exception>(await firstFailure.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));

            broker = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
                .WithDefaultEndpoint()
                .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
                .WithDefaultEndpointPort(port)
                .Build());
            await broker.StartAsync();
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

            using var observer = new MqttClientFactory().CreateMqttClient();
            var offline = NewSignal<(string Payload, bool Retained)>();
            observer.ApplicationMessageReceivedAsync += args =>
            {
                if (args.ApplicationMessage.Topic == "bridge/bridge/state")
                {
                    offline.TrySetResult((Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()), args.ApplicationMessage.Retain));
                }

                return Task.CompletedTask;
            };
            await observer.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), port)
                .WithClientId($"graceful-observer-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await observer.SubscribeAsync(new MqttTopicFilterBuilder()
                .WithTopic("bridge/bridge/state")
                .WithRetainAsPublished()
                .Build(), cancellationToken);

            await bridge.Close(cancellationToken);
            var gracefulOffline = await offline.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            Assert.Equal("offline", gracefulOffline.Payload);
            Assert.True(gracefulOffline.Retained);
            await observer.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            await bridge.Close(CancellationToken.None);
            if (broker != null)
            {
                await broker.StopAsync();
                broker.Dispose();
            }
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task SynchronizationPublishesDiscoveryAttributesAndMappedStatesAndClearsUnknownValues()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var broker = await IsolatedBroker.StartAsync();
        var dataPath = CreateDataDirectory();
        try
        {
            var bridge = CreateBridge(broker.Port, dataPath);
            await using var bridgeLifetime = bridge;
            var connected = NewSignal();
            bridge.ConnectionStateChanged += (_, state) =>
            {
                if (state) connected.TrySetResult();
            };
            await bridge.Start(cancellationToken);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

            using var observer = new MqttClientFactory().CreateMqttClient();
            var messages = Channel.CreateUnbounded<ReceivedMessage>();
            observer.ApplicationMessageReceivedAsync += args =>
            {
                messages.Writer.TryWrite(new ReceivedMessage(
                    args.ApplicationMessage.Topic,
                    Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()),
                    args.ApplicationMessage.Retain));
                return Task.CompletedTask;
            };
            await observer.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"observer-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await observer.SubscribeAsync(new MqttTopicFilterBuilder()
                .WithTopic("homeassistant/#")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainAsPublished()
                .Build(), cancellationToken);
            await observer.SubscribeAsync(new MqttTopicFilterBuilder()
                .WithTopic("bridge/#")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainAsPublished()
                .Build(), cancellationToken);
            var messageCollector = new MessageCollector(messages.Reader);

            var populatedMaster = CreateDeviceMaster(hasValues: true);
            Assert.Contains("brightness", populatedMaster.Devices.Keys);
            Assert.Equal(75L, populatedMaster.Devices["brightness"].CurrentValue?.Value);
            bridge.MarkStateRevision(1);
            Assert.True(await bridge.SynchronizeAsync([populatedMaster], 1, includeDiscovery: true, cancellationToken));

            var discovery = await messageCollector.ReadAsync("homeassistant/switch/sf_100/switch/config", cancellationToken);
            Assert.True(discovery.Retained);
            var registration = Newtonsoft.Json.Linq.JObject.Parse(discovery.Payload);
            Assert.Equal("sf_100_switch_bridge", registration.Value<string>("unique_id"));
            Assert.Equal("bridge/sf_100", registration.Value<string>("json_attributes_topic"));

            var attributes = await messageCollector.ReadAsync("bridge/sf_100", cancellationToken);
            Assert.True(attributes.Retained);
            Assert.Equal("On", Newtonsoft.Json.Linq.JObject.Parse(attributes.Payload).Value<string>("state"));
            Assert.Equal("On", (await messageCollector.ReadAsync("bridge/sf_100/state", cancellationToken)).Payload);
            Assert.Equal("On", (await messageCollector.ReadAsync("bridge/sf_100/switch", cancellationToken)).Payload);
            var brightness = await messageCollector.ReadAsync("bridge/sf_100/brightness", cancellationToken);
            Assert.Equal("75", brightness.Payload);

            bridge.MarkStateRevision(2);
            Assert.True(await bridge.SynchronizeAsync([CreateDeviceMaster(hasValues: false)], 2, includeDiscovery: false, cancellationToken));
            var clearedRoot = await messageCollector.ReadAsync("bridge/sf_100/state", cancellationToken, payload => payload.Length == 0);
            var clearedSubdevice = await messageCollector.ReadAsync("bridge/sf_100/brightness", cancellationToken, payload => payload.Length == 0);
            Assert.True(clearedRoot.Retained);
            Assert.True(clearedSubdevice.Retained);

            await observer.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task TimedCoverDiscoveryPublishesEstimatedCoordinatesAndRoutesCommandsThroughTheCoverService()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var broker = await IsolatedBroker.StartAsync();
        var dataPath = CreateDataDirectory();
        try
        {
            var coverService = new FakeTimedCoverService(new TimedCoverSnapshot(
                100, 37.55, CoverMotionState.Opening, CoverPositionConfidence.Estimated, 60,
                TravelTimesConfigured: true, null, DateTimeOffset.UnixEpoch, null, DateTimeOffset.UnixEpoch));
            var bridge = CreateTimedBridge(broker.Port, dataPath, coverService);
            await using var bridgeLifetime = bridge;
            var connected = NewSignal();
            bridge.ConnectionStateChanged += (_, state) =>
            {
                if (state) connected.TrySetResult();
            };
            bridge.RelayAction = (id, kind, payload) => coverService.HandleCommandAsync(id, kind, payload);
            var birthReceived = NewSignal();
            bridge.HomeAssistantBirthReceived += (_, _) => birthReceived.TrySetResult();
            await bridge.Start(cancellationToken);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

            using var observer = new MqttClientFactory().CreateMqttClient();
            var messages = Channel.CreateUnbounded<ReceivedMessage>();
            observer.ApplicationMessageReceivedAsync += args =>
            {
                messages.Writer.TryWrite(new ReceivedMessage(
                    args.ApplicationMessage.Topic,
                    Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()),
                    args.ApplicationMessage.Retain));
                return Task.CompletedTask;
            };
            await observer.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"timed-cover-observer-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await observer.SubscribeAsync(new MqttTopicFilterBuilder()
                .WithTopic("homeassistant/#")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainAsPublished()
                .Build(), cancellationToken);
            await observer.SubscribeAsync(new MqttTopicFilterBuilder()
                .WithTopic("bridge/#")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainAsPublished()
                .Build(), cancellationToken);
            var collector = new MessageCollector(messages.Reader);

            bridge.MarkStateRevision(1);
            Assert.True(await bridge.SynchronizeAsync([CreateTimedCoverMaster()], 1, includeDiscovery: true,
                cancellationToken, coverService.GetStates()));

            var discoveryMessage = await collector.ReadAsync("homeassistant/cover/sf_100/shutter/config", cancellationToken);
            Assert.True(discoveryMessage.Retained);
            var discovery = Newtonsoft.Json.Linq.JObject.Parse(discoveryMessage.Payload);
            Assert.Equal("sf_100_cover_bridge", discovery.Value<string>("unique_id"));
            Assert.Equal("sf_100", discovery["device"]!["identifiers"]![0]!.ToString());
            Assert.Equal("bridge/sf_100/rollingShutter/set", discovery.Value<string>("command_topic"));
            Assert.Equal("bridge/sf_100/position/set", discovery.Value<string>("set_position_topic"));
            Assert.Equal("bridge/sf_100/timed/position", discovery.Value<string>("position_topic"));
            Assert.Equal("bridge/sf_100/timed/state", discovery.Value<string>("state_topic"));
            Assert.Equal("mdi:blinds", discovery.Value<string>("icon"));
            Assert.Equal("Study blind", discovery.Value<string>("name"));
            Assert.Null(discovery["position_template"]);
            Assert.Equal("opening", (await collector.ReadAsync("bridge/sf_100/timed/state", cancellationToken)).Payload);
            Assert.Equal("37.6", (await collector.ReadAsync("bridge/sf_100/timed/position", cancellationToken)).Payload);
            var attributes = Newtonsoft.Json.Linq.JObject.Parse(
                (await collector.ReadAsync("bridge/sf_100/timed/attributes", cancellationToken)).Payload);
            Assert.Equal("estimated", attributes.Value<string>("position_confidence"));
            Assert.Equal("timed", attributes.Value<string>("position_tracking_mode"));

            using var publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"timed-cover-publisher-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/position/set")
                .WithPayload("42.5")
                .Build(), cancellationToken);
            var positionCommand = await coverService.NextCommand.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            Assert.Equal((100, "position", "42.5"), positionCommand);

            var nextCommand = coverService.NextCommand;
            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/rollingShutter/set")
                .WithPayload("Down")
                .Build(), cancellationToken);
            Assert.Equal((100, "rollingShutter", "Down"), await nextCommand.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));

            coverService.SetState(new TimedCoverSnapshot(
                100, null, CoverMotionState.Unknown, CoverPositionConfidence.Unknown, null,
                TravelTimesConfigured: true, null, null, "Position is not known.", DateTimeOffset.UnixEpoch));
            await bridge.PublishTimedCoverStatesAsync(coverService.GetStates(), cancellationToken);
            Assert.Equal(string.Empty, (await collector.ReadAsync("bridge/sf_100/timed/position", cancellationToken,
                payload => payload.Length == 0)).Payload);
            Assert.Equal("None", (await collector.ReadAsync("bridge/sf_100/timed/state", cancellationToken,
                payload => payload == "None")).Payload);

            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("homeassistant/status")
                .WithPayload("online")
                .Build(), cancellationToken);
            await birthReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await publisher.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
            await observer.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task MixedNativeAndMultipleMovingTimedCoversPublishIndependentStatesAndDiagnostics()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var broker = await IsolatedBroker.StartAsync();
        var dataPath = CreateDataDirectory();
        try
        {
            var firstTimed = new TimedCoverSnapshot(100, 25.25, CoverMotionState.Opening,
                CoverPositionConfidence.Estimated, 80, true, null, null, null, DateTimeOffset.UnixEpoch);
            var secondTimed = new TimedCoverSnapshot(101, 63.75, CoverMotionState.Closing,
                CoverPositionConfidence.Estimated, 20, true, null, null, null, DateTimeOffset.UnixEpoch);
            var coverService = new FakeTimedCoverService(firstTimed, secondTimed);
            var deviceMap = """
                [
                  {"Id":100,"Type":"cover","Class":"shutter","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":10,"CloseDurationSeconds":12}},
                  {"Id":101,"Type":"cover","Class":"shutter","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":11,"CloseDurationSeconds":13}},
                  {"Id":102,"Type":"cover","Class":"shutter"}
                ]
                """;
            var bridge = CreateTimedBridge(broker.Port, dataPath, coverService, deviceMap);
            await using var bridgeLifetime = bridge;
            var connected = NewSignal();
            bridge.ConnectionStateChanged += (_, state) =>
            {
                if (state) connected.TrySetResult();
            };
            bridge.RelayAction = (id, kind, payload) => coverService.HandleCommandAsync(id, kind, payload);
            await bridge.Start(cancellationToken);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

            using var observer = new MqttClientFactory().CreateMqttClient();
            var messages = Channel.CreateUnbounded<ReceivedMessage>();
            observer.ApplicationMessageReceivedAsync += args =>
            {
                messages.Writer.TryWrite(new ReceivedMessage(args.ApplicationMessage.Topic,
                    Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()), args.ApplicationMessage.Retain));
                return Task.CompletedTask;
            };
            await observer.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"mixed-cover-observer-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await observer.SubscribeAsync(new MqttTopicFilterBuilder()
                .WithTopic("homeassistant/#")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainAsPublished()
                .Build(), cancellationToken);
            await observer.SubscribeAsync(new MqttTopicFilterBuilder()
                .WithTopic("bridge/#")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainAsPublished()
                .Build(), cancellationToken);
            var collector = new MessageCollector(messages.Reader);

            bridge.MarkStateRevision(1);
            Assert.True(await bridge.SynchronizeAsync(
                [CreateTimedCoverMaster(100), CreateTimedCoverMaster(101), CreateNativeCoverMaster(102)],
                1, includeDiscovery: true, cancellationToken, coverService.GetStates()));

            var firstDiscovery = Newtonsoft.Json.Linq.JObject.Parse(
                (await collector.ReadAsync("homeassistant/cover/sf_100/shutter/config", cancellationToken)).Payload);
            var secondDiscovery = Newtonsoft.Json.Linq.JObject.Parse(
                (await collector.ReadAsync("homeassistant/cover/sf_101/shutter/config", cancellationToken)).Payload);
            var nativeDiscovery = Newtonsoft.Json.Linq.JObject.Parse(
                (await collector.ReadAsync("homeassistant/cover/sf_102/shutter/config", cancellationToken)).Payload);
            Assert.Equal("sf_100_cover_bridge", firstDiscovery.Value<string>("unique_id"));
            Assert.Equal("sf_101_cover_bridge", secondDiscovery.Value<string>("unique_id"));
            Assert.Equal("bridge/sf_100/timed/position", firstDiscovery.Value<string>("position_topic"));
            Assert.Equal("bridge/sf_101/timed/position", secondDiscovery.Value<string>("position_topic"));
            Assert.Null(firstDiscovery["position_template"]);
            Assert.Equal("sf_102_cover_bridge", nativeDiscovery.Value<string>("unique_id"));
            Assert.Equal("bridge/sf_102/position", nativeDiscovery.Value<string>("position_topic"));
            Assert.NotNull(nativeDiscovery["position_template"]);
            Assert.Equal("37", (await collector.ReadAsync("bridge/sf_102/position", cancellationToken)).Payload);

            Assert.Equal("opening", (await collector.ReadAsync("bridge/sf_100/timed/state", cancellationToken)).Payload);
            Assert.Equal("25.3", (await collector.ReadAsync("bridge/sf_100/timed/position", cancellationToken)).Payload);
            Assert.Equal("closing", (await collector.ReadAsync("bridge/sf_101/timed/state", cancellationToken)).Payload);
            Assert.Equal("63.8", (await collector.ReadAsync("bridge/sf_101/timed/position", cancellationToken)).Payload);

            var correctedAt = DateTimeOffset.UtcNow;
            coverService.SetState(new TimedCoverSnapshot(100, 50, CoverMotionState.Stopped,
                CoverPositionConfidence.ManuallyCorrected, null, true, correctedAt, null, null, correctedAt));
            await bridge.PublishTimedCoverStatesAsync(coverService.GetStates(), cancellationToken);
            Assert.Equal("50.0", (await collector.ReadAsync("bridge/sf_100/timed/position", cancellationToken,
                payload => payload == "50.0")).Payload);
            var correctedAttributes = Newtonsoft.Json.Linq.JObject.Parse(
                (await collector.ReadAsync("bridge/sf_100/timed/attributes", cancellationToken,
                    payload => Newtonsoft.Json.Linq.JObject.Parse(payload).Value<string>("position_confidence") == "manually_corrected")).Payload);
            Assert.NotNull(correctedAttributes.Value<DateTime?>("last_position_correction"));

            var calibrationAt = DateTimeOffset.UtcNow;
            coverService.SetState(new TimedCoverSnapshot(100, 100, CoverMotionState.Open,
                CoverPositionConfidence.Estimated, null, true, correctedAt, calibrationAt, null, calibrationAt));
            await bridge.PublishTimedCoverStatesAsync(coverService.GetStates(), cancellationToken);
            var calibratedAttributes = Newtonsoft.Json.Linq.JObject.Parse(
                (await collector.ReadAsync("bridge/sf_100/timed/attributes", cancellationToken,
                    payload => Newtonsoft.Json.Linq.JObject.Parse(payload).Value<string>("calibration_status") == "endstop_calibrated")).Payload);
            Assert.Equal(calibrationAt.UtcDateTime, calibratedAttributes.Value<DateTime?>("last_endstop_calibration"));

            await observer.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task NewerStateRevisionSupersedesSynchronizationAlreadyInProgress()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var broker = await IsolatedBroker.StartAsync();
        var dataPath = CreateDataDirectory();
        var publishPaused = NewSignal();
        var resumePublish = NewSignal();
        var pauseFirstState = 0;
        broker.Server.InterceptingPublishAsync += async args =>
        {
            if (args.ApplicationMessage.Topic == "bridge/sf_100/state" &&
                Interlocked.CompareExchange(ref pauseFirstState, 1, 0) == 0)
            {
                publishPaused.TrySetResult();
                await resumePublish.Task.WaitAsync(cancellationToken);
            }
        };

        try
        {
            var bridge = CreateBridge(broker.Port, dataPath);
            await using var bridgeLifetime = bridge;
            var connected = NewSignal();
            bridge.ConnectionStateChanged += (_, state) =>
            {
                if (state) connected.TrySetResult();
            };
            await bridge.Start(cancellationToken);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

            using var observer = new MqttClientFactory().CreateMqttClient();
            var messages = Channel.CreateUnbounded<ReceivedMessage>();
            observer.ApplicationMessageReceivedAsync += args =>
            {
                messages.Writer.TryWrite(new ReceivedMessage(
                    args.ApplicationMessage.Topic,
                    Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()),
                    args.ApplicationMessage.Retain));
                return Task.CompletedTask;
            };
            await observer.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"revision-observer-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await observer.SubscribeAsync(new MqttTopicFilterBuilder()
                .WithTopic("bridge/sf_100/state")
                .WithRetainAsPublished()
                .Build(), cancellationToken);
            var messageCollector = new MessageCollector(messages.Reader);

            bridge.MarkStateRevision(1);
            var staleSynchronization = bridge.SynchronizeAsync(
                [CreateDeviceMaster(hasValues: true, value: 1)], 1, includeDiscovery: true, cancellationToken);
            await publishPaused.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

            bridge.MarkStateRevision(2);
            resumePublish.TrySetResult();
            Assert.False(await staleSynchronization.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));

            Assert.True(await bridge.SynchronizeAsync(
                [CreateDeviceMaster(hasValues: true, value: 0)], 2, includeDiscovery: false, cancellationToken));
            var currentState = await messageCollector.ReadAsync("bridge/sf_100/state", cancellationToken,
                payload => payload == "Off");
            Assert.True(currentState.Retained);

            await observer.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            resumePublish.TrySetResult();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task RetainedAndMalformedActuatorCommandsAreRejected()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var broker = await IsolatedBroker.StartAsync();
        var dataPath = CreateDataDirectory();
        try
        {
            var bridge = CreateBridge(broker.Port, dataPath);
            await using var bridgeLifetime = bridge;
            var connected = NewSignal();
            bridge.ConnectionStateChanged += (_, state) =>
            {
                if (state) connected.TrySetResult();
            };
            await bridge.Start(cancellationToken);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

            var command = new TaskCompletionSource<(int DeviceId, string? Kind, string Payload)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = new ConcurrentQueue<(int DeviceId, string? Kind, string Payload)>();
            bridge.RelayAction = (id, kind, payload) =>
            {
                var received = (id, kind, payload);
                calls.Enqueue(received);
                command.TrySetResult(received);
                return Task.FromResult(true);
            };

            using var publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"command-publisher-{Guid.NewGuid():N}")
                .Build(), cancellationToken);

            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/set")
                .WithPayload("1")
                .WithRetainFlag()
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(), cancellationToken);
            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/kind/extra/set")
                .WithPayload("1")
                .Build(), cancellationToken);
            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/rollingShutter/set")
                .WithPayload(Array.Empty<byte>())
                .Build(), cancellationToken);
            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/rollingShutter/set")
                .WithPayload("Open")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(), cancellationToken);

            var relayed = await command.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            Assert.Equal((100, "rollingShutter", "Open"), relayed);
            Assert.Single(calls);

            await publisher.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task RetainedCommandReplayIsRejectedWithMqtt311()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var broker = await IsolatedBroker.StartAsync();
        var dataPath = CreateDataDirectory();
        try
        {
            using var publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"mqtt311-publisher-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/rollingShutter/set")
                .WithPayload("stale")
                .WithRetainFlag()
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(), cancellationToken);

            var bridge = CreateBridge(broker.Port, dataPath, "V311", allowMqtt311ActuatorCommands: true);
            await using var bridgeLifetime = bridge;
            var connected = NewSignal();
            var calls = new ConcurrentQueue<string>();
            var freshCommand = NewSignal<string>();
            bridge.RelayAction = (_, _, payload) =>
            {
                calls.Enqueue(payload);
                if (payload == "fresh") freshCommand.TrySetResult(payload);
                return Task.FromResult(true);
            };
            bridge.ConnectionStateChanged += (_, state) =>
            {
                if (state) connected.TrySetResult();
            };
            await bridge.Start(cancellationToken);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/rollingShutter/set")
                .WithPayload("fresh")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(), cancellationToken);
            Assert.Equal("fresh", await freshCommand.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken));
            Assert.Equal(["fresh"], calls.ToArray());

            await publisher.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task InitialSyncClearsStaleRetainedSubdeviceTopicsFromPreviousProcess()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var broker = await IsolatedBroker.StartAsync();
        var dataPath = CreateDataDirectory();
        try
        {
            using var publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"manifest-seed-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/retired")
                .WithPayload("obsolete")
                .WithRetainFlag()
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(), cancellationToken);
            File.WriteAllText(Path.Combine(dataPath, BridgeMqttClient.StateTopicManifestFile),
                "[\"bridge/sf_100/retired\"]");

            var bridge = CreateBridge(broker.Port, dataPath);
            await using var bridgeLifetime = bridge;
            var connected = NewSignal();
            bridge.ConnectionStateChanged += (_, state) =>
            {
                if (state) connected.TrySetResult();
            };
            await bridge.Start(cancellationToken);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            bridge.MarkStateRevision(1);
            Assert.True(await bridge.SynchronizeAsync([CreateDeviceMaster(hasValues: false)], 1,
                includeDiscovery: true, cancellationToken));

            using var observer = new MqttClientFactory().CreateMqttClient();
            var received = Channel.CreateUnbounded<ReceivedMessage>();
            observer.ApplicationMessageReceivedAsync += args =>
            {
                received.Writer.TryWrite(new ReceivedMessage(
                    args.ApplicationMessage.Topic,
                    Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()),
                    args.ApplicationMessage.Retain));
                return Task.CompletedTask;
            };
            await observer.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"manifest-observer-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await observer.SubscribeAsync(new MqttTopicFilterBuilder()
                .WithTopic("bridge/sf_100/#")
                .WithRetainAsPublished()
                .Build(), cancellationToken);
            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/sentinel")
                .WithPayload("end-of-replay")
                .Build(), cancellationToken);

            var observed = new List<ReceivedMessage>();
            while (true)
            {
                var message = await received.Reader.ReadAsync(cancellationToken).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                observed.Add(message);
                if (message.Topic == "bridge/sf_100/sentinel") break;
            }

            Assert.DoesNotContain(observed, x => x.Topic == "bridge/sf_100/retired" && x.Payload == "obsolete");
            await observer.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
            await publisher.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task ApplicationLastWillPublishesRetainedOfflineAtQosOne()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var broker = await IsolatedBroker.StartAsync();
        var dataPath = CreateDataDirectory();
        try
        {
            var bridge = CreateBridge(broker.Port, dataPath);
            await using var bridgeLifetime = bridge;
            using var subscriber = new MqttClientFactory().CreateMqttClient();
            var willReceived = NewSignal<(string Payload, bool Retained, MqttQualityOfServiceLevel QualityOfServiceLevel)>();
            subscriber.ApplicationMessageReceivedAsync += args =>
            {
                if (args.ApplicationMessage.Topic == "bridge/bridge/state")
                {
                    willReceived.TrySetResult((
                        Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()),
                        args.ApplicationMessage.Retain,
                        args.ApplicationMessage.QualityOfServiceLevel));
                }
                return Task.CompletedTask;
            };
            await subscriber.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"will-subscriber-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await subscriber.SubscribeAsync(new MqttTopicFilterBuilder()
                .WithTopic("bridge/bridge/state")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainAsPublished()
                .Build(), cancellationToken);

            using (var publisher = new MqttClientFactory().CreateMqttClient())
            {
                await publisher.ConnectAsync(bridge.CreateClientOptions(), cancellationToken);
            }

            var will = await willReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            Assert.Equal("offline", will.Payload);
            Assert.True(will.Retained);
            Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, will.QualityOfServiceLevel);

            await subscriber.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }

    private static BridgeMqttClient CreateBridge(
        int port,
        string dataPath,
        string protocolVersion = "V500",
        bool allowMqtt311ActuatorCommands = false)
    {
        File.WriteAllText(Path.Combine(dataPath, BridgeMqttClient.DeviceMapFile), """
            [{"Id":100,"Type":"switch"}]
            """);
        var configuration = new MqttConfiguration
        {
            Enabled = true,
            DataPath = dataPath,
            BaseTopic = "bridge",
            Server = IPAddress.Loopback.ToString(),
            Port = port,
            ProtocolVersion = protocolVersion,
            AllowMqtt311ActuatorCommands = allowMqtt311ActuatorCommands
        };
        var options = Options.Create(configuration);
        var templates = new SmartFriends.Mqtt.TypeTemplateEngine(options);
        return new BridgeMqttClient(options, NullLogger<BridgeMqttClient>.Instance, templates);
    }

    private static BridgeMqttClient CreateTimedBridge(int port, string dataPath, ITimedCoverService coverService, string? deviceMap = null)
    {
        File.WriteAllText(Path.Combine(dataPath, BridgeMqttClient.DeviceMapFile), deviceMap ?? """
            [{"Id":100,"Type":"cover","Class":"shutter","Parameters":{"name":"Study blind","icon":"mdi:blinds","command_topic":"wrong/command","position_topic":"wrong/position","position_template":"{{ 100 - value }}"},"PositionTracking":{"Mode":"Timed","OpenDurationSeconds":24.5,"CloseDurationSeconds":22.8}}]
            """);
        var options = Options.Create(new MqttConfiguration
        {
            Enabled = true,
            DataPath = dataPath,
            BaseTopic = "bridge",
            Server = IPAddress.Loopback.ToString(),
            Port = port,
            ProtocolVersion = "V500"
        });
        var templates = new SmartFriends.Mqtt.TypeTemplateEngine(options);
        return new BridgeMqttClient(options, NullLogger<BridgeMqttClient>.Instance, templates, coverService);
    }

    private static DeviceMaster CreateTimedCoverMaster(int deviceId = 100)
    {
        var motor = new DeviceInfo
        {
            DeviceId = deviceId + 1000,
            DeviceName = "Study blind motor",
            MasterDeviceId = 0,
            RoomId = 1,
            Manufacturer = "Maker",
            ProductDesignation = "Rolling shutter",
            Definition = new DeviceDefinition
            {
                DeviceDesignation = "study-blind",
                DeviceType = new DeviceType
                {
                    Kind = "rollingShutter",
                    SwitchingValues =
                    [
                        new SwitchingValue { Name = "Up", Value = 1 },
                        new SwitchingValue { Name = "Down", Value = 2 },
                        new SwitchingValue { Name = "Stop", Value = 3 }
                    ]
                }
            }
        };
        return new DeviceMaster(deviceId, new RoomInfo { RoomId = 1, RoomName = "Study" }, [motor]);
    }

    private static DeviceMaster CreateNativeCoverMaster(int deviceId)
    {
        var motor = new DeviceInfo
        {
            DeviceId = deviceId + 1000,
            DeviceName = "Native blind motor",
            MasterDeviceId = 0,
            RoomId = 1,
            Manufacturer = "Maker",
            Definition = new DeviceDefinition
            {
                DeviceDesignation = "native-blind",
                DeviceType = new DeviceType
                {
                    Kind = "rollingShutter",
                    SwitchingValues =
                    [
                        new SwitchingValue { Name = "Up", Value = 1 },
                        new SwitchingValue { Name = "Down", Value = 2 },
                        new SwitchingValue { Name = "Stop", Value = 3 }
                    ]
                }
            }
        };
        var position = new DeviceInfo
        {
            DeviceId = deviceId + 2000,
            DeviceName = "Native blind position",
            MasterDeviceId = deviceId,
            FirstLevel = true,
            RoomId = 1,
            Definition = new DeviceDefinition
            {
                DeviceDesignation = "native-position",
                DeviceType = new DeviceType { Kind = "position", Min = 0, Max = 100 }
            }
        };
        var master = new DeviceMaster(deviceId, new RoomInfo { RoomId = 1, RoomName = "Study" }, [motor, position]);
        master.SetValues(
            new DeviceValue { DeviceId = motor.DeviceId, MasterDeviceId = deviceId, Value = new FuzzyValue("Stop") },
            new DeviceValue { DeviceId = position.DeviceId, MasterDeviceId = deviceId, Value = new FuzzyValue(37L) });
        return master;
    }

    private static DeviceMaster CreateDeviceMaster(bool hasValues, long value = 1)
    {
        var masterDevice = new DeviceInfo
        {
            DeviceId = 100,
            DeviceName = "Demo Light",
            MasterDeviceId = 0,
            RoomId = 1,
            Manufacturer = "Maker",
            Definition = new DeviceDefinition
            {
                DeviceDesignation = "demo-switch",
                DeviceType = new DeviceType
                {
                    Kind = "switch",
                    SwitchingValues = [new SwitchingValue { Name = "Off", Value = 0 }, new SwitchingValue { Name = "On", Value = 1 }]
                }
            }
        };
        var brightnessDevice = new DeviceInfo
        {
            DeviceId = 101,
            DeviceName = "Brightness",
            MasterDeviceId = 100,
            RoomId = 1,
            Definition = new DeviceDefinition
            {
                DeviceDesignation = "demo-brightness",
                DeviceType = new DeviceType { Kind = "brightness", Min = 0, Max = 100 }
            }
        };
        var master = new DeviceMaster(100, new RoomInfo { RoomId = 1, RoomName = "Living Room" }, [masterDevice, brightnessDevice]);
        if (hasValues)
        {
            master.SetValues(
                new DeviceValue { DeviceId = 100, MasterDeviceId = 100, Value = new FuzzyValue(value) },
                new DeviceValue { DeviceId = 101, MasterDeviceId = 100, Value = new FuzzyValue(75L) });
        }

        return master;
    }

    private sealed class MessageCollector(ChannelReader<ReceivedMessage> messages)
    {
        private readonly List<ReceivedMessage> _bufferedMessages = [];

        public async Task<ReceivedMessage> ReadAsync(
            string topic,
            CancellationToken cancellationToken,
            Func<string, bool>? payloadPredicate = null)
        {
            while (true)
            {
                var match = _bufferedMessages.FindIndex(message => message.Topic == topic && (payloadPredicate?.Invoke(message.Payload) ?? true));
                if (match >= 0)
                {
                    var message = _bufferedMessages[match];
                    _bufferedMessages.RemoveAt(match);
                    return message;
                }

                var received = await messages.ReadAsync(cancellationToken).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                _bufferedMessages.Add(received);
            }
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource<T> NewSignal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static string CreateDataDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"smartfriends-mqtt-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed record ReceivedMessage(string Topic, string Payload, bool Retained);

    private sealed class FakeTimedCoverService : ITimedCoverService
    {
        private readonly object _gate = new();
        private readonly Dictionary<int, TimedCoverSnapshot> _states;

        public FakeTimedCoverService(TimedCoverSnapshot state, params TimedCoverSnapshot[] additionalStates) =>
            _states = new[] { state }.Concat(additionalStates).ToDictionary(x => x.DeviceId);

        public event EventHandler<TimedCoverSnapshot>? StateChanged { add { } remove { } }
        public TaskCompletionSource<(int DeviceId, string? Kind, string Payload)> NextCommand { get; private set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsManaged(int deviceId) { lock (_gate) return _states.ContainsKey(deviceId); }
        public bool IsTimedCover(int deviceId) { lock (_gate) return _states.ContainsKey(deviceId); }
        public string? GetConfigurationError(int deviceId) => null;
        public TimedCoverSnapshot? GetState(int deviceId) { lock (_gate) return _states.GetValueOrDefault(deviceId); }
        public IReadOnlyList<TimedCoverSnapshot> GetStates() { lock (_gate) return _states.Values.OrderBy(x => x.DeviceId).ToArray(); }
        public Task<bool> CorrectPositionAsync(int deviceId, double position, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> CalibrateToEndstopAsync(int deviceId, CoverEndpoint endpoint, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<bool> HandleCommandAsync(int deviceId, string? kind, string payload, CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<(int DeviceId, string? Kind, string Payload)> signal;
            lock (_gate)
            {
                signal = NextCommand;
                NextCommand = NewCommandSignal();
            }
            signal.TrySetResult((deviceId, kind, payload));
            return Task.FromResult(true);
        }

        public void SetState(TimedCoverSnapshot newState)
        {
            lock (_gate) _states[newState.DeviceId] = newState;
        }

        public TaskCompletionSource<(int DeviceId, string? Kind, string Payload)> NewCommandSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class IsolatedBroker : IAsyncDisposable
    {
        private readonly MqttServer _server;
        public int Port { get; }

        private IsolatedBroker(MqttServer server, int port)
        {
            _server = server;
            Port = port;
        }

        public MqttServer Server => _server;

        public static async Task<IsolatedBroker> StartAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
                .WithDefaultEndpoint()
                .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
                .WithDefaultEndpointPort(port)
                .Build());
            await server.StartAsync();
            return new IsolatedBroker(server, port);
        }

        public async ValueTask DisposeAsync()
        {
            await _server.StopAsync();
            _server.Dispose();
        }
    }
}

using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using SmartFriends.Api;
using SmartFriends.Api.Models;
using SmartFriends.Api.Models.Commands;
using SmartFriends.Covers;
using SmartFriends.Covers.Configuration;
using SmartFriends.Covers.Models;
using SmartFriends.Covers.Persistence;
using SmartFriends.Host;
using SmartFriends.Host.Controllers;
using SmartFriends.Mqtt;
using SmartFriends.Mqtt.Models;
using Xunit;
using BridgeMqttClient = SmartFriends.Mqtt.MqttClient;

namespace SmartFriends.Integration.Tests;

public sealed class MqttLifecycleIntegrationTests
{
    [Fact]
    public async Task CombinedReadinessBirthAndBrokerReconnectRestoreRetainedState()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var broker = await IsolatedBroker.StartAsync();
        var dataPath = Path.Combine(Path.GetTempPath(), $"smartfriends-lifecycle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);
        File.WriteAllText(Path.Combine(dataPath, BridgeMqttClient.DeviceMapFile), """
            [{"Id":100,"Type":"switch"}]
            """);

        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var sessionClient = new FakeSessionClient();
        using var session = new Session(Options.Create(new Configuration { RefreshIntervalSeconds = 3_600 }),
            new CapturingLogger<Session>(logs), sessionClient);
        var readiness = Channel.CreateUnbounded<bool>();
        session.ReadinessChanged += (_, isReady) => readiness.Writer.TryWrite(isReady);
        await session.StartAsync(cancellationToken);
        Assert.True(await ReadReadinessAsync(readiness.Reader, expected: true, cancellationToken));

        var mqttConfig = new MqttConfiguration
        {
            Enabled = true,
            DataPath = dataPath,
            BaseTopic = "bridge",
            Server = IPAddress.Loopback.ToString(),
            Port = broker.Port,
            ProtocolVersion = "V500"
        };
        var options = Options.Create(mqttConfig);
        var mqtt = new BridgeMqttClient(options, new CapturingLogger<BridgeMqttClient>(logs), new TypeTemplateEngine(options));
        await using var mqttLifetime = mqtt;
        var service = new MqttClientService(new CapturingLogger<MqttClientService>(logs), session, options, mqtt);
        await using var serviceLifetime = service;

        try
        {
            using var observer = new MqttClientFactory().CreateMqttClient();
            var messages = Channel.CreateUnbounded<ReceivedMessage>();
            var messageCollector = new MessageCollector(messages.Reader);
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
                .WithClientId($"lifecycle-observer-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await SubscribeAsync(observer, cancellationToken);

            var firstReconnect = NewSignal();
            var secondReconnect = NewSignal();
            var disconnected = NewSignal();
            var secondDisconnect = NewSignal();
            var connectionCount = 0;
            var disconnectionCount = 0;
            mqtt.ConnectionStateChanged += (_, connected) =>
            {
                if (connected)
                {
                    var count = Interlocked.Increment(ref connectionCount);
                    if (count == 2) firstReconnect.TrySetResult();
                    if (count == 3) secondReconnect.TrySetResult();
                }
                else if (Volatile.Read(ref connectionCount) > 0)
                {
                    var count = Interlocked.Increment(ref disconnectionCount);
                    if (count == 1) disconnected.TrySetResult();
                    if (count == 2) secondDisconnect.TrySetResult();
                }
            };

            await service.StartAsync(cancellationToken);
            var discovery = await messageCollector.ReadAsync("homeassistant/switch/sf_100/switch/config", cancellationToken);
            Assert.True(discovery.Retained);
            Assert.Equal("On", (await messageCollector.ReadAsync("bridge/sf_100/state", cancellationToken, "On")).Payload);
            var initialOnline = await messageCollector.ReadAsync("bridge/bridge/state", cancellationToken, "online");
            Assert.True(initialOnline.Retained);

            sessionClient.PublishDeviceUpdate(0);
            Assert.Equal("Off", (await messageCollector.ReadAsync("bridge/sf_100/state", cancellationToken, "Off")).Payload);
            Assert.Equal("Off", session.GetDevice(100)?.State?.Value);

            using var homeAssistant = new MqttClientFactory().CreateMqttClient();
            await homeAssistant.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"ha-birth-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await homeAssistant.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("homeassistant/status")
                .WithPayload("online")
                .Build(), cancellationToken);
            Assert.Equal("Off", (await messageCollector.ReadAsync("bridge/sf_100/state", cancellationToken, "Off")).Payload);

            await observer.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
            await broker.StopAsync();
            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await broker.RestartAsync();

            using var postReconnectObserver = new MqttClientFactory().CreateMqttClient();
            var postReconnectMessages = Channel.CreateUnbounded<ReceivedMessage>();
            var postReconnectCollector = new MessageCollector(postReconnectMessages.Reader);
            postReconnectObserver.ApplicationMessageReceivedAsync += args =>
            {
                postReconnectMessages.Writer.TryWrite(new ReceivedMessage(
                    args.ApplicationMessage.Topic,
                    Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()),
                    args.ApplicationMessage.Retain));
                return Task.CompletedTask;
            };
            await postReconnectObserver.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"post-reconnect-observer-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await SubscribeAsync(postReconnectObserver, cancellationToken);
            await firstReconnect.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

            Assert.Equal("Off", session.GetDevice(100)?.State?.Value);
            var retainedOnline = await postReconnectCollector.ReadAsync("bridge/bridge/state", cancellationToken, "online");
            ReceivedMessage retainedState;
            try
            {
                retainedState = await postReconnectCollector.ReadAsync("bridge/sf_100/state", cancellationToken, "Off");
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"MQTT reconnect diagnostics: {string.Join(" | ", logs)}", exception);
            }
            var retainedDiscovery = await postReconnectCollector.ReadAsync("homeassistant/switch/sf_100/switch/config", cancellationToken);
            Assert.True(retainedOnline.Retained);
            Assert.True(retainedState.Retained);
            Assert.True(retainedDiscovery.Retained);

            using var retainedVerifier = new MqttClientFactory().CreateMqttClient();
            var retainedMessages = Channel.CreateUnbounded<ReceivedMessage>();
            var retainedCollector = new MessageCollector(retainedMessages.Reader);
            retainedVerifier.ApplicationMessageReceivedAsync += args =>
            {
                retainedMessages.Writer.TryWrite(new ReceivedMessage(
                    args.ApplicationMessage.Topic,
                    Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()),
                    args.ApplicationMessage.Retain));
                return Task.CompletedTask;
            };
            await retainedVerifier.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"retained-verifier-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await SubscribeAsync(retainedVerifier, cancellationToken);
            var persistedState = await retainedCollector.ReadAsync("bridge/sf_100/state", cancellationToken, "Off");
            Assert.True(persistedState.Retained);

            await broker.StopAsync();
            await secondDisconnect.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await broker.RestartAsync();
            using var finalObserver = new MqttClientFactory().CreateMqttClient();
            var finalMessages = Channel.CreateUnbounded<ReceivedMessage>();
            var finalCollector = new MessageCollector(finalMessages.Reader);
            finalObserver.ApplicationMessageReceivedAsync += args =>
            {
                finalMessages.Writer.TryWrite(new ReceivedMessage(
                    args.ApplicationMessage.Topic,
                    Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()),
                    args.ApplicationMessage.Retain));
                return Task.CompletedTask;
            };
            await finalObserver.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"second-reconnect-observer-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await SubscribeAsync(finalObserver, cancellationToken);
            await secondReconnect.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            var secondOnline = await finalCollector.ReadAsync("bridge/bridge/state", cancellationToken, "online");
            Assert.True(secondOnline.Retained);
            var secondState = await finalCollector.ReadAsync("bridge/sf_100/state", cancellationToken, "Off");
            Assert.True(secondState.Retained);

            sessionClient.SetRemoteValue(1);
            sessionClient.DisconnectUnexpectedly();
            Assert.False(session.Ready);
            Assert.False(await ReadReadinessAsync(readiness.Reader, expected: false, cancellationToken));
            var sourceOffline = await finalCollector.ReadAsync("bridge/bridge/state", cancellationToken, "offline");
            Assert.True(sourceOffline.Retained);

            Assert.True(await ReadReadinessAsync(readiness.Reader, expected: true, cancellationToken));
            Assert.Equal("On", (await finalCollector.ReadAsync("bridge/sf_100/state", cancellationToken, "On")).Payload);
            var recoveredOnline = await finalCollector.ReadAsync("bridge/bridge/state", cancellationToken, "online");
            Assert.True(recoveredOnline.Retained);

            if (homeAssistant.IsConnected) await homeAssistant.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
            if (finalObserver.IsConnected) await finalObserver.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            await session.StopAsync(CancellationToken.None);
            await mqtt.Close(CancellationToken.None);
            await broker.StopAsync();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task MqttTimedCoverCommandsUseTheCoordinatorAndPublishItsEstimatedState()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var broker = await IsolatedBroker.StartAsync();
        var dataPath = Path.Combine(Path.GetTempPath(), $"smartfriends-timed-lifecycle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);
        File.WriteAllText(Path.Combine(dataPath, BridgeMqttClient.DeviceMapFile), """
            [{"Id":100,"Type":"cover","Class":"shutter","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":10,"CloseDurationSeconds":12,"EndstopMarginSeconds":0,"EndpointStrategy":"HardwareEndstop"}}]
            """);

        using var sessionClient = new FakeSessionClient(useRollingShutter: true);
        using var session = new Session(Options.Create(new Configuration { RefreshIntervalSeconds = 3_600 }),
            NullLogger<Session>.Instance, sessionClient);
        var readiness = Channel.CreateUnbounded<bool>();
        session.ReadinessChanged += (_, ready) => readiness.Writer.TryWrite(ready);
        await session.StartAsync(cancellationToken);
        Assert.True(await ReadReadinessAsync(readiness.Reader, expected: true, cancellationToken));

        await using var coordinator = new TimedCoverCoordinator(new SessionCoverAdapter(session),
            new PositionStateStore(dataPath, NullLogger<PositionStateStore>.Instance),
            new CoverConfigurationLoader(NullLogger<CoverConfigurationLoader>.Instance),
            dataPath, NullLogger<TimedCoverCoordinator>.Instance);
        await coordinator.StartAsync(cancellationToken);

        var mqttConfig = new MqttConfiguration
        {
            Enabled = true,
            DataPath = dataPath,
            BaseTopic = "bridge",
            Server = IPAddress.Loopback.ToString(),
            Port = broker.Port,
            ProtocolVersion = "V500"
        };
        var mqttOptions = Options.Create(mqttConfig);
        var mqtt = new BridgeMqttClient(mqttOptions, NullLogger<BridgeMqttClient>.Instance,
            new TypeTemplateEngine(mqttOptions), coordinator);
        await using var mqttLifetime = mqtt;
        var service = new MqttClientService(NullLogger<MqttClientService>.Instance, session, mqttOptions, mqtt, coordinator);
        await using var serviceLifetime = service;

        try
        {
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
                .WithClientId($"timed-lifecycle-observer-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await SubscribeAsync(observer, cancellationToken);
            var collector = new MessageCollector(messages.Reader);

            await service.StartAsync(cancellationToken);
            var discovery = await collector.ReadAsync("homeassistant/cover/sf_100/shutter/config", cancellationToken);
            Assert.True(discovery.Retained);
            Assert.Equal("online", (await collector.ReadAsync("bridge/bridge/state", cancellationToken, "online")).Payload);

            Assert.True(await coordinator.CorrectPositionAsync(100, 25, cancellationToken));
            Assert.Equal("25.0", (await collector.ReadAsync("bridge/sf_100/timed/position", cancellationToken,
                payloadPredicate: payload => payload == "25.0")).Payload);
            var correctedAttributes = Newtonsoft.Json.Linq.JObject.Parse(
                (await collector.ReadAsync("bridge/sf_100/timed/attributes", cancellationToken,
                    payloadPredicate: payload => Newtonsoft.Json.Linq.JObject.Parse(payload)
                        .Value<string>("position_confidence") == "manually_corrected")).Payload);
            Assert.NotNull(correctedAttributes.Value<DateTime?>("last_position_correction"));
            var priorSmartFriendsCommands = sessionClient.SentCommands.Count;
            using var publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"timed-lifecycle-publisher-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/position/set")
                .WithPayload("50")
                .Build(), cancellationToken);

            await WaitUntilAsync(() => coordinator.GetState(100) is
            { Motion: SmartFriends.Covers.Models.CoverMotionState.Opening, TargetPosition: 50 });
            await WaitUntilAsync(() => sessionClient.SentCommands.Count == priorSmartFriendsCommands + 1);
            Assert.IsType<SetDeviceValue>(sessionClient.SentCommands.Last());
            Assert.Equal("opening", (await collector.ReadAsync("bridge/sf_100/timed/state", cancellationToken,
                payloadPredicate: payload => payload == "opening")).Payload);
            var publishedPosition = double.Parse(
                (await collector.ReadAsync("bridge/sf_100/timed/position", cancellationToken,
                    payloadPredicate: payload => double.TryParse(payload, out var value) && value >= 25)).Payload,
                System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(publishedPosition, 25, 50);

            var beforeEndpointCommand = sessionClient.SentCommands.Count;
            await publisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/rollingShutter/set")
                .WithPayload("Up")
                .Build(), cancellationToken);
            await WaitUntilAsync(() => coordinator.GetState(100) is
            { Motion: SmartFriends.Covers.Models.CoverMotionState.Opening, TargetPosition: 100 }
                && sessionClient.SentCommands.Count == beforeEndpointCommand + 1);
            var endpointAttributes = Newtonsoft.Json.Linq.JObject.Parse(
                (await collector.ReadAsync("bridge/sf_100/timed/attributes", cancellationToken,
                    payloadPredicate: payload => Newtonsoft.Json.Linq.JObject.Parse(payload).Value<double?>("target_position") == 100)).Payload);
            Assert.Equal(100, endpointAttributes.Value<double?>("target_position"));
            Assert.DoesNotContain(sessionClient.SentCommands.OfType<SetDeviceValue>(), command => command.Value == 3);

            await publisher.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
            await observer.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            await coordinator.StopAsync(CancellationToken.None);
            await session.StopAsync(CancellationToken.None);
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task PushMovementDuringSessionRefreshRemainsAuthoritativeForTheTimedCoordinator()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dataPath = Path.Combine(Path.GetTempPath(), $"smartfriends-refresh-cover-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);
        File.WriteAllText(Path.Combine(dataPath, BridgeMqttClient.DeviceMapFile), """
            [{"Id":100,"Type":"cover","Class":"shutter","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":10,"CloseDurationSeconds":12,"EndstopMarginSeconds":0}}]
            """);

        using var sessionClient = new FakeSessionClient(useRollingShutter: true);
        using var session = new Session(Options.Create(new Configuration { RefreshIntervalSeconds = 3_600 }),
            NullLogger<Session>.Instance, sessionClient);
        var readiness = Channel.CreateUnbounded<bool>();
        session.ReadinessChanged += (_, ready) => readiness.Writer.TryWrite(ready);
        await session.StartAsync(cancellationToken);
        Assert.True(await ReadReadinessAsync(readiness.Reader, expected: true, cancellationToken));
        await using var coordinator = new TimedCoverCoordinator(new SessionCoverAdapter(session),
            new PositionStateStore(dataPath, NullLogger<PositionStateStore>.Instance),
            new CoverConfigurationLoader(NullLogger<CoverConfigurationLoader>.Instance),
            dataPath, NullLogger<TimedCoverCoordinator>.Instance);
        await coordinator.StartAsync(cancellationToken);
        Assert.True(await coordinator.CorrectPositionAsync(100, 50, cancellationToken));

        var refreshStarted = NewSignal();
        var releaseRefresh = new TaskCompletionSource<Message?>(TaskCreationOptions.RunContinuationsAsynchronously);
        sessionClient.ResponseHandler = (_, _) =>
        {
            refreshStarted.TrySetResult();
            return releaseRefresh.Task;
        };
        var refresh = session.RefreshDevices(cancellationToken);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        sessionClient.PublishDeviceUpdate(2);
        await WaitUntilAsync(() => coordinator.GetState(100) is
        { Motion: SmartFriends.Covers.Models.CoverMotionState.Uncertain }
            && coordinator.GetState(100)!.Diagnostic?.Contains("external Down", StringComparison.Ordinal) == true);

        releaseRefresh.TrySetResult(FakeSessionClient.CreateCoverFullRefresh(3));
        await refresh;

        Assert.Equal("Down", session.GetDevice(100)?.State?.Value);
        Assert.Equal(CoverPositionConfidence.Uncertain, coordinator.GetState(100)!.Confidence);
        Assert.Empty(sessionClient.SentCommands.OfType<SetDeviceValue>());
        await coordinator.StopAsync(cancellationToken);
        Directory.Delete(dataPath, recursive: true);
    }

    [Fact]
    public async Task ExistingNativeRestSetStillUsesTheSmartFriendsSessionCommandPath()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dataPath = Path.Combine(Path.GetTempPath(), $"smartfriends-native-rest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);
        File.WriteAllText(Path.Combine(dataPath, BridgeMqttClient.DeviceMapFile), """
            [{"Id":100,"Type":"cover","Class":"shutter"}]
            """);

        using var sessionClient = new FakeSessionClient(useRollingShutter: true);
        using var session = new Session(Options.Create(new Configuration { RefreshIntervalSeconds = 3_600 }),
            NullLogger<Session>.Instance, sessionClient);
        var readiness = Channel.CreateUnbounded<bool>();
        session.ReadinessChanged += (_, ready) => readiness.Writer.TryWrite(ready);
        await session.StartAsync(cancellationToken);
        Assert.True(await ReadReadinessAsync(readiness.Reader, expected: true, cancellationToken));
        await using var coordinator = new TimedCoverCoordinator(new SessionCoverAdapter(session),
            new PositionStateStore(dataPath, NullLogger<PositionStateStore>.Instance),
            new CoverConfigurationLoader(NullLogger<CoverConfigurationLoader>.Instance),
            dataPath, NullLogger<TimedCoverCoordinator>.Instance);
        await coordinator.StartAsync(cancellationToken);
        var controller = new SmartFriendsController(NullLogger<SmartFriendsController>.Instance, session, coordinator);

        Assert.False(coordinator.IsTimedCover(100));
        Assert.True(await controller.Set(100, "rollingShutter", "Up", cancellationToken));
        var command = Assert.IsType<SetDeviceValue>(Assert.Single(sessionClient.SentCommands.OfType<SetDeviceValue>()));
        Assert.Equal(1, command.Value);
        await coordinator.StopAsync(cancellationToken);
        Directory.Delete(dataPath, recursive: true);
    }

    [Fact]
    public async Task HardwareEndstopObservationSurvivesMqttOutageAndReconnectRestoresActiveAndCompletedState()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var broker = await IsolatedBroker.StartAsync();
        var dataPath = Path.Combine(Path.GetTempPath(), $"smartfriends-timed-reconnect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataPath);
        File.WriteAllText(Path.Combine(dataPath, BridgeMqttClient.DeviceMapFile), """
            [{"Id":100,"Type":"cover","Class":"shutter","PositionTracking":{"Mode":"Timed","OpenDurationSeconds":8,"CloseDurationSeconds":1,"EndstopMarginSeconds":0,"UpdateIntervalMilliseconds":100,"EndpointStrategy":"HardwareEndstop"}}]
            """);

        using var sessionClient = new FakeSessionClient(useRollingShutter: true);
        using var session = new Session(Options.Create(new Configuration { RefreshIntervalSeconds = 3_600 }),
            NullLogger<Session>.Instance, sessionClient);
        var readiness = Channel.CreateUnbounded<bool>();
        session.ReadinessChanged += (_, ready) => readiness.Writer.TryWrite(ready);
        await session.StartAsync(cancellationToken);
        Assert.True(await ReadReadinessAsync(readiness.Reader, expected: true, cancellationToken));

        await using var coordinator = new TimedCoverCoordinator(new SessionCoverAdapter(session),
            new PositionStateStore(dataPath, NullLogger<PositionStateStore>.Instance),
            new CoverConfigurationLoader(NullLogger<CoverConfigurationLoader>.Instance),
            dataPath, NullLogger<TimedCoverCoordinator>.Instance);
        await coordinator.StartAsync(cancellationToken);

        var mqttConfig = new MqttConfiguration
        {
            Enabled = true,
            DataPath = dataPath,
            BaseTopic = "bridge",
            Server = IPAddress.Loopback.ToString(),
            Port = broker.Port,
            ProtocolVersion = "V500",
            ReconnectMinimumSeconds = 2,
            ReconnectMaximumSeconds = 2
        };
        var mqttOptions = Options.Create(mqttConfig);
        var mqttLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var mqtt = new BridgeMqttClient(mqttOptions, new CapturingLogger<BridgeMqttClient>(mqttLogs),
            new TypeTemplateEngine(mqttOptions), coordinator);
        await using var mqttLifetime = mqtt;
        var service = new MqttClientService(new CapturingLogger<MqttClientService>(mqttLogs), session, mqttOptions, mqtt, coordinator);
        await using var serviceLifetime = service;
        var connectionChanges = Channel.CreateUnbounded<bool>();
        mqtt.ConnectionStateChanged += (_, connected) => connectionChanges.Writer.TryWrite(connected);

        try
        {
            await service.StartAsync(cancellationToken);
            await ReadConnectionStateAsync(connectionChanges.Reader, expected: true, cancellationToken);

            using var initialObserver = await ConnectObserverAsync(broker.Port, "timed-initial", cancellationToken);
            var initialMessages = Channel.CreateUnbounded<ReceivedMessage>();
            initialObserver.ApplicationMessageReceivedAsync += args =>
            {
                initialMessages.Writer.TryWrite(new ReceivedMessage(args.ApplicationMessage.Topic,
                    Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()), args.ApplicationMessage.Retain));
                return Task.CompletedTask;
            };
            await SubscribeAsync(initialObserver, cancellationToken);
            var initialCollector = new MessageCollector(initialMessages.Reader);
            Assert.Equal("online", (await initialCollector.ReadAsync("bridge/bridge/state", cancellationToken, "online")).Payload);

            Assert.True(await coordinator.CorrectPositionAsync(100, 0, cancellationToken));
            using var firstPublisher = new MqttClientFactory().CreateMqttClient();
            await firstPublisher.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"timed-open-publisher-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await firstPublisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/rollingShutter/set")
                .WithPayload("Up")
                .Build(), cancellationToken);
            await WaitUntilAsync(() => coordinator.GetState(100) is { Motion: SmartFriends.Covers.Models.CoverMotionState.Opening }
                && sessionClient.SentCommands.OfType<SetDeviceValue>().Count() == 1);

            await initialObserver.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
            await firstPublisher.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
            await broker.StopAsync();
            await ReadConnectionStateAsync(connectionChanges.Reader, expected: false, cancellationToken);
            await broker.RestartAsync();

            using var activeObserver = await ConnectObserverAsync(broker.Port, "timed-active-reconnect", cancellationToken);
            var activeMessages = Channel.CreateUnbounded<ReceivedMessage>();
            activeObserver.ApplicationMessageReceivedAsync += args =>
            {
                activeMessages.Writer.TryWrite(new ReceivedMessage(args.ApplicationMessage.Topic,
                    Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()), args.ApplicationMessage.Retain));
                return Task.CompletedTask;
            };
            await SubscribeAsync(activeObserver, cancellationToken);
            await ReadConnectionStateAsync(connectionChanges.Reader, expected: true, cancellationToken);
            var activeCollector = new MessageCollector(activeMessages.Reader);
            Assert.Equal("opening", (await activeCollector.ReadAsync("bridge/sf_100/timed/state", cancellationToken, "opening")).Payload);
            var activePosition = double.Parse((await activeCollector.ReadAsync("bridge/sf_100/timed/position", cancellationToken,
                payloadPredicate: payload => double.TryParse(payload, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var value) && value is > 0 and < 100)).Payload,
                System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(activePosition, 0.1, 99.9);
            Assert.DoesNotContain(sessionClient.SentCommands.OfType<SetDeviceValue>(), command => command.Value == 3);

            await WaitUntilAsync(() => coordinator.GetState(100) is { Motion: SmartFriends.Covers.Models.CoverMotionState.Open }
                && sessionClient.SentCommands.OfType<SetDeviceValue>().Count(command => command.Value == 3) == 0,
                TimeSpan.FromSeconds(10));
            Assert.Equal("open", (await activeCollector.ReadAsync("bridge/sf_100/timed/state", cancellationToken, "open")).Payload);
            Assert.Equal("100.0", (await activeCollector.ReadAsync("bridge/sf_100/timed/position", cancellationToken, "100.0")).Payload);

            Assert.True(await coordinator.CorrectPositionAsync(100, 100, cancellationToken));
            using var secondPublisher = new MqttClientFactory().CreateMqttClient();
            await secondPublisher.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), broker.Port)
                .WithClientId($"timed-close-publisher-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            await secondPublisher.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic("bridge/sf_100/rollingShutter/set")
                .WithPayload("Down")
                .Build(), cancellationToken);
            await WaitUntilAsync(() => coordinator.GetState(100) is { Motion: SmartFriends.Covers.Models.CoverMotionState.Closing }
                && sessionClient.SentCommands.OfType<SetDeviceValue>().Count() == 2);

            await activeObserver.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
            await secondPublisher.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
            await broker.StopAsync();
            await ReadConnectionStateAsync(connectionChanges.Reader, expected: false, cancellationToken);
            await WaitUntilAsync(() => coordinator.GetState(100) is { Motion: SmartFriends.Covers.Models.CoverMotionState.Closed }
                && sessionClient.SentCommands.OfType<SetDeviceValue>().Count(command => command.Value == 3) == 0);
            var commandCountAfterMove = sessionClient.SentCommands.OfType<SetDeviceValue>().Count();

            await broker.RestartAsync();
            using var completedObserver = await ConnectObserverAsync(broker.Port, "timed-completed-reconnect", cancellationToken);
            var completedMessages = Channel.CreateUnbounded<ReceivedMessage>();
            completedObserver.ApplicationMessageReceivedAsync += args =>
            {
                completedMessages.Writer.TryWrite(new ReceivedMessage(args.ApplicationMessage.Topic,
                    Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()), args.ApplicationMessage.Retain));
                return Task.CompletedTask;
            };
            await SubscribeAsync(completedObserver, cancellationToken);
            await ReadConnectionStateAsync(connectionChanges.Reader, expected: true, cancellationToken);
            var completedCollector = new MessageCollector(completedMessages.Reader);
            try
            {
                Assert.Equal("closed", (await completedCollector.ReadAsync("bridge/sf_100/timed/state", cancellationToken, "closed")).Payload);
                Assert.Equal("0.0", (await completedCollector.ReadAsync("bridge/sf_100/timed/position", cancellationToken, "0.0")).Payload);
                Assert.Equal("online", (await completedCollector.ReadAsync("bridge/bridge/state", cancellationToken, "online")).Payload);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    $"Final MQTT reconnect timed state missing. Runtime={coordinator.GetState(100)}; "
                    + $"TimedCover={coordinator.IsTimedCover(100)}; "
                    + $"Commands={string.Join(',', sessionClient.SentCommands.OfType<SetDeviceValue>().Select(x => x.Value))}; "
                    + $"Logs={string.Join(" | ", mqttLogs)}", exception);
            }
            Assert.Equal(commandCountAfterMove, sessionClient.SentCommands.OfType<SetDeviceValue>().Count());

            using var retainedObserver = await ConnectObserverAsync(broker.Port, "timed-retained-reconnect", cancellationToken);
            var retainedMessages = Channel.CreateUnbounded<ReceivedMessage>();
            retainedObserver.ApplicationMessageReceivedAsync += args =>
            {
                retainedMessages.Writer.TryWrite(new ReceivedMessage(args.ApplicationMessage.Topic,
                    Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()), args.ApplicationMessage.Retain));
                return Task.CompletedTask;
            };
            await SubscribeAsync(retainedObserver, cancellationToken);
            var retainedCollector = new MessageCollector(retainedMessages.Reader);
            var retainedState = await retainedCollector.ReadAsync("bridge/sf_100/timed/state", cancellationToken, "closed");
            var retainedPosition = await retainedCollector.ReadAsync("bridge/sf_100/timed/position", cancellationToken, "0.0");
            Assert.True(retainedState.Retained);
            Assert.True(retainedPosition.Retained);

            await retainedObserver.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
            await completedObserver.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            await coordinator.StopAsync(CancellationToken.None);
            await session.StopAsync(CancellationToken.None);
            await mqtt.Close(CancellationToken.None);
            await broker.StopAsync();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    private static async Task<IMqttClient> ConnectObserverAsync(int port, string prefix, CancellationToken cancellationToken)
    {
        var client = new MqttClientFactory().CreateMqttClient();
        try
        {
            await client.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer(IPAddress.Loopback.ToString(), port)
                .WithClientId($"{prefix}-{Guid.NewGuid():N}")
                .Build(), cancellationToken);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task ReadConnectionStateAsync(ChannelReader<bool> changes, bool expected, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (await changes.ReadAsync(timeout.Token) != expected) { }
    }

    private static async Task SubscribeAsync(IMqttClient client, CancellationToken cancellationToken)
    {
        var options = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(new MqttTopicFilterBuilder()
                .WithTopic("bridge/#")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainAsPublished()
                .Build())
            .WithTopicFilter(new MqttTopicFilterBuilder()
                .WithTopic("homeassistant/#")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainAsPublished()
                .Build())
            .Build();
        await client.SubscribeAsync(options, cancellationToken);
    }

    private sealed class MessageCollector(ChannelReader<ReceivedMessage> messages)
    {
        private readonly List<ReceivedMessage> _bufferedMessages = [];

        public async Task<ReceivedMessage> ReadAsync(
            string topic,
            CancellationToken cancellationToken,
            string? payload = null,
            Func<string, bool>? payloadPredicate = null)
        {
            while (true)
            {
                var match = _bufferedMessages.FindIndex(message => message.Topic == topic
                    && (payload == null || message.Payload == payload)
                    && (payloadPredicate?.Invoke(message.Payload) ?? true));
                if (match >= 0)
                {
                    var message = _bufferedMessages[match];
                    _bufferedMessages.RemoveAt(match);
                    return message;
                }

                try
                {
                    var received = await messages.ReadAsync(cancellationToken).AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                    _bufferedMessages.Add(received);
                }
                catch (TimeoutException exception)
                {
                    var receivedTopics = string.Join(", ", _bufferedMessages.Select(x => $"{x.Topic}={x.Payload}"));
                    throw new TimeoutException($"Timed out waiting for {topic}={payload}. Buffered: {receivedTopics}", exception);
                }
            }
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class CapturingLogger<T>(System.Collections.Concurrent.ConcurrentQueue<string> logs) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            logs.Enqueue($"{logLevel}: {formatter(state, exception)}");
    }

    private static async Task<bool> ReadReadinessAsync(ChannelReader<bool> readiness, bool expected, CancellationToken cancellationToken)
    {
        while (true)
        {
            var value = await readiness.ReadAsync(cancellationToken).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            if (value == expected) return value;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("The timed cover state did not reach the expected value.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    private sealed record ReceivedMessage(string Topic, string Payload, bool Retained);

    private sealed class IsolatedBroker : IAsyncDisposable
    {
        private MqttServer? _server;
        public int Port { get; }

        private IsolatedBroker(int port) => Port = port;

        public static async Task<IsolatedBroker> StartAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var broker = new IsolatedBroker(port);
            await broker.RestartAsync();
            return broker;
        }

        public async Task StopAsync()
        {
            var server = Interlocked.Exchange(ref _server, null);
            if (server == null) return;
            await server.StopAsync();
            server.Dispose();
        }

        public async Task RestartAsync()
        {
            var server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
                .WithDefaultEndpoint()
                .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
                .WithDefaultEndpointPort(Port)
                .Build());
            await server.StartAsync();
            _server = server;
        }

        public async ValueTask DisposeAsync() => await StopAsync();
    }
}

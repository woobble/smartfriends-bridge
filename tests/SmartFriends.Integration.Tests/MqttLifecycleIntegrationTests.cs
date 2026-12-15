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
using SmartFriends.Covers.Persistence;
using SmartFriends.Host;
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

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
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

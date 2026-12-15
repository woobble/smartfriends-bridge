using System.Net;
using System.Net.Sockets;
using System.Text;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Xunit;

namespace SmartFriends.Integration.Tests;

public sealed class MqttBrokerTests
{
    [Fact]
    public async Task Broker_DeliversRetainedMessagesAndLastWill()
    {
        var port = GetAvailablePort();
        var cancellationToken = TestContext.Current.CancellationToken;
        var serverFactory = new MqttServerFactory();
        var serverOptions = new MqttServerOptionsBuilder()
            .WithDefaultEndpoint()
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
            .WithDefaultEndpointPort(port)
            .Build();
        using var server = serverFactory.CreateMqttServer(serverOptions);
        await server.StartAsync();

        var clientFactory = new MqttClientFactory();
        using var subscriber = clientFactory.CreateMqttClient();
        var received = new Dictionary<string, TaskCompletionSource<(string Payload, bool Retained)>>(StringComparer.Ordinal)
        {
            ["integration/retained"] = NewMessageSource(),
            ["integration/availability"] = NewMessageSource()
        };
        subscriber.ApplicationMessageReceivedAsync += args =>
        {
            if (received.TryGetValue(args.ApplicationMessage.Topic, out var source))
            {
                var payload = Encoding.UTF8.GetString(args.ApplicationMessage.Payload);
                source.TrySetResult((payload, args.ApplicationMessage.Retain));
            }
            return Task.CompletedTask;
        };
        await subscriber.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer(IPAddress.Loopback.ToString(), port)
            .WithClientId($"subscriber-{Guid.NewGuid():N}")
            .Build(), cancellationToken);
        await subscriber.SubscribeAsync(new MqttTopicFilterBuilder()
            .WithTopic("integration/#")
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainAsPublished()
            .Build(), cancellationToken);

        using var publisher = clientFactory.CreateMqttClient();
        await publisher.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer(IPAddress.Loopback.ToString(), port)
            .WithClientId($"publisher-{Guid.NewGuid():N}")
            .WithWillTopic("integration/availability")
            .WithWillPayload("offline")
            .WithWillRetain(true)
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build(), cancellationToken);
        await publisher.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic("integration/retained")
            .WithPayload("snapshot")
            .WithRetainFlag()
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build(), cancellationToken);

        var retained = await received["integration/retained"].Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        Assert.Equal("snapshot", retained.Payload);
        Assert.True(retained.Retained);

        publisher.Dispose();
        var will = await received["integration/availability"].Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        Assert.Equal("offline", will.Payload);
        Assert.True(will.Retained);

        await subscriber.DisconnectAsync(new MqttClientDisconnectOptions(), cancellationToken);
        await server.StopAsync();
    }

    private static TaskCompletionSource<(string Payload, bool Retained)> NewMessageSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

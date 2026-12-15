using Newtonsoft.Json.Linq;
using SmartFriends.Api.Interfaces;
using SmartFriends.Api.Models;
using SmartFriends.Api.Models.Commands;

namespace SmartFriends.Integration.Tests;

internal sealed class FakeSessionClient : IClient
{
    private readonly bool _useRollingShutter;
    private long _currentValue = 1;

    public FakeSessionClient(bool useRollingShutter = false) => _useRollingShutter = useRollingShutter;

    public bool Connected { get; private set; }
    public string? GatewayDevice => "Integration Gateway";
    public System.Collections.Concurrent.ConcurrentQueue<CommandBase> SentCommands { get; } = new();
    public Func<CommandBase, CancellationToken, Task<Message?>>? ResponseHandler { get; set; }
    public event EventHandler<DeviceValue>? DeviceUpdated;
    public event EventHandler<Message>? MessageReceived;
    public event EventHandler<bool>? ConnectionStateChanged;

    public Task<bool> Open(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Connected = true;
        ConnectionStateChanged?.Invoke(this, true);
        return Task.FromResult(true);
    }

    public Task Close(CancellationToken cancellationToken = default)
    {
        Connected = false;
        ConnectionStateChanged?.Invoke(this, false);
        return Task.CompletedTask;
    }

    public Task SendCommand(CommandBase command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Connected) throw new IOException("Fake SmartFriends session is disconnected.");
        SentCommands.Enqueue(command);
        return Task.CompletedTask;
    }

    public Task SendAndReceiveCommand<T>(CommandBase command, Action<T?> action, int timeout = 2500, CancellationToken cancellationToken = default)
    {
        return SendAndReceiveCommand<T>(command, value =>
        {
            action(value);
            return Task.CompletedTask;
        }, timeout, cancellationToken);
    }

    public async Task SendAndReceiveCommand<T>(CommandBase command, Func<T?, Task> action, int timeout = 2500, CancellationToken cancellationToken = default)
    {
        await SendCommand(command, cancellationToken);
        var response = ResponseHandler == null
            ? _useRollingShutter
                ? CreateCoverFullRefresh(Interlocked.Read(ref _currentValue))
                : CreateFullRefresh(Interlocked.Read(ref _currentValue))
            : await ResponseHandler(command, cancellationToken)
                ?? throw new TimeoutException($"No response for {command.Command}.");
        if (!command.IsReponse(response)) throw new TimeoutException($"No response for {command.Command}.");
        var value = typeof(T) == typeof(Message) ? (T)(object)response : response.Response.ToObject<T>();
        await action(value);
    }

    public void PublishDeviceUpdate(long value)
    {
        Interlocked.Exchange(ref _currentValue, value);
        DeviceUpdated?.Invoke(this, new DeviceValue
        {
            DeviceId = 100,
            MasterDeviceId = 100,
            Value = new FuzzyValue(value)
        });
    }

    public void SetRemoteValue(long value) => Interlocked.Exchange(ref _currentValue, value);

    public void DisconnectUnexpectedly()
    {
        Connected = false;
        ConnectionStateChanged?.Invoke(this, false);
    }

    public void PublishMessage(Message message) => MessageReceived?.Invoke(this, message);

    public void Dispose() => Connected = false;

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
                "deviceName": "Demo Switch",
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

        return new Message { Response = response };
    }

    public static Message CreateCoverFullRefresh(long value)
    {
        var response = JObject.Parse("""
            {
              "currentTimestamp": 10,
              "newCompatibilityConfiguration": {
                "compatibleRadioStandards": [{
                  "compatibleDevices": [{
                    "deviceDesignation": "demo-cover",
                    "deviceType": {
                      "kind": "rollingShutter",
                      "switchingValues": [
                        { "name": "Up", "value": 1 },
                        { "name": "Down", "value": 2 },
                        { "name": "Stop", "value": 3 }
                      ]
                    }
                  }]
                }]
              },
              "newRoomInfos": [{ "roomID": 1, "roomName": "Room" }],
              "newDeviceInfos": [{
                "deviceID": 100,
                "deviceName": "Demo Cover",
                "masterDeviceID": 0,
                "deviceDesignation": "demo-cover",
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
        return new Message { Response = response };
    }
}

using Newtonsoft.Json.Linq;
using SmartFriends.Api.Interfaces;
using SmartFriends.Api.Models;
using SmartFriends.Api.Models.Commands;

namespace SmartFriends.Api.Tests;

internal sealed class FakeSmartFriendsClient : IClient
{
    public bool Connected { get; private set; }
    public string? GatewayDevice => "FakeGateway";
    public Func<CommandBase, CancellationToken, Task<Message?>>? ResponseHandler { get; set; }
    public List<CommandBase> SentCommands { get; } = [];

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
        if (!Connected) throw new IOException("Fake client is disconnected.");
        SentCommands.Add(command);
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
        var response = await (ResponseHandler?.Invoke(command, cancellationToken)
            ?? Task.FromResult<Message?>(new Message { Response = new JObject { ["currentTimestamp"] = 1 } }));
        if (response == null || (!command.IsReponse(response) && response.ResponseCode != -1))
        {
            throw new TimeoutException($"No response for {command.Command}.");
        }

        var value = typeof(T) == typeof(Message)
            ? (T)(object)response
            : response.Response.ToObject<T>();
        await action(value);
    }

    public void PublishDeviceUpdate(DeviceValue value) => DeviceUpdated?.Invoke(this, value);

    public void DisconnectUnexpectedly()
    {
        Connected = false;
        ConnectionStateChanged?.Invoke(this, false);
    }

    public void PublishMessage(Message message) => MessageReceived?.Invoke(this, message);

    public void Dispose() => Connected = false;
}

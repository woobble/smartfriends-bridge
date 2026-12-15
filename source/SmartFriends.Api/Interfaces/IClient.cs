using SmartFriends.Api.Models;
using SmartFriends.Api.Models.Commands;

namespace SmartFriends.Api.Interfaces;

public interface IClient : IDisposable
{
    bool Connected { get; }
    string? GatewayDevice { get; }
    event EventHandler<DeviceValue> DeviceUpdated;
    event EventHandler<Message> MessageReceived;
    event EventHandler<bool> ConnectionStateChanged;
    Task Close(CancellationToken cancellationToken = default);
    Task<bool> Open(CancellationToken cancellationToken = default);
    Task SendAndReceiveCommand<T>(CommandBase command, Action<T?> action, int timeout = 2500, CancellationToken cancellationToken = default);
    Task SendAndReceiveCommand<T>(CommandBase command, Func<T?, Task> action, int timeout = 2500, CancellationToken cancellationToken = default);
    Task SendCommand(CommandBase command, CancellationToken cancellationToken = default);
}

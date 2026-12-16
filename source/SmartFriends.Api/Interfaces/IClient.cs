using SmartFriends.Api.Models;
using SmartFriends.Api.Models.Commands;
using SmartFriends.Api;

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

    async Task<ClientCommandTransmission> SendCommandWithTiming(
        CommandBase command,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await SendCommand(command, cancellationToken);
            // Legacy IClient implementations cannot expose the write semaphore boundary.
            // Use completion as the conservative timing reference instead of treating method
            // entry (which may precede an arbitrary wait) as physical movement start.
            var completed = timeProvider.GetTimestamp();
            return new ClientCommandTransmission(true, true, completed, completed);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            var failedAt = timeProvider.GetTimestamp();
            return new ClientCommandTransmission(true, false, failedAt, failedAt, true, exception.Message);
        }
    }
}

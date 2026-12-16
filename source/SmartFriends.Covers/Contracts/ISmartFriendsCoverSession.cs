using SmartFriends.Api.Models;
using SmartFriends.Api;

namespace SmartFriends.Covers.Contracts;

public interface ISmartFriendsCoverSession
{
    bool Ready { get; }
    IReadOnlyList<DeviceMaster> GetDeviceMastersSnapshot();
    event EventHandler<DeviceValue>? DeviceUpdated;
    event EventHandler<bool>? ReadinessChanged;
    event EventHandler<SmartFriends.Api.SessionStateChangedEventArgs>? StateChanged;
    Task<ActuatorCommandTransmissionResult> SendMovementCommandAsync(
        int deviceId,
        string kind,
        string command,
        ActuatorCommandOptions options,
        CancellationToken cancellationToken);
}

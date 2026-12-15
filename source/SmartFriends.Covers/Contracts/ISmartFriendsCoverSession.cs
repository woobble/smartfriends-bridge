using SmartFriends.Api.Models;

namespace SmartFriends.Covers.Contracts;

public interface ISmartFriendsCoverSession
{
    bool Ready { get; }
    IReadOnlyList<DeviceMaster> GetDeviceMastersSnapshot();
    event EventHandler<DeviceValue>? DeviceUpdated;
    event EventHandler<bool>? ReadinessChanged;
    event EventHandler<SmartFriends.Api.SessionStateChangedEventArgs>? StateChanged;
    Task<bool> SendMovementCommandAsync(int deviceId, string kind, string command, CancellationToken cancellationToken);
}

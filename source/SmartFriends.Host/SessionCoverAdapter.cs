using SmartFriends.Api;
using SmartFriends.Api.Models;
using SmartFriends.Covers.Contracts;

namespace SmartFriends.Host;

public sealed class SessionCoverAdapter(Session session) : ISmartFriendsCoverSession
{
    public bool Ready => session.Ready;

    public IReadOnlyList<DeviceMaster> GetDeviceMastersSnapshot() => session.GetDeviceMastersSnapshot();

    public event EventHandler<DeviceValue>? DeviceUpdated
    {
        add => session.DeviceUpdated += value;
        remove => session.DeviceUpdated -= value;
    }

    public event EventHandler<bool>? ReadinessChanged
    {
        add => session.ReadinessChanged += value;
        remove => session.ReadinessChanged -= value;
    }

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged
    {
        add => session.StateChanged += value;
        remove => session.StateChanged -= value;
    }

    public Task<ActuatorCommandTransmissionResult> SendMovementCommandAsync(
        int deviceId,
        string kind,
        string command,
        ActuatorCommandOptions options,
        CancellationToken cancellationToken) =>
        session.QueueMovementCommand(deviceId, kind, command, options, cancellationToken);
}

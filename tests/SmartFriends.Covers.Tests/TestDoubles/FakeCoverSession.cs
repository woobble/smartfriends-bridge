using SmartFriends.Api.Models;
using SmartFriends.Api;
using SmartFriends.Covers.Contracts;

namespace SmartFriends.Covers.Tests.TestDoubles;

internal sealed class FakeCoverSession : ISmartFriendsCoverSession
{
    private readonly object _gate = new();
    private IReadOnlyList<DeviceMaster> _masters;
    public TimeProvider? TimeProvider { get; set; }

    public FakeCoverSession(IEnumerable<int> masterIds, bool supportsRequiredCommands = true)
    {
        _masters = masterIds.Select(id => CreateMaster(id, supportsRequiredCommands)).ToArray();
    }

    public bool Ready { get; private set; } = true;
    public List<(int DeviceId, string Kind, string Command)> Commands { get; } = [];
    public Func<int, string, string, CancellationToken, Task<bool>>? SendHandler { get; set; }
    public event EventHandler<DeviceValue>? DeviceUpdated;
    public event EventHandler<bool>? ReadinessChanged;
    public event EventHandler<SmartFriends.Api.SessionStateChangedEventArgs>? StateChanged;

    public IReadOnlyList<DeviceMaster> GetDeviceMastersSnapshot()
    {
        lock (_gate) return _masters.Select(x => x.Snapshot()).ToArray();
    }

    public async Task<ActuatorCommandTransmissionResult> SendMovementCommandAsync(
        int deviceId,
        string kind,
        string command,
        ActuatorCommandOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var writeStart = TimeProvider?.GetTimestamp();
        lock (_gate) Commands.Add((deviceId, kind, command));
        var sent = SendHandler == null || await SendHandler(deviceId, kind, command, cancellationToken);
        var writeCompletion = TimeProvider?.GetTimestamp();
        var now = writeStart ?? 0L;
        var lateness = options.RequestedDispatchDeadlineTimestamp is { } deadline
            && writeStart is { } dispatched && dispatched > deadline
                ? TimeProvider?.GetElapsedTime(deadline, dispatched)
                : TimeSpan.Zero;
        var transmission = new ClientCommandTransmission(sent, sent, writeStart, writeCompletion,
            !sent, sent ? null : "Fake transmission failed.");
        return new ActuatorCommandTransmissionResult(Guid.NewGuid(), deviceId, options.CommandType,
            options.MovementGeneration, options.Priority, now, now, transmission, TimeSpan.Zero,
            TimeSpan.Zero, lateness, sent ? ActuatorCommandOutcome.Transmitted : ActuatorCommandOutcome.Ambiguous,
            0, transmission.Error);
    }

    public void SetReady(bool ready)
    {
        Ready = ready;
        ReadinessChanged?.Invoke(this, ready);
    }

    public void ReplaceMasters(IEnumerable<int> masterIds)
    {
        lock (_gate) _masters = masterIds.Select(id => CreateMaster(id, supportsRequiredCommands: true)).ToArray();
        StateChanged?.Invoke(this, new SmartFriends.Api.SessionStateChangedEventArgs(0, TopologyChanged: true));
    }

    public void PublishDeviceUpdate(int masterId, object command, int counter = 0, long valueTimestamp = 0)
    {
        var master = GetDeviceMastersSnapshot().First(x => x.Id == masterId);
        var motor = master.Devices.First().Value;
        DeviceUpdated?.Invoke(this, new DeviceValue
        {
            DeviceId = motor.Id,
            MasterDeviceId = masterId,
            Counter = counter,
            ValueTimestamp = valueTimestamp,
            Value = new FuzzyValue(command)
        });
    }

    private static DeviceMaster CreateMaster(int masterId, bool supportsRequiredCommands)
    {
        var motor = new DeviceInfo
        {
            DeviceId = masterId + 10_000,
            MasterDeviceId = masterId,
            DeviceName = $"Cover {masterId}",
            MasterDeviceName = $"Cover {masterId}",
            FirstLevel = true,
            Definition = new DeviceDefinition
            {
                DeviceType = new DeviceType
                {
                    Kind = "rollingShutter",
                    SwitchingValues = supportsRequiredCommands
                        ?
                        [
                            new SwitchingValue { Name = "Up", Value = 1 },
                            new SwitchingValue { Name = "Down", Value = 2 },
                            new SwitchingValue { Name = "Stop", Value = 3 }
                        ]
                        : []
                }
            }
        };
        return new DeviceMaster(masterId, null, [motor]);
    }
}

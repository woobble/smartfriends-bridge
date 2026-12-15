using SmartFriends.Api.Models;
using SmartFriends.Covers.Contracts;

namespace SmartFriends.Covers.Tests.TestDoubles;

internal sealed class FakeCoverSession : ISmartFriendsCoverSession
{
    private readonly object _gate = new();
    private IReadOnlyList<DeviceMaster> _masters;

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

    public async Task<bool> SendMovementCommandAsync(int deviceId, string kind, string command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) Commands.Add((deviceId, kind, command));
        return SendHandler == null ? true : await SendHandler(deviceId, kind, command, cancellationToken);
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

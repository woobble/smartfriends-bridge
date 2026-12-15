using SmartFriends.Api.Models;
using Xunit;

namespace SmartFriends.Api.Tests;

public sealed class DeviceMasterTests
{
    [Fact]
    public void Constructor_IgnoresDevicesWithoutUsableKind()
    {
        var device = new DeviceInfo
        {
            DeviceId = 42,
            DeviceName = "Unmapped",
            Definition = new DeviceDefinition
            {
                DeviceType = new DeviceType { Kind = null }
            }
        };

        var master = new DeviceMaster(42, new RoomInfo { RoomId = 1, RoomName = "Room" }, [device]);

        Assert.Empty(master.Devices);
        Assert.Null(master.Kind);
        Assert.Null(master.GetDigitalCommand(null, true));
    }

    [Fact]
    public void Snapshot_ClonesStateAndMutableCommands()
    {
        var device = new DeviceInfo
        {
            DeviceId = 42,
            DeviceName = "Switch",
            Definition = new DeviceDefinition
            {
                DeviceType = new DeviceType
                {
                    Kind = "switch",
                    SwitchingValues = [new SwitchingValue { Name = "Off", Value = 0 }, new SwitchingValue { Name = "On", Value = 1 }]
                }
            }
        };
        var master = new DeviceMaster(42, new RoomInfo { RoomId = 1, RoomName = "Room" }, [device]);
        master.SetValues(new DeviceValue { DeviceId = 42, MasterDeviceId = 42, Value = new FuzzyValue(1L) });
        var snapshot = master.Snapshot();

        master.Devices["switch"].Commands!["On"] = 9;
        master.SetValues(new DeviceValue { DeviceId = 42, MasterDeviceId = 42, Value = new FuzzyValue(0L) });

        Assert.Equal("On", snapshot.State?.Value);
        Assert.Equal(1, snapshot.Devices["switch"].Commands!["On"]);
    }
}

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

    [Fact]
    public void GetAnalogCommand_EnforcesDeclaredRangeAndStep()
    {
        var master = CreateMaster(new DeviceType { Kind = "dimmer", Min = 10, Max = 90, Step = 5 });

        Assert.Equal(35, master.GetAnalogCommand("dimmer", 35)?.Value);
        Assert.Null(master.GetAnalogCommand("dimmer", 9));
        Assert.Null(master.GetAnalogCommand("dimmer", 95));
        Assert.Null(master.GetAnalogCommand("dimmer", 32));
    }

    [Fact]
    public void GetHsvCommand_RejectsOutOfRangeColorComponents()
    {
        var master = CreateMaster(new DeviceType { Kind = "color" });

        Assert.NotNull(master.GetHsvCommand("color", new HsvValue { H = 360, S = 100, V = 0 }));
        Assert.Null(master.GetHsvCommand("color", new HsvValue { H = 361, S = 50, V = 50 }));
        Assert.Null(master.GetHsvCommand("color", new HsvValue { H = 120, S = -1, V = 50 }));
        Assert.Null(master.GetHsvCommand("color", new HsvValue { H = 120, S = 50, V = 101 }));
    }

    private static DeviceMaster CreateMaster(DeviceType type) => new(42, null,
    [
        new DeviceInfo
        {
            DeviceId = 42,
            DeviceName = "Test",
            Definition = new DeviceDefinition { DeviceType = type }
        }
    ]);
}

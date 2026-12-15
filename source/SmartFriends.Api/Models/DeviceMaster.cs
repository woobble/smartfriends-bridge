using Newtonsoft.Json;
using SmartFriends.Api.Helpers;
using SmartFriends.Api.JsonConvertes;
using SmartFriends.Api.Models.Commands;

namespace SmartFriends.Api.Models;

public class DeviceMaster
{
    private readonly RoomInfo? _room;
    private readonly DeviceInfo _defaultDevice;

    public int Id { get; }

    public string Name => _defaultDevice.MasterDeviceName ?? _defaultDevice.DeviceName;

    public string Room => _room?.GetCleanName() ?? "Unknown";

    public string? GatewayDevice { get; set; }

    public string? Kind => Devices.Keys.FirstOrDefault()?.FirstCharToUpper();
    public string? Manufacturer => _defaultDevice.Manufacturer;
    public string? Model => _defaultDevice.ProductDesignation;

    [JsonConverter(typeof(FuzzyValueConverter))]
    public FuzzyValue? State
    {
        get
        {
            try
            {
                if (_defaultDevice.Definition?.DeviceType?.Kind == null) return null;

                return Devices[_defaultDevice.Definition.DeviceType.Kind].CurrentValue;
            }
            catch
            {
                return Devices.Any() ? Devices.First().Value.CurrentValue : null;
            }
        }
    }

    public Dictionary<string, DeviceTypeProxy> Devices { get; }

    public DeviceMaster(int id, RoomInfo? roomInfo, DeviceInfo[] devices)
    {
        Id = id;
        Devices = new Dictionary<string, DeviceTypeProxy>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices.Where(x => !string.IsNullOrEmpty(x.Definition?.DeviceType?.Kind) && x.IsVisible())
                     .GroupBy(x => x.Definition!.DeviceType!.Kind))
        {
            var kind = device.Key;
            if (string.IsNullOrWhiteSpace(kind)) continue;

            var deviceArray = device.OrderBy(x => x.DeviceId).ToArray();
            if (deviceArray.Length == 1)
            {
                Devices.Add(kind, new DeviceTypeProxy(deviceArray[0]));
            }
            else
            {
                for (var i = 0; i < deviceArray.Length; ++i)
                {
                    Devices.Add($"{kind}{i + 1}", new DeviceTypeProxy(deviceArray[i]));
                }
            }
        }

        _room = roomInfo;
        _defaultDevice = devices.FirstOrDefault(x =>
            !string.IsNullOrEmpty(x.Definition?.DeviceType?.Kind) &&
            x.Definition.DeviceType.SwitchingValues != null) ?? devices.First();
    }

    private DeviceMaster(DeviceMaster source)
    {
        Id = source.Id;
        _room = source._room == null ? null : CloneRoom(source._room);
        _defaultDevice = CloneDeviceInfo(source._defaultDevice);
        GatewayDevice = source.GatewayDevice;
        Devices = source.Devices.ToDictionary(x => x.Key, x => x.Value.Snapshot(), StringComparer.OrdinalIgnoreCase);
    }

    public DeviceMaster Snapshot() => new(this);

    private static RoomInfo CloneRoom(RoomInfo room) => new()
    {
        Favorite = room.Favorite,
        IconName = room.IconName,
        RoomId = room.RoomId,
        RoomName = room.RoomName,
        RoomTimestamp = room.RoomTimestamp
    };

    private static DeviceInfo CloneDeviceInfo(DeviceInfo device) => new()
    {
        DeviceId = device.DeviceId,
        DeviceName = device.DeviceName,
        MasterDeviceId = device.MasterDeviceId,
        MasterDeviceName = device.MasterDeviceName,
        DeviceDesignation = device.DeviceDesignation,
        DeviceTypClient = device.DeviceTypClient,
        DeviceTypServer = device.DeviceTypServer,
        FirstLevel = device.FirstLevel,
        RoomId = device.RoomId,
        Manufacturer = device.Manufacturer,
        ProductDesignation = device.ProductDesignation,
        Definition = CloneDefinition(device.Definition)
    };

    private static DeviceDefinition? CloneDefinition(DeviceDefinition? definition)
    {
        if (definition == null) return null;

        var type = definition.DeviceType;
        return new DeviceDefinition
        {
            DeviceDesignation = definition.DeviceDesignation,
            DeviceTypClient = definition.DeviceTypClient,
            DeviceTypServer = definition.DeviceTypServer,
            DigitalValueOff = definition.DigitalValueOff,
            DigitalValueOn = definition.DigitalValueOn,
            Hidden = definition.Hidden == null ? null : new Dictionary<string, bool>(definition.Hidden),
            DeviceType = type == null ? null : new DeviceType
            {
                Type = type.Type,
                Kind = type.Kind,
                Model = type.Model,
                SwitchingValues = type.SwitchingValues?.Select(x => new SwitchingValue { Name = x.Name, Value = x.Value }).ToArray(),
                TextOptions = type.TextOptions?.Select(x => new TextOption
                {
                    Icon = x.Icon,
                    Name = x.Name,
                    State = x.State,
                    Value = x.Value
                }).ToArray(),
                Max = type.Max,
                Min = type.Min,
                Precision = type.Precision,
                Step = type.Step
            }
        };
    }

    public SetDeviceValue? GetDigitalCommand(string? kind, bool on)
    {
        return GetKeywordCommand(kind, on ? "on" : "off");
    }

    public SetDeviceValue? GetAnalogCommand(string? kind, long value)
    {
        kind ??= Kind;
        if (kind == null || !Devices.TryGetValue(kind, out var device)) return null;

        if (device.Min is int minimum && value < minimum) return null;
        if (device.Max is int maximum && value > maximum) return null;
        if (device.Step is int step && step > 0)
        {
            var origin = device.Min ?? 0;
            if ((value % step - (long)origin % step) % step != 0) return null;
        }

        return new SetDeviceValue(device.Id, value);
    }

    public SetDeviceValue? GetKeywordCommand(string? kind, string keyword)
    {
        kind ??= Kind;
        if (kind == null || !Devices.TryGetValue(kind, out var device) || device.Commands?.TryGetValue(keyword, out var value) is not true) return null;

        return new SetDeviceValue(Devices[kind].Id, value);
    }

    public SetDeviceHsvValue? GetHsvCommand(string? kind, HsvValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        kind ??= Kind;
        if (kind == null || !Devices.TryGetValue(kind, out var device)
            || value.H is < 0 or > 360
            || value.S is < 0 or > 100
            || value.V is < 0 or > 100) return null;

        return new SetDeviceHsvValue(device.Id, value);
    }

    public ObjectAction? GetActionCommand(string? kind, ObjectActionEnum action)
    {
        kind ??= Kind;
        if (kind == null || !Devices.TryGetValue(kind, out var device)) return null;

        return new ObjectAction(device.Id, action);
    }

    public bool SetValues(params DeviceValue[] values)
    {
        if (!values.Any()) return false;
        var updated = false;

        foreach (var value in values)
        {
            var device = Devices.Select(x => x.Value).FirstOrDefault(x => x.Id == value.DeviceId);
            if (device == null) continue;

            device.SetValue(value.Value);
            updated = true;
        }

        return updated;
    }

    public void UpdateValue(string? kind, object value)
    {
        kind ??= Kind;
        if (kind == null || !Devices.TryGetValue(kind, out var device)) return;

        device.SetValue(new FuzzyValue(value));
    }
}

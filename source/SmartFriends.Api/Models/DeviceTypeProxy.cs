using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SmartFriends.Api.Helpers;
using SmartFriends.Api.JsonConvertes;

namespace SmartFriends.Api.Models;

public class DeviceTypeProxy
{
    private readonly Dictionary<string, long>? _valueKeys;

    public DeviceTypeProxy(DeviceInfo device)
    {
        Id = device.DeviceId;
        Description = device.DeviceDesignation?.RemoveLanguageLookup();

        var typeInfo = device.Definition?.DeviceType;
        if (typeInfo == null) return;

        Commands = typeInfo.SwitchingValues != null ? new Dictionary<string, long>(typeInfo.SwitchingValues.ToDictionary(k => k.Name.RemoveLanguageLookup(), v => v.Value), StringComparer.OrdinalIgnoreCase) : null;
        _valueKeys = typeInfo.TextOptions != null ? new Dictionary<string, long>(typeInfo.TextOptions.Where(x => x.Name != null).ToDictionary(k => k.Name!, v => v.Value), StringComparer.OrdinalIgnoreCase) : null;

        Max = typeInfo.Max;
        Min = typeInfo.Min;
        Precision = typeInfo.Precision;
        Step = typeInfo.Step;
    }

    private DeviceTypeProxy(DeviceTypeProxy source)
    {
        Id = source.Id;
        Description = source.Description;
        Commands = source.Commands == null ? null : new Dictionary<string, long>(source.Commands, StringComparer.OrdinalIgnoreCase);
        _valueKeys = source._valueKeys == null ? null : new Dictionary<string, long>(source._valueKeys, StringComparer.OrdinalIgnoreCase);
        Max = source.Max;
        Min = source.Min;
        Precision = source.Precision;
        Step = source.Step;
        CurrentValue = CloneValue(source.CurrentValue);
    }

    [JsonProperty("Id")]
    public int Id { get; }

    [JsonProperty("description")]
    public string? Description { get; set; }

    [JsonProperty("commands")]
    public Dictionary<string, long>? Commands { get; }

    [JsonProperty("max")]
    public int? Max { get; }

    [JsonProperty("min")]
    public int? Min { get; }

    [JsonProperty("precision")]
    public int? Precision { get; }

    [JsonProperty("step")]
    public int? Step { get; }

    [JsonProperty("currentValue")]
    [JsonConverter(typeof(FuzzyValueConverter))]
    public FuzzyValue? CurrentValue { get; private set; }

    public void SetValue(FuzzyValue value)
    {
        if (value.Value is long intValue)
        {
            var lookup = Commands ?? _valueKeys;
            if (lookup != null && lookup.Any())
            {
                var newValue = lookup.Where(x => x.Value == intValue).Select(x => x.Key).FirstOrDefault();
                CurrentValue = newValue != null ? new FuzzyValue(newValue) : null;
                return;
            }
        }

        CurrentValue = value;
    }

    public DeviceTypeProxy Snapshot() => new(this);

    private static FuzzyValue? CloneValue(FuzzyValue? value)
    {
        if (value?.Value is HsvValue hsv)
        {
            return new FuzzyValue(new HsvValue { H = hsv.H, S = hsv.S, V = hsv.V });
        }

        if (value?.Value is JToken token) return new FuzzyValue(token.DeepClone());
        if (value?.Value is byte[] bytes) return new FuzzyValue(bytes.ToArray());

        return value == null ? null : new FuzzyValue(value.Value);
    }
}

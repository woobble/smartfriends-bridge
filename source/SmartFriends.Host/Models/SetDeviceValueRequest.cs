using Newtonsoft.Json;

namespace SmartFriends.Host.Models;

public sealed class SetDeviceValueRequest
{
    [JsonProperty("value")]
    public string? Value { get; set; }
}

namespace SmartFriends.Host;

public sealed class RestConfiguration
{
    public bool Enabled { get; set; } = true;
    public string ApiKey { get; set; } = string.Empty;
    public bool ReadOnly { get; set; }
    public bool AllowLegacyGetCommands { get; set; }
}

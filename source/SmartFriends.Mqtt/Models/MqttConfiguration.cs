namespace SmartFriends.Mqtt.Models;

public class MqttConfiguration
{
    public bool Enabled { get; set; }
    public string DataPath { get; set; } = string.Empty;
    public string ConfigurationPath { get; set; } = string.Empty;
    public string BaseTopic { get; set; } = string.Empty;
    public string Server { get; set; } = string.Empty;
    public int Port { get; set; }
    public string User { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public bool UseSsl { get; set; }
    public string? CertificateAuthorityPath { get; set; }
    public string? ServerCertificateSha256 { get; set; }
    public bool AllowMqtt311ActuatorCommands { get; set; }
    public string? ProtocolVersion { get; set; } = null;
    public int ConnectionTimeoutSeconds { get; set; } = 10;
    public int ReconnectMinimumSeconds { get; set; } = 1;
    public int ReconnectMaximumSeconds { get; set; } = 60;
}

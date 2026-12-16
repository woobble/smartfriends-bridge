namespace SmartFriends.Api.Models;

public class Configuration
{
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string Host { get; set; } = "smartfriends.local";
    public int Port { get; set; } = 4300;
    public string? CertificateAuthorityPath { get; set; }
    public string? ServerCertificateSha256 { get; set; }
    public string CSymbol { get; set; } = "D19033";
    public string CSymbolAddon { get; set; } = "i";
    public string ShcVersion { get; set; } = "3.4.4";
    public string ShApiVersion { get; set; } = "3.3";
    public int ConnectionTimeoutSeconds { get; set; } = 10;
    public int ResponseTimeoutMilliseconds { get; set; } = 5000;
    public int RefreshIntervalSeconds { get; set; } = 5;
    public int ReconnectMinimumSeconds { get; set; } = 1;
    public int ReconnectMaximumSeconds { get; set; } = 60;
    public int MinimumCommandIntervalMilliseconds { get; set; }
}

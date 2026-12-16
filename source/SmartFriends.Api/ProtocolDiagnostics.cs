using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using SmartFriends.Api.Models;

namespace SmartFriends.Api;

/// <summary>
/// A bounded, value-redacted observation of protocol messages received by the client.
/// </summary>
public sealed class ProtocolDiagnosticRecorder
{
    public const int MaximumCapacity = 256;

    private static readonly string[] SensitiveFieldFragments =
    [
        "session", "token", "credential", "password", "digest", "secret", "mac",
        "email", "phone", "username", "url", "address", "firstname", "lastname"
    ];

    private readonly object _lock = new();
    private readonly Queue<ProtocolDiagnosticEvent> _events = new();
    private readonly bool _enabled;
    private readonly TimeProvider _timeProvider;
    private readonly byte[] _aliasKey = RandomNumberGenerator.GetBytes(32);
    private long _discardedEvents;

    public ProtocolDiagnosticRecorder(bool enabled, TimeProvider? timeProvider = null)
    {
        _enabled = enabled;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public ProtocolDiagnosticSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            return new ProtocolDiagnosticSnapshot(
                _enabled,
                MaximumCapacity,
                _discardedEvents,
                _events.ToArray());
        }
    }

    internal void Record(Message message)
    {
        if (!_enabled) return;

        var response = message.Response ?? new JObject();
        var type = SanitizeToken(message.ResponseMessage) ?? "unspecified";
        var deviceAlias = GetDeviceAlias(response);
        var value = response.Properties().FirstOrDefault(property =>
            string.Equals(property.Name, "value", StringComparison.OrdinalIgnoreCase))?.Value;
        var valueKind = value == null ? null : value.Type.ToString().ToLowerInvariant();
        var valueCategory = GetValueCategory(value);
        var fieldPaths = new List<string>(32);
        CollectSafeFieldPaths(response, string.Empty, 0, fieldPaths);
        var fields = fieldPaths.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(field => field, StringComparer.OrdinalIgnoreCase).ToArray();

        var item = new ProtocolDiagnosticEvent(
            _timeProvider.GetUtcNow(),
            type,
            message.ResponseCode,
            fields,
            deviceAlias,
            valueKind,
            valueCategory);

        lock (_lock)
        {
            if (_events.Count == MaximumCapacity)
            {
                _events.Dequeue();
                _discardedEvents++;
            }

            _events.Enqueue(item);
        }
    }

    private string? GetDeviceAlias(JObject response)
    {
        var token = response.Properties().FirstOrDefault(property =>
            string.Equals(property.Name, "deviceID", StringComparison.OrdinalIgnoreCase))?.Value;
        var id = token?.Type switch
        {
            JTokenType.Integer => token.Value<long>().ToString(System.Globalization.CultureInfo.InvariantCulture),
            JTokenType.String => token.Value<string>(),
            _ => null
        };

        if (!long.TryParse(id, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var numericId) || numericId <= 0)
        {
            return null;
        }

        var digest = HMACSHA256.HashData(_aliasKey, Encoding.UTF8.GetBytes(numericId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return $"device-{Convert.ToHexString(digest.AsSpan(0, 6)).ToLowerInvariant()}";
    }

    private static string? GetValueCategory(JToken? value)
    {
        if (value?.Type != JTokenType.String) return value == null ? null : "redacted";

        var normalized = value.Value<string>()?.Trim().ToLowerInvariant();
        return normalized switch
        {
            "up" or "down" or "stop" or "open" or "close" or "closed" or "stopped" => normalized,
            _ => "redacted"
        };
    }

    private static void CollectSafeFieldPaths(JToken token, string prefix, int depth, List<string> fieldPaths)
    {
        if (fieldPaths.Count >= 32 || depth >= 5) return;

        if (token is JObject obj)
        {
            foreach (var property in obj.Properties().Take(64))
            {
                if (!IsSafeFieldName(property.Name)) continue;
                var path = string.IsNullOrEmpty(prefix) ? property.Name : $"{prefix}.{property.Name}";
                if (path.Length > 96) continue;
                fieldPaths.Add(path);
                CollectSafeFieldPaths(property.Value, path, depth + 1, fieldPaths);
                if (fieldPaths.Count >= 32) return;
            }
        }
        else if (token is JArray array)
        {
            foreach (var item in array.Take(4))
            {
                CollectSafeFieldPaths(item, $"{prefix}[]", depth + 1, fieldPaths);
                if (fieldPaths.Count >= 32) return;
            }
        }
    }

    private static bool IsSafeFieldName(string field)
    {
        if (field.Length is 0 or > 48 || field.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
            return false;

        return !SensitiveFieldFragments.Any(fragment => field.Contains(fragment, StringComparison.OrdinalIgnoreCase));
    }

    private static string? SanitizeToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var sanitized = new string(value.Take(64).Where(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.').ToArray());
        return string.IsNullOrEmpty(sanitized) ? null : sanitized;
    }
}

public sealed record ProtocolDiagnosticSnapshot(
    bool Enabled,
    int Capacity,
    long DiscardedEventCount,
    IReadOnlyList<ProtocolDiagnosticEvent> Events);

public sealed record ProtocolDiagnosticEvent(
    DateTimeOffset ReceivedAtUtc,
    string MessageType,
    int ResponseCode,
    IReadOnlyList<string> ResponseFields,
    string? DeviceAlias,
    string? ValueKind,
    string? ValueCategory);

using System.Globalization;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SmartFriends.Covers.Models;

namespace SmartFriends.Covers.Configuration;

public sealed class CoverConfigurationLoader
{
    public const string DeviceMapFile = "deviceMap.json";
    private const double MaximumTravelDurationSeconds = 3_600;
    private const double MaximumEndstopMarginSeconds = 60;
    private const int MinimumUpdateIntervalMilliseconds = 100;
    private const int MaximumUpdateIntervalMilliseconds = 60_000;
    private const int MaximumLatencyMilliseconds = 60_000;

    private readonly ILogger _logger;

    public CoverConfigurationLoader(ILogger logger) => _logger = logger;

    public IReadOnlyDictionary<int, CoverDeviceConfiguration> Load(string dataPath)
    {
        var path = Path.Combine(dataPath ?? string.Empty, DeviceMapFile);
        if (!File.Exists(path)) return new Dictionary<int, CoverDeviceConfiguration>();

        JArray entries;
        try
        {
            if (new FileInfo(path).Length > 1024 * 1024)
                throw new InvalidDataException("deviceMap.json exceeds the 1 MiB configuration limit.");
            entries = JArray.Parse(File.ReadAllText(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogError(exception, "Unable to read cover configuration from {Path}; configured covers remain unavailable.", path);
            return new Dictionary<int, CoverDeviceConfiguration>();
        }

        var result = new Dictionary<int, CoverDeviceConfiguration>();
        var duplicateIds = new HashSet<int>();
        var seenIds = new HashSet<int>();
        foreach (var entry in entries)
        {
            if (entry is not JObject token)
            {
                _logger.LogError("A deviceMap.json entry must be a JSON object; the malformed entry was ignored.");
                continue;
            }

            if (!TryReadDeviceId(token, out var deviceId))
            {
                if (token["PositionTracking"] != null)
                    _logger.LogError("A deviceMap.json entry with PositionTracking must have a positive integer Id.");
                continue;
            }

            if (!seenIds.Add(deviceId))
            {
                if (result.ContainsKey(deviceId) || token["PositionTracking"] != null)
                {
                    duplicateIds.Add(deviceId);
                    result.TryAdd(deviceId, Invalid(deviceId, $"DeviceMap contains duplicate cover Id {deviceId}."));
                    _logger.LogError("DeviceMap contains duplicate cover Id {DeviceId}; timed tracking is disabled for this device.", deviceId);
                }
                continue;
            }

            if (!string.Equals(token.Value<string>("Type"), "cover", StringComparison.OrdinalIgnoreCase))
            {
                if (token["PositionTracking"] != null)
                {
                    var message = $"Device {deviceId}: PositionTracking is only supported when Type is 'cover'.";
                    _logger.LogError("{Message}", message);
                    result[deviceId] = Invalid(deviceId, message);
                }
                continue;
            }

            if (!result.TryAdd(deviceId, ParseEntry(deviceId, token["PositionTracking"])))
            {
                duplicateIds.Add(deviceId);
                _logger.LogError("DeviceMap contains duplicate cover Id {DeviceId}; timed tracking is disabled for this device.", deviceId);
            }
        }

        foreach (var id in duplicateIds)
        {
            result[id] = Invalid(id, $"DeviceMap contains duplicate cover Id {id}.");
        }

        return result;
    }

    private CoverDeviceConfiguration ParseEntry(int deviceId, JToken? positionTracking)
    {
        if (positionTracking == null) return Native(deviceId);
        if (positionTracking is not JObject settings)
        {
            return Invalid(deviceId, $"Device {deviceId}: PositionTracking must be a JSON object.");
        }

        var modeText = settings.Value<string>("Mode") ?? "Native";
        if (!Enum.TryParse<CoverTrackingMode>(modeText, ignoreCase: true, out var mode)
            || !Enum.IsDefined(mode))
        {
            return Invalid(deviceId, $"Device {deviceId}: PositionTracking.Mode must be 'Native' or 'Timed'.");
        }

        var endpointStrategy = ReadEndpointStrategy(settings, deviceId);
        if (endpointStrategy.Error != null) return Invalid(deviceId, endpointStrategy.Error);
        if (mode == CoverTrackingMode.Native)
        {
            if (settings.Property("OpenStartDelayMilliseconds", StringComparison.OrdinalIgnoreCase) != null
                || settings.Property("CloseStartDelayMilliseconds", StringComparison.OrdinalIgnoreCase) != null
                || settings.Property("StopDelayMilliseconds", StringComparison.OrdinalIgnoreCase) != null)
            {
                return Invalid(deviceId, $"Device {deviceId}: start and Stop latency settings are supported only when PositionTracking.Mode='Timed'.");
            }
            return endpointStrategy.Value == CoverEndpointStrategy.HardwareEndstop
                ? Invalid(deviceId, $"Device {deviceId}: PositionTracking.EndpointStrategy='HardwareEndstop' requires PositionTracking.Mode='Timed'.")
                : Native(deviceId);
        }

        var open = ReadRequiredNumber(settings, "OpenDurationSeconds", deviceId);
        var close = ReadRequiredNumber(settings, "CloseDurationSeconds", deviceId);
        var margin = ReadOptionalNumber(settings, "EndstopMarginSeconds", 1, deviceId);
        var interval = ReadOptionalInteger(settings, "UpdateIntervalMilliseconds", 500, deviceId);
        var openStartDelay = ReadOptionalInteger(settings, "OpenStartDelayMilliseconds", 0, deviceId);
        var closeStartDelay = ReadOptionalInteger(settings, "CloseStartDelayMilliseconds", 0, deviceId);
        var stopDelay = ReadOptionalInteger(settings, "StopDelayMilliseconds", 0, deviceId);
        var error = open.Error ?? close.Error ?? margin.Error ?? interval.Error
            ?? openStartDelay.Error ?? closeStartDelay.Error ?? stopDelay.Error
            ?? ValidateRange(open.Value, "OpenDurationSeconds", 0, MaximumTravelDurationSeconds, deviceId)
            ?? ValidateRange(close.Value, "CloseDurationSeconds", 0, MaximumTravelDurationSeconds, deviceId)
            ?? ValidateNonNegativeRange(margin.Value, "EndstopMarginSeconds", MaximumEndstopMarginSeconds, deviceId)
            ?? ValidateInterval(interval.Value, deviceId)
            ?? ValidateLatency(openStartDelay.Value, "OpenStartDelayMilliseconds", deviceId)
            ?? ValidateLatency(closeStartDelay.Value, "CloseStartDelayMilliseconds", deviceId)
            ?? ValidateLatency(stopDelay.Value, "StopDelayMilliseconds", deviceId);

        if (error != null) return Invalid(deviceId, error);

        // Keep the original fingerprint for TimedStop so existing installations
        // retain their estimates when the new optional property is omitted.
        var fingerprint = endpointStrategy.Value == CoverEndpointStrategy.TimedStop
            ? string.Join('|',
                "Timed",
                open.Value!.Value.ToString("R", CultureInfo.InvariantCulture),
                close.Value!.Value.ToString("R", CultureInfo.InvariantCulture),
                margin.Value!.Value.ToString("R", CultureInfo.InvariantCulture))
            : string.Join('|',
                "Timed",
                endpointStrategy.Value.ToString(),
                open.Value!.Value.ToString("R", CultureInfo.InvariantCulture),
                close.Value!.Value.ToString("R", CultureInfo.InvariantCulture),
                margin.Value!.Value.ToString("R", CultureInfo.InvariantCulture));
        if (openStartDelay.Value != 0 || closeStartDelay.Value != 0 || stopDelay.Value != 0)
        {
            fingerprint = string.Join('|', fingerprint,
                openStartDelay.Value!.Value.ToString(CultureInfo.InvariantCulture),
                closeStartDelay.Value!.Value.ToString(CultureInfo.InvariantCulture),
                stopDelay.Value!.Value.ToString(CultureInfo.InvariantCulture));
        }
        var timedSettings = new TimedCoverSettings(
            deviceId,
            open.Value.Value,
            close.Value.Value,
            margin.Value.Value,
            interval.Value!.Value,
            endpointStrategy.Value,
            openStartDelay.Value!.Value,
            closeStartDelay.Value!.Value,
            stopDelay.Value!.Value,
            fingerprint);
        return new CoverDeviceConfiguration(deviceId, mode, timedSettings, fingerprint, null);
    }

    private static CoverDeviceConfiguration Native(int deviceId) =>
        new(deviceId, CoverTrackingMode.Native, null, "Native", null);

    private static CoverDeviceConfiguration Invalid(int deviceId, string error) =>
        new(deviceId, CoverTrackingMode.Timed, null, $"Invalid:{error}", error);

    private static bool TryReadDeviceId(JObject entry, out int deviceId)
    {
        deviceId = 0;
        var id = entry["Id"];
        if (id?.Type != JTokenType.Integer
            || !long.TryParse(id.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            || value is <= 0 or > int.MaxValue) return false;
        deviceId = (int)value;
        return true;
    }

    private static (double? Value, string? Error) ReadRequiredNumber(JObject source, string key, int deviceId)
    {
        if (source[key] == null) return (null, $"Device {deviceId}: PositionTracking.{key} is required for timed tracking.");
        return ReadNumber(source, key, deviceId);
    }

    private static (double? Value, string? Error) ReadOptionalNumber(JObject source, string key, double defaultValue, int deviceId) =>
        source[key] == null ? (defaultValue, null) : ReadNumber(source, key, deviceId);

    private static (double? Value, string? Error) ReadNumber(JObject source, string key, int deviceId)
    {
        var token = source[key];
        if (token?.Type is not (JTokenType.Integer or JTokenType.Float))
            return (null, $"Device {deviceId}: PositionTracking.{key} must be a finite JSON number.");

        double value;
        try { value = token.Value<double>(); }
        catch (OverflowException) { return (null, $"Device {deviceId}: PositionTracking.{key} must be finite."); }
        return double.IsFinite(value)
            ? (value, null)
            : (null, $"Device {deviceId}: PositionTracking.{key} must be finite.");
    }

    private static (int? Value, string? Error) ReadOptionalInteger(JObject source, string key, int defaultValue, int deviceId)
    {
        if (source[key] == null) return (defaultValue, null);
        var token = source[key];
        if (token?.Type != JTokenType.Integer
            || !long.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            || value is < int.MinValue or > int.MaxValue)
            return (null, $"Device {deviceId}: PositionTracking.{key} must be an integer.");
        return ((int)value, null);
    }

    private static (CoverEndpointStrategy Value, string? Error) ReadEndpointStrategy(JObject settings, int deviceId)
    {
        const CoverEndpointStrategy defaultStrategy = CoverEndpointStrategy.TimedStop;
        var token = settings["EndpointStrategy"];
        if (token == null) return (defaultStrategy, null);
        if (token.Type != JTokenType.String
            || !Enum.TryParse<CoverEndpointStrategy>(token.Value<string>(), ignoreCase: true, out var strategy)
            || !Enum.IsDefined(strategy))
        {
            return (defaultStrategy,
                $"Device {deviceId}: PositionTracking.EndpointStrategy must be 'TimedStop' or 'HardwareEndstop'.");
        }

        return (strategy, null);
    }

    private static string? ValidateRange(double? value, string key, double exclusiveMinimum, double maximum, int deviceId)
    {
        if (value == null || value <= exclusiveMinimum || value > maximum)
            return $"Device {deviceId}: PositionTracking.{key} must be greater than {exclusiveMinimum.ToString(CultureInfo.InvariantCulture)} and at most {maximum.ToString(CultureInfo.InvariantCulture)} seconds.";
        return null;
    }

    private static string? ValidateNonNegativeRange(double? value, string key, double maximum, int deviceId)
    {
        if (value == null || value < 0 || value > maximum)
            return $"Device {deviceId}: PositionTracking.{key} must be between 0 and {maximum.ToString(CultureInfo.InvariantCulture)} seconds.";
        return null;
    }

    private static string? ValidateInterval(int? value, int deviceId) =>
        value is < MinimumUpdateIntervalMilliseconds or > MaximumUpdateIntervalMilliseconds
            ? $"Device {deviceId}: PositionTracking.UpdateIntervalMilliseconds must be between {MinimumUpdateIntervalMilliseconds} and {MaximumUpdateIntervalMilliseconds}."
            : null;

    private static string? ValidateLatency(int? value, string key, int deviceId) =>
        value is < 0 or > MaximumLatencyMilliseconds
            ? $"Device {deviceId}: PositionTracking.{key} must be between 0 and {MaximumLatencyMilliseconds} milliseconds."
            : null;
}

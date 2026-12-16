using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SmartFriends.Covers.Models;
using SmartFriends.Covers.Positioning;

namespace SmartFriends.Covers.Configuration;

public sealed class CoverConfigurationLoader
{
    public const string DeviceMapFile = "deviceMap.json";
    private const double MaximumTravelDurationSeconds = 3_600;
    private const double MaximumEndstopMarginSeconds = 60;
    private const int MinimumUpdateIntervalMilliseconds = 100;
    private const int MaximumUpdateIntervalMilliseconds = 60_000;
    private const int MaximumLatencyMilliseconds = 60_000;
    private const int MaximumCalibrationPoints = TimedCoverPositionModel.MaximumCalibrationPoints;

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
                || settings.Property("StopDelayMilliseconds", StringComparison.OrdinalIgnoreCase) != null
                || settings.Property("PositionModel", StringComparison.OrdinalIgnoreCase) != null
                || settings.Property("OpeningCurve", StringComparison.OrdinalIgnoreCase) != null
                || settings.Property("ClosingCurve", StringComparison.OrdinalIgnoreCase) != null)
            {
                return Invalid(deviceId, $"Device {deviceId}: latency and position model settings are supported only when PositionTracking.Mode='Timed'.");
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
        var positionModel = ReadPositionModel(settings, deviceId);
        var openingCurve = ReadCurve(settings, "OpeningCurve", CoverMotionState.Opening, deviceId);
        var closingCurve = ReadCurve(settings, "ClosingCurve", CoverMotionState.Closing, deviceId);
        var error = open.Error ?? close.Error ?? margin.Error ?? interval.Error
            ?? openStartDelay.Error ?? closeStartDelay.Error ?? stopDelay.Error
            ?? positionModel.Error ?? openingCurve.Error ?? closingCurve.Error
            ?? ValidateRange(open.Value, "OpenDurationSeconds", 0, MaximumTravelDurationSeconds, deviceId)
            ?? ValidateRange(close.Value, "CloseDurationSeconds", 0, MaximumTravelDurationSeconds, deviceId)
            ?? ValidateNonNegativeRange(margin.Value, "EndstopMarginSeconds", MaximumEndstopMarginSeconds, deviceId)
            ?? ValidateInterval(interval.Value, deviceId)
            ?? ValidateLatency(openStartDelay.Value, "OpenStartDelayMilliseconds", deviceId)
            ?? ValidateLatency(closeStartDelay.Value, "CloseStartDelayMilliseconds", deviceId)
            ?? ValidateLatency(stopDelay.Value, "StopDelayMilliseconds", deviceId)
            ?? ValidatePositionModelSettings(settings, positionModel.Value, openingCurve.Value, closingCurve.Value, deviceId);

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
        if (positionModel.Value == CoverPositionModelKind.PiecewiseLinear)
        {
            fingerprint = string.Join('|', fingerprint,
                "PositionModel", "PiecewiseLinear",
                "Opening", FormatCurve(openingCurve.Value!),
                "Closing", FormatCurve(closingCurve.Value!));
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
            fingerprint)
        {
            PositionModel = positionModel.Value,
            OpeningCurve = openingCurve.Value ?? Array.Empty<PositionCurvePoint>(),
            ClosingCurve = closingCurve.Value ?? Array.Empty<PositionCurvePoint>(),
            CalibrationFingerprint = CreateCalibrationFingerprint(positionModel.Value,
                open.Value.Value, close.Value.Value, openingCurve.Value, closingCurve.Value)
        };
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

    private static (CoverPositionModelKind Value, string? Error) ReadPositionModel(JObject settings, int deviceId)
    {
        var token = GetPropertyValue(settings, "PositionModel");
        if (token == null) return (CoverPositionModelKind.Linear, null);
        if (token.Type == JTokenType.String)
        {
            var value = token.Value<string>();
            if (string.Equals(value, "Linear", StringComparison.OrdinalIgnoreCase))
                return (CoverPositionModelKind.Linear, null);
            if (string.Equals(value, "PiecewiseLinear", StringComparison.OrdinalIgnoreCase))
                return (CoverPositionModelKind.PiecewiseLinear, null);
        }

        return (CoverPositionModelKind.Linear,
            $"Device {deviceId}: PositionTracking.PositionModel must be 'Linear' or 'PiecewiseLinear'.");
    }

    private static (IReadOnlyList<PositionCurvePoint>? Value, string? Error) ReadCurve(
        JObject settings,
        string key,
        CoverMotionState direction,
        int deviceId)
    {
        var token = GetPropertyValue(settings, key);
        if (token == null) return (null, null);
        if (token is not JArray array)
            return (null, $"Device {deviceId}: PositionTracking.{key} must be an array of calibration point objects.");
        if (array.Count is < 2 or > MaximumCalibrationPoints)
            return (null, $"Device {deviceId}: PositionTracking.{key} must contain 2 to {MaximumCalibrationPoints} points.");

        var points = new List<PositionCurvePoint>(array.Count);
        for (var index = 0; index < array.Count; index++)
        {
            if (array[index] is not JObject point)
                return (null, $"Device {deviceId}: PositionTracking.{key}[{index}] must be an object with TimePercent and PositionPercent.");
            var time = ReadPointNumber(point, "TimePercent", key, index, deviceId);
            var position = ReadPointNumber(point, "PositionPercent", key, index, deviceId);
            if (time.Error != null || position.Error != null)
                return (null, time.Error ?? position.Error);
            points.Add(new PositionCurvePoint(time.Value!.Value, position.Value!.Value));
        }

        var validationError = ValidateCurve(points, key, direction, deviceId);
        return validationError == null ? (points, null) : (null, validationError);
    }

    private static (double? Value, string? Error) ReadPointNumber(
        JObject point,
        string key,
        string curve,
        int index,
        int deviceId)
    {
        var token = GetPropertyValue(point, key);
        if (token?.Type is not (JTokenType.Integer or JTokenType.Float))
            return (null, $"Device {deviceId}: PositionTracking.{curve}[{index}].{key} must be a finite JSON number.");
        double value;
        try { value = token.Value<double>(); }
        catch (OverflowException)
        {
            return (null, $"Device {deviceId}: PositionTracking.{curve}[{index}].{key} must be finite.");
        }
        return double.IsFinite(value)
            ? (value, null)
            : (null, $"Device {deviceId}: PositionTracking.{curve}[{index}].{key} must be finite.");
    }

    private static string? ValidatePositionModelSettings(
        JObject settings,
        CoverPositionModelKind model,
        IReadOnlyList<PositionCurvePoint>? openingCurve,
        IReadOnlyList<PositionCurvePoint>? closingCurve,
        int deviceId)
    {
        var hasOpening = GetPropertyValue(settings, "OpeningCurve") != null;
        var hasClosing = GetPropertyValue(settings, "ClosingCurve") != null;
        if (model == CoverPositionModelKind.PiecewiseLinear)
        {
            if (!hasOpening || openingCurve == null)
                return $"Device {deviceId}: PositionTracking.OpeningCurve is required when PositionModel is 'PiecewiseLinear'.";
            if (!hasClosing || closingCurve == null)
                return $"Device {deviceId}: PositionTracking.ClosingCurve is required when PositionModel is 'PiecewiseLinear'.";
            return null;
        }

        return hasOpening || hasClosing
            ? $"Device {deviceId}: PositionTracking.OpeningCurve and ClosingCurve require PositionModel='PiecewiseLinear'."
            : null;
    }

    private static string? ValidateCurve(
        IReadOnlyList<PositionCurvePoint> curve,
        string key,
        CoverMotionState direction,
        int deviceId)
    {
        var expectedStart = direction == CoverMotionState.Opening ? 0d : 100d;
        var expectedEnd = direction == CoverMotionState.Opening ? 100d : 0d;
        if (curve[0].TimePercent != 0 || curve[0].PositionPercent != expectedStart)
            return $"Device {deviceId}: PositionTracking.{key} must begin at (TimePercent: 0, PositionPercent: {expectedStart.ToString(CultureInfo.InvariantCulture)}).";
        if (curve[^1].TimePercent != 100 || curve[^1].PositionPercent != expectedEnd)
            return $"Device {deviceId}: PositionTracking.{key} must end at (TimePercent: 100, PositionPercent: {expectedEnd.ToString(CultureInfo.InvariantCulture)}).";

        for (var index = 0; index < curve.Count; index++)
        {
            var point = curve[index];
            if (point.TimePercent is < 0 or > 100)
                return $"Device {deviceId}: PositionTracking.{key}[{index}].TimePercent must be between 0 and 100.";
            if (point.PositionPercent is < 0 or > 100)
                return $"Device {deviceId}: PositionTracking.{key}[{index}].PositionPercent must be between 0 and 100.";
            if (index == 0) continue;
            var previous = curve[index - 1];
            if (point.TimePercent <= previous.TimePercent)
                return $"Device {deviceId}: PositionTracking.{key} TimePercent values must be strictly increasing with no duplicates.";
            if (direction == CoverMotionState.Opening
                    ? point.PositionPercent < previous.PositionPercent
                    : point.PositionPercent > previous.PositionPercent)
                return $"Device {deviceId}: PositionTracking.{key} PositionPercent values must be monotonic in the {(direction == CoverMotionState.Opening ? "opening" : "closing")} direction; flat segments are allowed.";
        }
        return null;
    }

    private static string FormatCurve(IReadOnlyList<PositionCurvePoint> points) =>
        string.Join(';', points.Select(point =>
            $"{point.TimePercent.ToString("R", CultureInfo.InvariantCulture)},{point.PositionPercent.ToString("R", CultureInfo.InvariantCulture)}"));

    private static string CreateCalibrationFingerprint(
        CoverPositionModelKind model,
        double openDuration,
        double closeDuration,
        IReadOnlyList<PositionCurvePoint>? openingCurve,
        IReadOnlyList<PositionCurvePoint>? closingCurve)
    {
        var material = string.Join('|', model.ToString(),
            openDuration.ToString("R", CultureInfo.InvariantCulture),
            closeDuration.ToString("R", CultureInfo.InvariantCulture),
            model == CoverPositionModelKind.PiecewiseLinear ? FormatCurve(openingCurve!) : string.Empty,
            model == CoverPositionModelKind.PiecewiseLinear ? FormatCurve(closingCurve!) : string.Empty);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return $"sha256:{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static JToken? GetPropertyValue(JObject source, string key) =>
        source.Properties().FirstOrDefault(property => string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))?.Value;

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

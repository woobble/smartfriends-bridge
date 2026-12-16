using System.Globalization;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SmartFriends.Covers.Models;
using System.Text;

namespace SmartFriends.Covers.Persistence;

public sealed class PositionStateStore
{
    public const string FileName = "positions.json";
    private const int CurrentVersion = 1;

    private readonly string _path;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, PersistedCoverState> _devices = [];
    private readonly Dictionary<int, JToken> _invalidDeviceRecords = [];
    private readonly Dictionary<int, string> _configurationFingerprints = [];
    private bool _loadFailed;

    public PositionStateStore(string dataPath, ILogger logger)
    {
        _path = Path.Combine(dataPath ?? string.Empty, FileName);
        _logger = logger;
    }

    public async Task<CoverStateLoadResult> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _devices.Clear();
            _invalidDeviceRecords.Clear();
            _configurationFingerprints.Clear();
            _loadFailed = false;
            if (!File.Exists(_path))
            {
                return Snapshot(invalidDeviceIds: new HashSet<int>(), error: null);
            }

            JObject document;
            try
            {
                if (new FileInfo(_path).Length > 4 * 1024 * 1024)
                    throw new InvalidDataException("The persisted position state exceeds the 4 MiB limit.");
                document = JObject.Parse(await File.ReadAllTextAsync(_path, cancellationToken));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                _loadFailed = true;
                var error = $"Position state file '{_path}' could not be read: {exception.Message}";
                _logger.LogError(exception, "{Message}; timed cover estimates start unknown and the file is preserved until an explicit correction or movement.", error);
                return Snapshot(new HashSet<int>(), error);
            }

            var versionToken = document["Version"];
            if (versionToken?.Type != JTokenType.Integer
                || !int.TryParse(versionToken.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var version)
                || version != CurrentVersion)
            {
                _loadFailed = true;
                var versionDescription = versionToken?.ToString() ?? "missing or invalid";
                var error = $"Position state file '{_path}' uses unsupported version {versionDescription}; supported version is {CurrentVersion}.";
                _logger.LogError("{Message} Timed cover estimates start unknown and the file is preserved until an explicit correction or movement.", error);
                return Snapshot(new HashSet<int>(), error);
            }

            var invalidIds = new HashSet<int>();
            if (document["Devices"] is not JObject devices || document["Configurations"] is not JObject configurations)
            {
                _loadFailed = true;
                var error = $"Position state file '{_path}' has an invalid schema; required Devices and Configurations objects are missing or malformed.";
                _logger.LogError("{Message} Timed cover estimates start unknown and the file is preserved until an explicit correction or movement.", error);
                return Snapshot(invalidIds, error);
            }

            foreach (var property in devices.Properties())
            {
                if (!int.TryParse(property.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var deviceId) || deviceId <= 0
                    || property.Value is not JObject device)
                {
                    _logger.LogWarning("Ignoring malformed position record '{DeviceKey}' in {Path}.", property.Name, _path);
                    continue;
                }

                if (!TryReadDeviceState(device, out var state))
                {
                    invalidIds.Add(deviceId);
                    _invalidDeviceRecords[deviceId] = property.Value.DeepClone();
                    _logger.LogError("Position state for timed cover {DeviceId} is invalid in {Path}; that cover starts unknown.", deviceId, _path);
                    continue;
                }

                _devices[deviceId] = state;
            }

            foreach (var property in configurations.Properties())
            {
                if (int.TryParse(property.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var deviceId)
                    && deviceId > 0 && property.Value.Type == JTokenType.String)
                {
                    _configurationFingerprints[deviceId] = property.Value.Value<string>() ?? string.Empty;
                }
                else
                {
                    _logger.LogWarning("Ignoring malformed configuration fingerprint '{DeviceKey}' in {Path}.", property.Name, _path);
                }
            }

            return Snapshot(invalidIds, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(
        int deviceId,
        PersistedCoverState state,
        string configurationFingerprint,
        CancellationToken cancellationToken = default,
        bool allowReplaceCorrupt = false)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var wasLoadFailed = _loadFailed;
            if (_loadFailed)
            {
                if (!allowReplaceCorrupt)
                    throw new IOException($"Position state file '{_path}' is corrupt or uses an unsupported version; refusing to overwrite it automatically.");

                await PreserveUnreadableFileAsync(cancellationToken);
                _loadFailed = false;
            }

            var hadState = _devices.TryGetValue(deviceId, out var previousState);
            var hadFingerprint = _configurationFingerprints.TryGetValue(deviceId, out var previousFingerprint);
            var hadInvalidState = _invalidDeviceRecords.TryGetValue(deviceId, out var previousInvalidState);
            _devices[deviceId] = state;
            _invalidDeviceRecords.Remove(deviceId);
            _configurationFingerprints[deviceId] = configurationFingerprint;
            try
            {
                await WriteAtomicAsync(cancellationToken);
                _loadFailed = false;
            }
            catch
            {
                if (hadState) _devices[deviceId] = previousState!;
                else _devices.Remove(deviceId);
                if (hadFingerprint) _configurationFingerprints[deviceId] = previousFingerprint!;
                else _configurationFingerprints.Remove(deviceId);
                if (hadInvalidState) _invalidDeviceRecords[deviceId] = previousInvalidState!;
                _loadFailed = wasLoadFailed;
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveConfigurationFingerprintsAsync(
        IReadOnlyDictionary<int, string> fingerprints,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_loadFailed) return;
            var previous = new Dictionary<int, string>(_configurationFingerprints);
            foreach (var fingerprint in fingerprints) _configurationFingerprints[fingerprint.Key] = fingerprint.Value;
            try { await WriteAtomicAsync(cancellationToken); }
            catch
            {
                _configurationFingerprints.Clear();
                foreach (var fingerprint in previous) _configurationFingerprints.Add(fingerprint.Key, fingerprint.Value);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteAtomicAsync(CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var devices = new JObject();
        foreach (var entry in _devices.OrderBy(x => x.Key))
        {
            devices[entry.Key.ToString(CultureInfo.InvariantCulture)] = new JObject
            {
                ["Position"] = entry.Value.Position == null ? JValue.CreateNull() : new JValue(entry.Value.Position.Value),
                ["Confidence"] = entry.Value.Confidence.ToString(),
                ["Movement"] = entry.Value.Motion.ToString(),
                ["TargetPosition"] = entry.Value.TargetPosition == null ? JValue.CreateNull() : new JValue(entry.Value.TargetPosition.Value),
                ["TravelCoordinate"] = entry.Value.TravelCoordinate == null ? JValue.CreateNull() : new JValue(entry.Value.TravelCoordinate.Value),
                ["TravelCoordinateDirection"] = entry.Value.TravelCoordinateDirection?.ToString(),
                ["TravelCoordinateAmbiguous"] = entry.Value.TravelCoordinateAmbiguous,
                ["LastPositionCorrection"] = entry.Value.LastPositionCorrection == null ? JValue.CreateNull() : new JValue(entry.Value.LastPositionCorrection.Value),
                ["LastEndstopCalibration"] = entry.Value.LastEndstopCalibration == null ? JValue.CreateNull() : new JValue(entry.Value.LastEndstopCalibration.Value),
                ["LastUpdated"] = entry.Value.LastUpdated
            };
        }
        foreach (var invalid in _invalidDeviceRecords.OrderBy(x => x.Key))
            devices[invalid.Key.ToString(CultureInfo.InvariantCulture)] = invalid.Value.DeepClone();

        var configurations = new JObject();
        foreach (var fingerprint in _configurationFingerprints.OrderBy(x => x.Key))
            configurations[fingerprint.Key.ToString(CultureInfo.InvariantCulture)] = fingerprint.Value;

        var document = new JObject
        {
            ["Version"] = CurrentVersion,
            ["Devices"] = devices,
            ["Configurations"] = configurations
        };

        var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporaryPath, fileOptions))
            {
                var contents = Encoding.UTF8.GetBytes(document.ToString(Formatting.Indented));
                await stream.WriteAsync(contents, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, _path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "Unable to atomically save timed cover positions to {Path}.", _path);
            throw;
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private async Task PreserveUnreadableFileAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path)) return;
        var backupPath = $"{_path}.unreadable-{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}.bak";
        await using var source = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        var backupOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 4096,
            Options = FileOptions.Asynchronous
        };
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            backupOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var destination = new FileStream(backupPath, backupOptions);
        await source.CopyToAsync(destination, cancellationToken);
        await destination.FlushAsync(cancellationToken);
        _logger.LogWarning("Preserved the unreadable timed cover position file as {BackupPath} before an explicit operator action replaced it.", backupPath);
    }

    private bool TryReadDeviceState(JObject value, out PersistedCoverState state)
    {
        state = new PersistedCoverState(null, CoverMotionState.Unknown, CoverPositionConfidence.Unknown, null, null, null, DateTimeOffset.MinValue);

        double? position;
        if (value["Position"] == null || value["Position"]!.Type == JTokenType.Null)
        {
            position = null;
        }
        else if (IsFiniteNumber(value["Position"]!, out var parsedPosition) && parsedPosition is >= 0 and <= 100)
        {
            position = parsedPosition;
        }
        else return false;

        double? target;
        if (value["TargetPosition"] == null || value["TargetPosition"]!.Type == JTokenType.Null)
        {
            target = null;
        }
        else if (IsFiniteNumber(value["TargetPosition"]!, out var parsedTarget) && parsedTarget is >= 0 and <= 100)
        {
            target = parsedTarget;
        }
        else return false;

        double? travelCoordinate;
        if (value["TravelCoordinate"] == null || value["TravelCoordinate"]!.Type == JTokenType.Null)
        {
            travelCoordinate = null;
        }
        else if (IsFiniteNumber(value["TravelCoordinate"]!, out var parsedCoordinate) && parsedCoordinate is >= 0 and <= 1)
        {
            travelCoordinate = parsedCoordinate;
        }
        else return false;

        CoverMotionState? travelCoordinateDirection = null;
        if (value["TravelCoordinateDirection"] is { Type: not JTokenType.Null } directionToken)
        {
            if (directionToken.Type != JTokenType.String
                || !Enum.TryParse(directionToken.Value<string>(), ignoreCase: true, out CoverMotionState parsedDirection)
                || parsedDirection is not (CoverMotionState.Opening or CoverMotionState.Closing)) return false;
            travelCoordinateDirection = parsedDirection;
        }

        var travelCoordinateAmbiguous = false;
        if (value["TravelCoordinateAmbiguous"] != null
            && (value["TravelCoordinateAmbiguous"]!.Type != JTokenType.Boolean
                || !bool.TryParse(value["TravelCoordinateAmbiguous"]!.Value<string>(), out travelCoordinateAmbiguous))) return false;
        if ((travelCoordinate == null) != (travelCoordinateDirection == null)) return false;

        if (!Enum.TryParse(value.Value<string>("Movement"), ignoreCase: true, out CoverMotionState motion)
            || !Enum.IsDefined(motion)
            || !Enum.TryParse(value.Value<string>("Confidence"), ignoreCase: true, out CoverPositionConfidence confidence)
            || !Enum.IsDefined(confidence)) return false;
        if (!DateTimeOffset.TryParse(value.Value<string>("LastUpdated"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var lastUpdated)) return false;

        DateTimeOffset? lastCorrection = null;
        if (value["LastPositionCorrection"] is { Type: not JTokenType.Null } lastCorrectionToken)
        {
            if (!DateTimeOffset.TryParse(lastCorrectionToken.Value<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedCorrection)) return false;
            lastCorrection = parsedCorrection;
        }

        DateTimeOffset? lastEndstopCalibration = null;
        if (value["LastEndstopCalibration"] is { Type: not JTokenType.Null } calibrationToken)
        {
            if (!DateTimeOffset.TryParse(calibrationToken.Value<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedCalibration)) return false;
            lastEndstopCalibration = parsedCalibration;
        }

        var consistent = motion switch
        {
            CoverMotionState.Unknown => position == null && target == null && confidence == CoverPositionConfidence.Unknown,
            CoverMotionState.Opening or CoverMotionState.Closing => target != null
                && ((position == null && confidence == CoverPositionConfidence.Unknown)
                    || (position != null && confidence is CoverPositionConfidence.Estimated or CoverPositionConfidence.Uncertain)),
            CoverMotionState.Open => position == 100 && target == null
                && (confidence is CoverPositionConfidence.Estimated or CoverPositionConfidence.ManuallyCorrected),
            CoverMotionState.Closed => position == 0 && target == null
                && (confidence is CoverPositionConfidence.Estimated or CoverPositionConfidence.ManuallyCorrected),
            CoverMotionState.Stopped => position != null && target == null
                && (confidence is CoverPositionConfidence.Estimated or CoverPositionConfidence.ManuallyCorrected),
            CoverMotionState.Uncertain => target == null && confidence == CoverPositionConfidence.Uncertain,
            _ => false
        };
        if (!consistent) return false;

        state = new PersistedCoverState(position, motion, confidence, target, lastCorrection, lastEndstopCalibration,
            lastUpdated, travelCoordinate, travelCoordinateDirection, travelCoordinateAmbiguous);
        return true;
    }

    private static bool IsFiniteNumber(JToken token, out double value)
    {
        value = 0;
        if (token.Type is not (JTokenType.Integer or JTokenType.Float)) return false;
        value = token.Value<double>();
        return double.IsFinite(value);
    }

    private CoverStateLoadResult Snapshot(IReadOnlySet<int> invalidDeviceIds, string? error) =>
        new(new Dictionary<int, PersistedCoverState>(_devices),
            new Dictionary<int, string>(_configurationFingerprints),
            invalidDeviceIds,
            error);
}

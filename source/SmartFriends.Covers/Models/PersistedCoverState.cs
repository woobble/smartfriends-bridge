namespace SmartFriends.Covers.Models;

public sealed record PersistedCoverState(
    double? Position,
    CoverMotionState Motion,
    CoverPositionConfidence Confidence,
    double? TargetPosition,
    DateTimeOffset? LastPositionCorrection,
    DateTimeOffset? LastEndstopCalibration,
    DateTimeOffset LastUpdated,
    double? TravelCoordinate = null,
    CoverMotionState? TravelCoordinateDirection = null,
    bool TravelCoordinateAmbiguous = false);

public sealed record CoverStateLoadResult(
    IReadOnlyDictionary<int, PersistedCoverState> Devices,
    IReadOnlyDictionary<int, string> ConfigurationFingerprints,
    IReadOnlySet<int> InvalidDeviceIds,
    string? Error);

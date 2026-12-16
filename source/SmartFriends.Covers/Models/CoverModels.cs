namespace SmartFriends.Covers.Models;

public enum CoverTrackingMode
{
    Native,
    Timed
}

public enum CoverEndpointStrategy
{
    TimedStop,
    HardwareEndstop
}

public enum MovementTerminationPolicy
{
    ScheduledStop,
    HardwareEndstopObservation
}

public enum CoverMotionState
{
    Unknown,
    Opening,
    Closing,
    Stopped,
    Open,
    Closed,
    Uncertain
}

public enum CoverPositionConfidence
{
    Unknown,
    Estimated,
    ManuallyCorrected,
    Uncertain
}

public enum CoverEndpoint
{
    Open,
    Closed
}

public sealed record TimedCoverSettings(
    int DeviceId,
    double OpenDurationSeconds,
    double CloseDurationSeconds,
    double EndstopMarginSeconds,
    int UpdateIntervalMilliseconds,
    CoverEndpointStrategy EndpointStrategy,
    int OpenStartDelayMilliseconds,
    int CloseStartDelayMilliseconds,
    int StopDelayMilliseconds,
    string ConfigurationFingerprint);

public sealed record CoverDeviceConfiguration(
    int DeviceId,
    CoverTrackingMode Mode,
    TimedCoverSettings? TimedSettings,
    string ConfigurationFingerprint,
    string? Error)
{
    public bool IsManaged => Mode == CoverTrackingMode.Timed || Error != null;
    public bool IsValidTimed => Mode == CoverTrackingMode.Timed && TimedSettings != null && Error == null;
}

public sealed record TimedCoverSnapshot(
    int DeviceId,
    double? Position,
    CoverMotionState Motion,
    CoverPositionConfidence Confidence,
    double? TargetPosition,
    bool TravelTimesConfigured,
    DateTimeOffset? LastPositionCorrection,
    DateTimeOffset? LastEndstopCalibration,
    string? Diagnostic,
    DateTimeOffset LastUpdated)
{
    public string CommandDispatchState { get; init; } = "Idle";
    public double? CommandQueueWaitMilliseconds { get; init; }
    public double? ClientWriteWaitMilliseconds { get; init; }
    public double? CommandTransmissionMilliseconds { get; init; }
    public double? StopDeadlineLatenessMilliseconds { get; init; }
    public int OpenStartDelayMilliseconds { get; init; }
    public int CloseStartDelayMilliseconds { get; init; }
    public int StopDelayMilliseconds { get; init; }
}

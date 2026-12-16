using System.Globalization;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartFriends.Api;
using SmartFriends.Api.Models;
using SmartFriends.Covers.Configuration;
using SmartFriends.Covers.Contracts;
using SmartFriends.Covers.Models;
using SmartFriends.Covers.Persistence;
using SmartFriends.Covers.Positioning;

namespace SmartFriends.Covers;

public sealed class TimedCoverCoordinator : IHostedService, ITimedCoverService, IAsyncDisposable
{
    private sealed class Runtime(TimedCoverSettings settings)
    {
        public readonly TimedCoverSettings Settings = settings;
        public readonly TimedCoverPositionModel PositionModel = new(settings);
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly object StateLock = new();
        public double? Position;
        public double? StartPosition;
        public double? TargetPosition;
        public double? CurrentTravelCoordinate;
        public CoverMotionState? TravelCoordinateDirection;
        public double? StartTravelCoordinate;
        public double? TargetTravelCoordinate;
        public bool TravelCoordinateAmbiguous;
        public CoverMotionState Motion = CoverMotionState.Unknown;
        public CoverPositionConfidence Confidence = CoverPositionConfidence.Unknown;
        public long StartTimestamp;
        public TimeSpan EstimatedStartDelay;
        public TimeSpan CompletionObservationDuration;
        public MovementTerminationPolicy TerminationPolicy = MovementTerminationPolicy.ScheduledStop;
        public bool MovementCommandTransmissionSucceeded;
        public DateTimeOffset LastUpdated;
        public DateTimeOffset? LastPositionCorrection;
        public DateTimeOffset? LastEndstopCalibration;
        public bool CalibrationInProgress;
        public string? Diagnostic;
        public string? MotorKind;
        public int MotorDeviceId;
        public IReadOnlyDictionary<long, string> MotorCommandNames = new Dictionary<long, string>();
        public long Generation;
        public CancellationTokenSource? OperationCancellation;
        public Task? OperationTask;
        public readonly Dictionary<string, long> ExpectedCommandEchoes = new(StringComparer.OrdinalIgnoreCase);
        public long LastValueTimestamp;
        public int LastCounter;
        public double? LastCommandQueueWaitMilliseconds;
        public double? LastClientWriteWaitMilliseconds;
        public double? LastCommandTransmissionMilliseconds;
        public double? LastStopDeadlineLatenessMilliseconds;
        public string? LastExternalCommand;
        public readonly List<Task> OperationTasks = [];
    }

    private sealed record DeviceUpdateWorkItem(DeviceValue Value, long SessionEpoch);

    private readonly ISmartFriendsCoverSession _session;
    private readonly PositionStateStore _stateStore;
    private readonly ILogger<TimedCoverCoordinator> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly IReadOnlyDictionary<int, CoverDeviceConfiguration> _configurations;
    private readonly Dictionary<int, Runtime> _runtimes = [];
    private readonly Channel<DeviceUpdateWorkItem> _deviceUpdates = Channel.CreateBounded<DeviceUpdateWorkItem>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    private readonly object _pendingPersistenceLock = new();
    private readonly Dictionary<int, string> _pendingPersistence = [];
    private readonly SemaphoreSlim _persistenceSignal = new(0, 1);
    private readonly SemaphoreSlim _persistenceWriteGate = new(1, 1);
    private CancellationTokenSource? _stopping;
    private Task? _deviceUpdateTask;
    private Task? _persistenceTask;
    private int _sessionEpoch;
    private int _started;
    private int _stoppingRequested;

    public event EventHandler<TimedCoverSnapshot>? StateChanged;

    public TimedCoverCoordinator(
        ISmartFriendsCoverSession session,
        PositionStateStore stateStore,
        CoverConfigurationLoader configurationLoader,
        string dataPath,
        ILogger<TimedCoverCoordinator> logger,
        TimeProvider? timeProvider = null)
        : this(session, stateStore, configurationLoader, dataPath, dataPath, logger, timeProvider)
    {
    }

    public TimedCoverCoordinator(
        ISmartFriendsCoverSession session,
        PositionStateStore stateStore,
        CoverConfigurationLoader configurationLoader,
        string configurationPath,
        string dataPath,
        ILogger<TimedCoverCoordinator> logger,
        TimeProvider? timeProvider = null)
    {
        _session = session;
        _stateStore = stateStore;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _configurations = configurationLoader.Load(configurationPath);

        foreach (var configuration in _configurations.Values.Where(x => x.IsValidTimed))
            _runtimes.Add(configuration.DeviceId, new Runtime(configuration.TimedSettings!)
            {
                LastUpdated = _timeProvider.GetUtcNow(),
                Diagnostic = "SmartFriends device capabilities have not been checked yet."
            });

        foreach (var configuration in _configurations.Values.Where(x => x.Error != null))
            _logger.LogError("{CoverConfigurationError}", configuration.Error);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _stoppingRequested) != 0)
            throw new InvalidOperationException("A stopped timed cover coordinator cannot be started again.");
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        cancellationToken.ThrowIfCancellationRequested();

        var stored = await _stateStore.LoadAsync(cancellationToken);
        RestoreState(stored);
        if (stored.Error != null)
        {
            foreach (var runtime in _runtimes.Values)
                runtime.Diagnostic = stored.Error;
        }
        if (stored.Error == null)
        {
            foreach (var configuration in _configurations.Values.Where(x => x.Error == null))
            {
                if (!stored.InvalidDeviceIds.Contains(configuration.DeviceId)
                    && stored.Devices.ContainsKey(configuration.DeviceId)
                    && (!stored.ConfigurationFingerprints.TryGetValue(configuration.DeviceId, out var previous)
                        || !string.Equals(previous, configuration.ConfigurationFingerprint, StringComparison.Ordinal))
                    && _runtimes.TryGetValue(configuration.DeviceId, out var runtime))
                {
                    lock (runtime.StateLock)
                    {
                        runtime.Motion = CoverMotionState.Uncertain;
                        runtime.Confidence = CoverPositionConfidence.Uncertain;
                        runtime.TargetPosition = null;
                        runtime.CalibrationInProgress = false;
                        runtime.LastEndstopCalibration = null;
                        runtime.Diagnostic = "Timed cover mode, endpoint strategy, or travel calibration changed; correct the position or recalibrate at an endstop.";
                        runtime.LastUpdated = _timeProvider.GetUtcNow();
                    }

                    await PersistAsync(runtime, cancellationToken, allowReplaceCorrupt: false);
                }
            }

            await _stateStore.SaveConfigurationFingerprintsAsync(
                _configurations.Values.Where(x => x.Error == null).ToDictionary(x => x.DeviceId, x => x.ConfigurationFingerprint),
                cancellationToken);
        }

        _stopping = new CancellationTokenSource();
        _session.DeviceUpdated += SessionDeviceUpdated;
        _session.ReadinessChanged += SessionReadinessChanged;
        _session.StateChanged += SessionStateChanged;
        _deviceUpdateTask = ProcessDeviceUpdatesAsync(_stopping.Token);
        _persistenceTask = ProcessPersistenceQueueAsync(_stopping.Token);
        if (_session.Ready) ReconcileMotorCommands(_session.GetDeviceMastersSnapshot(), force: true);
    }

    public bool IsManaged(int deviceId) =>
        _configurations.TryGetValue(deviceId, out var configuration) && configuration.IsManaged;

    public bool IsTimedCover(int deviceId)
    {
        return _runtimes.ContainsKey(deviceId);
    }

    public string? GetConfigurationError(int deviceId)
    {
        if (_configurations.TryGetValue(deviceId, out var configuration) && configuration.Error != null)
            return configuration.Error;
        if (!_runtimes.TryGetValue(deviceId, out var runtime)) return null;
        lock (runtime.StateLock) return runtime.Diagnostic;
    }

    public TimedCoverSnapshot? GetState(int deviceId)
    {
        if (_runtimes.TryGetValue(deviceId, out var runtime)) return CreateSnapshot(runtime);
        if (!_configurations.TryGetValue(deviceId, out var configuration) || !configuration.IsManaged) return null;
        return new TimedCoverSnapshot(
            deviceId, null, CoverMotionState.Unknown, CoverPositionConfidence.Unknown, null,
            false, null, null, configuration.Error, _timeProvider.GetUtcNow());
    }

    public IReadOnlyList<TimedCoverSnapshot> GetStates() =>
        _configurations.Values.Where(x => x.IsManaged).OrderBy(x => x.DeviceId)
            .Select(x => GetState(x.DeviceId)!).ToArray();

    public async Task<bool> HandleCommandAsync(int deviceId, string? kind, string payload, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _stoppingRequested) != 0) return false;
        if (!_runtimes.TryGetValue(deviceId, out var runtime)) return false;
        if (string.IsNullOrWhiteSpace(payload)) return false;
        var command = payload.Trim();

        if (string.Equals(kind, "position", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParsePosition(command, out var target)) return false;
            return await SetTargetAsync(runtime, target, cancellationToken);
        }

        lock (runtime.StateLock)
        {
            if (kind != null
                && !string.Equals(kind, runtime.MotorKind, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(kind, "rollingShutter", StringComparison.OrdinalIgnoreCase)) return false;
        }

        if (EqualsAny(command, "up", "open")) return await MoveToEndpointAsync(runtime, CoverEndpoint.Open, cancellationToken, explicitCalibration: false);
        if (EqualsAny(command, "down", "close", "closed")) return await MoveToEndpointAsync(runtime, CoverEndpoint.Closed, cancellationToken, explicitCalibration: false);
        if (EqualsAny(command, "stop", "stopped")) return await StopAsync(runtime, cancellationToken, shutdown: false);
        return false;
    }

    public async Task<bool> CorrectPositionAsync(int deviceId, double position, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _stoppingRequested) != 0) return false;
        if (!_runtimes.TryGetValue(deviceId, out var runtime) || !IsValidPosition(position)) return false;
        await runtime.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (runtime.StateLock)
            {
                if (IsMoving(runtime.Motion)) return false;
            }

            var now = _timeProvider.GetUtcNow();
            double? previousPosition;
            CoverMotionState previousMotion;
            CoverPositionConfidence previousConfidence;
            double? previousTravelCoordinate;
            CoverMotionState? previousTravelCoordinateDirection;
            bool previousTravelCoordinateAmbiguous;
            DateTimeOffset? previousCorrection;
            DateTimeOffset previousUpdated;
            string? previousDiagnostic;
            lock (runtime.StateLock)
            {
                previousPosition = runtime.Position;
                previousMotion = runtime.Motion;
                previousConfidence = runtime.Confidence;
                previousTravelCoordinate = runtime.CurrentTravelCoordinate;
                previousTravelCoordinateDirection = runtime.TravelCoordinateDirection;
                previousTravelCoordinateAmbiguous = runtime.TravelCoordinateAmbiguous;
                previousCorrection = runtime.LastPositionCorrection;
                previousUpdated = runtime.LastUpdated;
                previousDiagnostic = runtime.Diagnostic;
                runtime.Position = position;
                runtime.StartPosition = null;
                runtime.TargetPosition = null;
                runtime.CurrentTravelCoordinate = null;
                runtime.TravelCoordinateDirection = null;
                runtime.StartTravelCoordinate = null;
                runtime.TargetTravelCoordinate = null;
                runtime.TravelCoordinateAmbiguous = false;
                runtime.Motion = position == 0 ? CoverMotionState.Closed
                    : position == 100 ? CoverMotionState.Open : CoverMotionState.Stopped;
                runtime.Confidence = CoverPositionConfidence.ManuallyCorrected;
                runtime.LastPositionCorrection = now;
                runtime.LastUpdated = now;
                runtime.TravelCoordinateAmbiguous = IsPositionAmbiguous(runtime, position);
                runtime.Diagnostic = runtime.TravelCoordinateAmbiguous
                    ? "The manual position lies on a flat calibration segment; the motor travel coordinate is not unique. Intermediate positioning is available only in a direction with a unique inverse coordinate or after endpoint referencing."
                    : null;
                runtime.LastExternalCommand = null;
            }

            try
            {
                await PersistAsync(runtime, cancellationToken, allowReplaceCorrupt: true);
            }
            catch (Exception exception)
            {
                lock (runtime.StateLock)
                {
                    runtime.Position = previousPosition;
                    runtime.Motion = previousMotion;
                    runtime.Confidence = previousConfidence;
                    runtime.CurrentTravelCoordinate = previousTravelCoordinate;
                    runtime.TravelCoordinateDirection = previousTravelCoordinateDirection;
                    runtime.TravelCoordinateAmbiguous = previousTravelCoordinateAmbiguous;
                    runtime.LastPositionCorrection = previousCorrection;
                    runtime.LastUpdated = previousUpdated;
                    runtime.Diagnostic = previousDiagnostic;
                }
                if (exception is not OperationCanceledException)
                    _logger.LogError(exception, "Unable to persist manual position correction for timed cover {DeviceId}.", deviceId);
                if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
                return false;
            }
            RaiseStateChanged(runtime);
            return true;
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    public Task<bool> CalibrateToEndstopAsync(int deviceId, CoverEndpoint endpoint, CancellationToken cancellationToken = default) =>
        Volatile.Read(ref _stoppingRequested) == 0 && _runtimes.TryGetValue(deviceId, out var runtime)
            ? MoveToEndpointAsync(runtime, endpoint, cancellationToken, explicitCalibration: true)
            : Task.FromResult(false);

    private async Task<bool> MoveToEndpointAsync(
        Runtime runtime,
        CoverEndpoint endpoint,
        CancellationToken cancellationToken,
        bool explicitCalibration)
    {
        if (Volatile.Read(ref _stoppingRequested) != 0) return false;
        if (!TryGetMotorKind(runtime, out var motorKind) || !_session.Ready) return false;
        await runtime.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!_session.Ready || !TryGetMotorKind(runtime, out motorKind)) return false;
            var target = endpoint == CoverEndpoint.Open ? 100d : 0d;
            var current = GetReliableCurrentPosition(runtime);
            var usesHardwareEndstop = runtime.Settings.EndpointStrategy == CoverEndpointStrategy.HardwareEndstop;
            bool alreadyMovingToTarget;
            bool alreadyAtTarget;
            lock (runtime.StateLock)
            {
                alreadyMovingToTarget = IsMoving(runtime.Motion) && runtime.TargetPosition == target;
                alreadyAtTarget = runtime.Motion is CoverMotionState.Open or CoverMotionState.Closed
                    && runtime.Position == target;
            }

            if (alreadyMovingToTarget && !explicitCalibration) return true;
            if (!usesHardwareEndstop && !explicitCalibration && (alreadyMovingToTarget || alreadyAtTarget)) return true;
            if (!usesHardwareEndstop && current != null && !explicitCalibration && Math.Abs(target - current.Value) < 0.0001)
                return true;

            var direction = endpoint == CoverEndpoint.Open ? CoverMotionState.Opening : CoverMotionState.Closing;
            var fullTravelSeconds = endpoint == CoverEndpoint.Open
                ? runtime.Settings.OpenDurationSeconds
                : runtime.Settings.CloseDurationSeconds;
            var startDelay = TimeSpan.FromMilliseconds(endpoint == CoverEndpoint.Open
                ? runtime.Settings.OpenStartDelayMilliseconds
                : runtime.Settings.CloseStartDelayMilliseconds);
            var referenceFromEstimatedEndpoint = usesHardwareEndstop && current == target;
            var movementStartPosition = referenceFromEstimatedEndpoint ? null : current;
            var startingCoordinate = current == null || referenceFromEstimatedEndpoint
                ? null
                : GetStartingTravelCoordinate(runtime, direction, current.Value);
            var terminationPolicy = usesHardwareEndstop
                ? MovementTerminationPolicy.HardwareEndstopObservation
                : MovementTerminationPolicy.ScheduledStop;
            var travel = usesHardwareEndstop || current == null || startingCoordinate == null
                ? TimeSpan.FromSeconds(fullTravelSeconds)
                : runtime.PositionModel.GetTravelDuration(direction, current.Value, target, fullTravelSeconds, startingCoordinate);
            travel += TimeSpan.FromSeconds(runtime.Settings.EndstopMarginSeconds);
            travel = terminationPolicy == MovementTerminationPolicy.HardwareEndstopObservation
                ? travel + startDelay
                : MaxZero(travel + startDelay - TimeSpan.FromMilliseconds(runtime.Settings.StopDelayMilliseconds));

            return await StartMovementLockedAsync(runtime, motorKind, direction, movementStartPosition, target, startingCoordinate, 1, travel, startDelay,
                terminationPolicy, cancellationToken, explicitCalibration);
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    private async Task<bool> SetTargetAsync(Runtime runtime, double target, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _stoppingRequested) != 0) return false;
        if (!IsValidPosition(target) || !TryGetMotorKind(runtime, out var motorKind) || !_session.Ready) return false;
        if (target == 100) return await MoveToEndpointAsync(runtime, CoverEndpoint.Open, cancellationToken, explicitCalibration: false);
        if (target == 0) return await MoveToEndpointAsync(runtime, CoverEndpoint.Closed, cancellationToken, explicitCalibration: false);

        await runtime.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!_session.Ready || !TryGetMotorKind(runtime, out motorKind)) return false;
            var current = GetReliableCurrentPosition(runtime);
            if (current == null) return false;

            bool sameTarget;
            bool moving;
            CoverMotionState existingDirection;
            CoverPositionConfidence confidence;
            double? startPosition;
            double? startTravelCoordinate;
            double? previousTargetTravelCoordinate;
            long startTimestamp;
            bool commandTransmitted;
            lock (runtime.StateLock)
            {
                sameTarget = runtime.TargetPosition == target;
                moving = IsMoving(runtime.Motion);
                existingDirection = runtime.Motion;
                confidence = runtime.Confidence;
                startPosition = runtime.StartPosition;
                startTravelCoordinate = runtime.StartTravelCoordinate;
                previousTargetTravelCoordinate = runtime.TargetTravelCoordinate;
                startTimestamp = runtime.StartTimestamp;
                commandTransmitted = runtime.MovementCommandTransmissionSucceeded;
            }

            if (confidence is CoverPositionConfidence.Unknown or CoverPositionConfidence.Uncertain) return false;
            if (moving && sameTarget) return true;
            if (Math.Abs(current.Value - target) < 0.0001)
            {
                if (!moving) return true;
                return await StopLockedAsync(runtime, cancellationToken, shutdown: false);
            }

            var direction = target > current.Value ? CoverMotionState.Opening : CoverMotionState.Closing;
            if (moving && direction == existingDirection && startPosition != null)
            {
                if (startTravelCoordinate == null)
                {
                    await ReportCoordinateAmbiguityLockedAsync(runtime, direction, startPosition.Value, cancellationToken);
                    return false;
                }
                var elapsed = Math.Max(0, _timeProvider.GetElapsedTime(startTimestamp).TotalSeconds);
                var fullTravel = direction == CoverMotionState.Opening
                    ? runtime.Settings.OpenDurationSeconds
                    : runtime.Settings.CloseDurationSeconds;
                var activeTargetTravelCoordinate = runtime.PositionModel.GetTargetTravelCoordinate(
                    direction, target, startTravelCoordinate.Value);
                var startDelay = TimeSpan.FromMilliseconds(direction == CoverMotionState.Opening
                    ? runtime.Settings.OpenStartDelayMilliseconds
                    : runtime.Settings.CloseStartDelayMilliseconds);
                var duration = MaxZero(TimeSpan.FromSeconds(Math.Max(0, activeTargetTravelCoordinate - startTravelCoordinate.Value) * fullTravel)
                    + startDelay - TimeSpan.FromMilliseconds(runtime.Settings.StopDelayMilliseconds));
                if (duration.TotalSeconds <= elapsed && commandTransmitted)
                    return await StopLockedAsync(runtime, cancellationToken, shutdown: false);

                double? previousTarget;
                TimeSpan previousDuration;
                TimeSpan previousStartDelay;
                MovementTerminationPolicy previousTerminationPolicy;
                bool previousCalibrationInProgress;
                string? previousDiagnostic;
                lock (runtime.StateLock)
                {
                    previousTarget = runtime.TargetPosition;
                    previousDuration = runtime.CompletionObservationDuration;
                    previousStartDelay = runtime.EstimatedStartDelay;
                    previousTerminationPolicy = runtime.TerminationPolicy;
                    previousCalibrationInProgress = runtime.CalibrationInProgress;
                    previousDiagnostic = runtime.Diagnostic;
                    runtime.TargetPosition = target;
                    runtime.TargetTravelCoordinate = activeTargetTravelCoordinate;
                    runtime.CompletionObservationDuration = duration;
                    runtime.EstimatedStartDelay = startDelay;
                    runtime.TerminationPolicy = MovementTerminationPolicy.ScheduledStop;
                    runtime.CalibrationInProgress = false;
                    runtime.LastUpdated = _timeProvider.GetUtcNow();
                    runtime.Diagnostic = null;
                }
                try
                {
                    await PersistAsync(runtime, cancellationToken, allowReplaceCorrupt: true);
                }
                catch
                {
                    lock (runtime.StateLock)
                    {
                        runtime.TargetPosition = previousTarget;
                        runtime.TargetTravelCoordinate = previousTargetTravelCoordinate;
                        runtime.CompletionObservationDuration = previousDuration;
                        runtime.EstimatedStartDelay = previousStartDelay;
                        runtime.TerminationPolicy = previousTerminationPolicy;
                        runtime.CalibrationInProgress = previousCalibrationInProgress;
                        runtime.Diagnostic = previousDiagnostic;
                    }
                    throw;
                }

                if (commandTransmitted) RestartMovementTaskLocked(runtime, motorKind);
                RaiseStateChanged(runtime);
                return true;
            }

            var startingTravelCoordinate = GetStartingTravelCoordinate(runtime, direction, current.Value);
            if (startingTravelCoordinate == null)
            {
                await ReportCoordinateAmbiguityLockedAsync(runtime, direction, current.Value, cancellationToken);
                return false;
            }
            var fullTravelDuration = direction == CoverMotionState.Opening
                ? runtime.Settings.OpenDurationSeconds
                : runtime.Settings.CloseDurationSeconds;
            var targetTravelCoordinate = runtime.PositionModel.GetTargetTravelCoordinate(
                direction, target, startingTravelCoordinate.Value);
            var travelDuration = TimeSpan.FromSeconds(Math.Max(0, targetTravelCoordinate - startingTravelCoordinate.Value)
                * fullTravelDuration);
            var startDelayMilliseconds = direction == CoverMotionState.Opening
                ? runtime.Settings.OpenStartDelayMilliseconds
                : runtime.Settings.CloseStartDelayMilliseconds;
            var durationFromTransmission = MaxZero(travelDuration
                + TimeSpan.FromMilliseconds(startDelayMilliseconds)
                - TimeSpan.FromMilliseconds(runtime.Settings.StopDelayMilliseconds));
            return await StartMovementLockedAsync(runtime, motorKind, direction, current, target,
                startingTravelCoordinate, targetTravelCoordinate, durationFromTransmission,
                TimeSpan.FromMilliseconds(startDelayMilliseconds),
                MovementTerminationPolicy.ScheduledStop, cancellationToken);
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    private async Task<bool> StartMovementLockedAsync(
        Runtime runtime,
        string motorKind,
        CoverMotionState direction,
        double? startingPosition,
        double target,
        double? startingTravelCoordinate,
        double? targetTravelCoordinate,
        TimeSpan duration,
        TimeSpan startDelay,
        MovementTerminationPolicy terminationPolicy,
        CancellationToken cancellationToken,
        bool endstopCalibration = false)
    {
        CoverMotionState previousMotion;
        CoverPositionConfidence previousConfidence;
        double? previousTravelCoordinate;
        CoverMotionState? previousTravelCoordinateDirection;
        bool previousTravelCoordinateAmbiguous;
        lock (runtime.StateLock)
        {
            previousMotion = runtime.Motion;
            previousConfidence = runtime.Confidence;
            previousTravelCoordinate = runtime.CurrentTravelCoordinate;
            previousTravelCoordinateDirection = runtime.TravelCoordinateDirection;
            previousTravelCoordinateAmbiguous = runtime.TravelCoordinateAmbiguous;
        }
        var previousMovementWasActive = IsMoving(previousMotion);
        CancelOperation(runtime);
        var now = _timeProvider.GetUtcNow();
        long generation;
        lock (runtime.StateLock)
        {
            generation = ++runtime.Generation;
            runtime.StartPosition = startingPosition;
            runtime.Position = startingPosition;
            runtime.TargetPosition = target;
            runtime.StartTravelCoordinate = startingTravelCoordinate;
            runtime.CurrentTravelCoordinate = startingTravelCoordinate;
            runtime.TravelCoordinateDirection = startingTravelCoordinate == null ? null : direction;
            runtime.TargetTravelCoordinate = targetTravelCoordinate;
            runtime.TravelCoordinateAmbiguous = startingPosition != null && startingTravelCoordinate == null;
            runtime.StartTimestamp = _timeProvider.GetTimestamp();
            runtime.EstimatedStartDelay = startDelay;
            runtime.CompletionObservationDuration = duration;
            runtime.TerminationPolicy = terminationPolicy;
            runtime.MovementCommandTransmissionSucceeded = false;
            runtime.CalibrationInProgress = endstopCalibration;
            runtime.Motion = direction;
            runtime.Confidence = startingPosition == null ? CoverPositionConfidence.Unknown
                : startingTravelCoordinate == null ? CoverPositionConfidence.Uncertain : CoverPositionConfidence.Estimated;
            runtime.LastUpdated = now;
            runtime.Diagnostic = endstopCalibration
                ? $"Endstop calibration to the {(target == 100 ? "open" : "closed")} endstop is in progress; position remains an estimate."
                : startingPosition != null && startingTravelCoordinate == null
                    ? "Movement command is queued, but the calibrated curve maps this position to multiple travel coordinates; intermediate estimates remain unavailable until endpoint referencing."
                    : "Movement command is queued; position timing begins after successful transmission.";
            runtime.LastExternalCommand = null;
        }

        try
        {
            await PersistAsync(runtime, cancellationToken, allowReplaceCorrupt: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await HandleUnpersistedMovementAsync(runtime, motorKind, startingPosition,
                previousMotion, previousConfidence, previousTravelCoordinate,
                previousTravelCoordinateDirection, previousTravelCoordinateAmbiguous, previousMovementWasActive);
            throw;
        }
        catch (Exception exception)
        {
            await HandleUnpersistedMovementAsync(runtime, motorKind, startingPosition,
                previousMotion, previousConfidence, previousTravelCoordinate,
                previousTravelCoordinateDirection, previousTravelCoordinateAmbiguous, previousMovementWasActive);
            _logger.LogError(exception, "Refusing to move timed cover {DeviceId} because its in-progress state could not be persisted.", runtime.Settings.DeviceId);
            return false;
        }

        // The request token controls only a queued/transmitting command. Once transmitted,
        // movement tracking must outlive a disconnected HTTP caller or MQTT handler.
        var operationCancellation = new CancellationTokenSource();
        var transmissionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, operationCancellation.Token);
        Task<ActuatorCommandTransmissionResult> transmissionTask;
        try
        {
            transmissionTask = _session.SendMovementCommandAsync(runtime.Settings.DeviceId, motorKind,
                direction == CoverMotionState.Opening ? "Up" : "Down",
                new ActuatorCommandOptions(runtime.Settings.DeviceId, "Movement", generation,
                    ActuatorCommandPriority.Movement, MaximumQueueAge: TimeSpan.FromSeconds(30)),
                transmissionCancellation.Token);
        }
        catch (Exception exception)
        {
            transmissionCancellation.Dispose();
            operationCancellation.Dispose();
            _logger.LogWarning(exception, "Timed cover {DeviceId} movement could not be queued.", runtime.Settings.DeviceId);
            await MarkUncertainLockedAsync(runtime, "Movement command could not be queued; the physical outcome is unknown.");
            return false;
        }

        Task<ActuatorCommandTransmissionResult>? pendingTransmission = transmissionTask;
        if (transmissionTask.IsCompletedSuccessfully)
        {
            var result = transmissionTask.Result;
            if (!result.Succeeded)
            {
                transmissionCancellation.Dispose();
                operationCancellation.Dispose();
                await MarkUncertainLockedAsync(runtime,
                    result.Error ?? "Movement command transmission failed or was ambiguous; the physical outcome is unknown.");
                return false;
            }
            transmissionCancellation.Dispose();
            lock (runtime.StateLock)
            {
                runtime.StartTimestamp = result.Transmission.WriteCompletionTimestamp ?? _timeProvider.GetTimestamp();
                runtime.MovementCommandTransmissionSucceeded = true;
                runtime.LastCommandQueueWaitMilliseconds = result.QueueWait.TotalMilliseconds;
                runtime.LastClientWriteWaitMilliseconds = result.ClientWriteWait.TotalMilliseconds;
                runtime.LastCommandTransmissionMilliseconds = result.TransmissionDuration.TotalMilliseconds;
                runtime.LastUpdated = _timeProvider.GetUtcNow();
                runtime.Diagnostic = endstopCalibration
                    ? $"Endstop calibration to the {(target == 100 ? "open" : "closed")} endpoint is transmitting; position remains an estimate."
                    : null;
                runtime.ExpectedCommandEchoes[direction == CoverMotionState.Opening ? "Up" : "Down"] =
                    AddTimestampDuration(runtime.StartTimestamp, TimeSpan.FromSeconds(30));
            }
            pendingTransmission = null;
        }

        lock (runtime.StateLock)
        {
            if (runtime.Generation == generation && IsMoving(runtime.Motion))
            {
                runtime.OperationCancellation = operationCancellation;
                runtime.OperationTasks.RemoveAll(x => x.IsCompleted);
                runtime.OperationTask = RunMovementAsync(runtime, motorKind, generation,
                    operationCancellation, pendingTransmission,
                    pendingTransmission == null ? null : transmissionCancellation);
                runtime.OperationTasks.Add(runtime.OperationTask);
            }
            else
            {
                operationCancellation.Cancel();
                operationCancellation.Dispose();
                transmissionCancellation.Dispose();
            }
        }
        RaiseStateChanged(runtime);
        return true;
    }

    private async Task HandleUnpersistedMovementAsync(
        Runtime runtime,
        string motorKind,
        double? startingPosition,
        CoverMotionState previousMotion,
        CoverPositionConfidence previousConfidence,
        double? previousTravelCoordinate,
        CoverMotionState? previousTravelCoordinateDirection,
        bool previousTravelCoordinateAmbiguous,
        bool previousMovementWasActive)
    {
        if (previousMovementWasActive)
        {
            var stopped = false;
            if (_session.Ready)
            {
                try { stopped = await SendBoundedAsync(runtime.Settings.DeviceId, motorKind, "Stop", CancellationToken.None); }
                catch (Exception exception) { _logger.LogWarning(exception, "Best-effort Stop failed after a timed cover state persistence error for device {DeviceId}.", runtime.Settings.DeviceId); }
            }
            lock (runtime.StateLock)
            {
                runtime.Position = startingPosition;
                runtime.StartPosition = null;
                runtime.TargetPosition = null;
                runtime.StartTravelCoordinate = null;
                runtime.TargetTravelCoordinate = null;
                runtime.Motion = CoverMotionState.Uncertain;
                runtime.Confidence = CoverPositionConfidence.Uncertain;
                runtime.CalibrationInProgress = false;
                runtime.MovementCommandTransmissionSucceeded = false;
                runtime.ExpectedCommandEchoes["Stop"] = AddTimestampDuration(
                    _timeProvider.GetTimestamp(), TimeSpan.FromSeconds(30));
                runtime.Diagnostic = stopped
                    ? "A new movement could not be persisted; the previous movement was stopped best-effort and its final position is uncertain."
                    : "A new movement could not be persisted while another movement was active; it was cancelled locally, and physical motion may continue.";
                runtime.LastUpdated = _timeProvider.GetUtcNow();
            }
            try { await PersistAsync(runtime, CancellationToken.None, allowReplaceCorrupt: false); }
            catch (Exception exception) { _logger.LogError(exception, "Unable to persist uncertain timed cover {DeviceId} state after a failed movement update.", runtime.Settings.DeviceId); }
            RaiseStateChanged(runtime);
            return;
        }

        lock (runtime.StateLock)
        {
            runtime.Generation++;
            runtime.Position = startingPosition;
            runtime.StartPosition = null;
            runtime.TargetPosition = null;
            runtime.StartTravelCoordinate = null;
            runtime.TargetTravelCoordinate = null;
            runtime.CurrentTravelCoordinate = previousTravelCoordinate;
            runtime.TravelCoordinateDirection = previousTravelCoordinateDirection;
            runtime.TravelCoordinateAmbiguous = previousTravelCoordinateAmbiguous;
            runtime.Motion = previousMotion;
            runtime.Confidence = previousConfidence;
            runtime.CalibrationInProgress = false;
            runtime.MovementCommandTransmissionSucceeded = false;
            runtime.Diagnostic = "Position persistence failed before the movement command was sent.";
            runtime.LastUpdated = _timeProvider.GetUtcNow();
        }
        RaiseStateChanged(runtime);
    }

    private async Task RunMovementAsync(
        Runtime runtime,
        string motorKind,
        long generation,
        CancellationTokenSource operationCancellation,
        Task<ActuatorCommandTransmissionResult>? initialTransmission = null,
        CancellationTokenSource? transmissionCancellation = null)
    {
        var cancellationToken = operationCancellation.Token;
        try
        {
            if (initialTransmission != null)
            {
                ActuatorCommandTransmissionResult result;
                try { result = await initialTransmission; }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await MarkUncertainForGenerationAsync(runtime, generation,
                        "Movement transmission was cancelled with an ambiguous physical outcome.");
                    return;
                }
                finally { transmissionCancellation?.Dispose(); }
                if (!result.Succeeded)
                {
                    var diagnostic = result.Outcome switch
                    {
                        ActuatorCommandOutcome.QueueFull => "Movement command queue is full; the movement was not transmitted.",
                        ActuatorCommandOutcome.Expired => "Movement command expired in the queue before transmission.",
                        ActuatorCommandOutcome.SessionInvalidated => "SmartFriends disconnected before the queued movement was transmitted.",
                        ActuatorCommandOutcome.Cancelled => "Movement command was cancelled before transmission.",
                        _ => "Movement command transmission failed or was ambiguous; the physical outcome is unknown."
                    };
                    await MarkUncertainForGenerationAsync(runtime, generation, diagnostic);
                    return;
                }

                var accepted = false;
                await runtime.Gate.WaitAsync(cancellationToken);
                try
                {
                    lock (runtime.StateLock)
                    {
                        if (runtime.Generation == generation && IsMoving(runtime.Motion))
                        {
                            runtime.StartTimestamp = result.Transmission.WriteCompletionTimestamp ?? _timeProvider.GetTimestamp();
                            runtime.MovementCommandTransmissionSucceeded = true;
                            runtime.LastCommandQueueWaitMilliseconds = result.QueueWait.TotalMilliseconds;
                            runtime.LastClientWriteWaitMilliseconds = result.ClientWriteWait.TotalMilliseconds;
                            runtime.LastCommandTransmissionMilliseconds = result.TransmissionDuration.TotalMilliseconds;
                            runtime.LastUpdated = _timeProvider.GetUtcNow();
                            runtime.Diagnostic = runtime.CalibrationInProgress
                                ? $"Endstop calibration to the {(runtime.TargetPosition == 100 ? "open" : "closed")} endpoint is transmitting; position remains an estimate."
                                : null;
                            runtime.ExpectedCommandEchoes[runtime.Motion == CoverMotionState.Opening ? "Up" : "Down"] =
                                AddTimestampDuration(runtime.StartTimestamp, TimeSpan.FromSeconds(30));
                            accepted = true;
                        }
                    }
                }
                finally { runtime.Gate.Release(); }
                if (!accepted) return;
                RaiseStateChanged(runtime);
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                TimeSpan delay;
                var complete = false;
                MovementTerminationPolicy terminationPolicy;
                lock (runtime.StateLock)
                {
                    if (runtime.Generation != generation || !IsMoving(runtime.Motion)) return;
                    var elapsed = Math.Max(0, _timeProvider.GetElapsedTime(runtime.StartTimestamp).TotalSeconds);
                    complete = elapsed >= runtime.CompletionObservationDuration.TotalSeconds;
                    terminationPolicy = runtime.TerminationPolicy;
                    if (!complete)
                    {
                        var remaining = runtime.CompletionObservationDuration - TimeSpan.FromSeconds(elapsed);
                        delay = TimeSpan.FromMilliseconds(Math.Max(1, Math.Min(runtime.Settings.UpdateIntervalMilliseconds, remaining.TotalMilliseconds)));
                        runtime.Position = EstimateCurrentPositionLocked(runtime);
                        runtime.LastUpdated = _timeProvider.GetUtcNow();
                    }
                    else
                    {
                        delay = TimeSpan.Zero;
                    }
                }

                RaiseStateChanged(runtime);
                if (complete)
                {
                    if (!_session.Ready)
                    {
                        await MarkUncertainForGenerationAsync(runtime, generation,
                            terminationPolicy == MovementTerminationPolicy.HardwareEndstopObservation
                                ? "SmartFriends disconnected during hardware-endstop observation; endpoint completion was not confirmed."
                                : "SmartFriends disconnected during timed movement; endpoint Stop could not be confirmed.");
                        return;
                    }
                    if (await CompleteMovementAsync(runtime, motorKind, generation, cancellationToken)) return;
                    continue;
                }

                await Task.Delay(delay, _timeProvider, cancellationToken);
                if (!_session.Ready)
                {
                    await MarkUncertainForGenerationAsync(runtime, generation,
                        terminationPolicy == MovementTerminationPolicy.HardwareEndstopObservation
                            ? "SmartFriends disconnected during hardware-endstop observation; endpoint completion was not confirmed."
                            : "SmartFriends disconnected during timed movement; a Stop command could not be guaranteed.");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            bool stillCurrent;
            lock (runtime.StateLock) stillCurrent = runtime.Generation == generation && IsMoving(runtime.Motion);
            if (stillCurrent)
                await MarkUncertainForGenerationAsync(runtime, generation,
                    "Movement tracking was cancelled; the final physical position is uncertain.");
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Timed cover {DeviceId} scheduler failed; position is uncertain.", runtime.Settings.DeviceId);
            await MarkUncertainForGenerationAsync(runtime, generation, "The movement scheduler failed unexpectedly.");
        }
        finally
        {
            lock (runtime.StateLock)
            {
                if (runtime.Generation == generation && ReferenceEquals(runtime.OperationCancellation, operationCancellation))
                {
                    runtime.OperationCancellation = null;
                    runtime.OperationTask = null;
                }
            }
            operationCancellation.Dispose();
        }
    }

    private async Task<bool> CompleteMovementAsync(Runtime runtime, string motorKind, long generation, CancellationToken cancellationToken)
    {
        Task<ActuatorCommandTransmissionResult>? stopTask = null;
        var target = 0d;
        using var stopTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(5), _timeProvider);
        using var stopCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopTimeout.Token);
        await runtime.Gate.WaitAsync(cancellationToken);
        try
        {
            MovementTerminationPolicy terminationPolicy;
            long requestedStopDeadline;
            lock (runtime.StateLock)
            {
                if (runtime.Generation != generation || !IsMoving(runtime.Motion)) return true;
                var elapsed = Math.Max(0, _timeProvider.GetElapsedTime(runtime.StartTimestamp).TotalSeconds);
                if (elapsed < runtime.CompletionObservationDuration.TotalSeconds) return false;
                target = runtime.TargetPosition ?? double.NaN;
                terminationPolicy = runtime.TerminationPolicy;
                requestedStopDeadline = AddTimestampDuration(runtime.StartTimestamp, runtime.CompletionObservationDuration);
            }

            if (!double.IsFinite(target))
            {
                await MarkUncertainLockedAsync(runtime, "Movement completed without a persisted target; position is uncertain.");
                return true;
            }

            if (terminationPolicy == MovementTerminationPolicy.HardwareEndstopObservation)
            {
                if (target is not (0 or 100))
                {
                    await MarkUncertainLockedAsync(runtime, "Hardware-endstop observation was configured for a non-endpoint target; position is uncertain.");
                    return true;
                }

                return await CompleteHardwareEndstopObservationAsync(runtime, motorKind, generation, target);
            }

            lock (runtime.StateLock)
            {
                if (runtime.Generation != generation || !IsMoving(runtime.Motion)) return true;
                runtime.Position = EstimateCurrentPositionLocked(runtime);
                runtime.LastUpdated = _timeProvider.GetUtcNow();
            }
            try
            {
                await PersistAsync(runtime, CancellationToken.None, allowReplaceCorrupt: true);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Unable to persist timed cover {DeviceId} before scheduled Stop; sending Stop for safety.", runtime.Settings.DeviceId);
            }

            stopTask = _session.SendMovementCommandAsync(runtime.Settings.DeviceId, motorKind, "Stop",
                new ActuatorCommandOptions(runtime.Settings.DeviceId, "ScheduledStop", generation,
                    ActuatorCommandPriority.DeadlineStop,
                    RequestedDispatchDeadlineTimestamp: requestedStopDeadline),
                stopCancellation.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Timed cover {DeviceId} could not queue its scheduled Stop.", runtime.Settings.DeviceId);
            MarkUncertainForGenerationLocked(runtime, generation, "Scheduled Stop could not be queued; the final position and physical movement are uncertain.");
            return true;
        }
        finally
        {
            runtime.Gate.Release();
        }

        if (stopTask == null) return true;
        ActuatorCommandTransmissionResult transmissionResult;
        try { transmissionResult = await stopTask.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Superseded while the scheduled Stop was queued; its cancellation token prevents later dispatch.
            return true;
        }

        await runtime.Gate.WaitAsync(CancellationToken.None);
        try { return await CompleteScheduledStopAsync(runtime, generation, target, transmissionResult); }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Timed cover {DeviceId} scheduled Stop completion failed; position is uncertain.", runtime.Settings.DeviceId);
            MarkUncertainForGenerationLocked(runtime, generation, "Scheduled Stop completion could not be confirmed.");
            return true;
        }
        finally { runtime.Gate.Release(); }
    }

    private async Task<bool> CompleteHardwareEndstopObservationAsync(Runtime runtime, string motorKind, long generation, double target)
    {
        bool calibrationCompleted;
        lock (runtime.StateLock)
        {
            if (runtime.Generation != generation || !IsMoving(runtime.Motion)) return true;
            calibrationCompleted = runtime.CalibrationInProgress;
            runtime.Position = target;
            runtime.TargetPosition = null;
            runtime.StartPosition = null;
            runtime.CurrentTravelCoordinate = 1;
            runtime.TravelCoordinateDirection = runtime.Motion;
            runtime.StartTravelCoordinate = null;
            runtime.TargetTravelCoordinate = null;
            runtime.TravelCoordinateAmbiguous = false;
            runtime.Motion = target == 100 ? CoverMotionState.Open : CoverMotionState.Closed;
            runtime.Confidence = CoverPositionConfidence.Estimated;
            if (calibrationCompleted) runtime.LastEndstopCalibration = _timeProvider.GetUtcNow();
            runtime.CalibrationInProgress = false;
            runtime.MovementCommandTransmissionSucceeded = false;
            runtime.Diagnostic = null;
            runtime.LastUpdated = _timeProvider.GetUtcNow();
        }

        try
        {
            await PersistAsync(runtime, CancellationToken.None, allowReplaceCorrupt: true);
        }
        catch (Exception exception)
        {
            lock (runtime.StateLock)
            {
                if (runtime.Generation == generation)
                {
                    runtime.TargetPosition = null;
                    runtime.StartPosition = null;
                    runtime.Motion = CoverMotionState.Uncertain;
                    runtime.Confidence = CoverPositionConfidence.Uncertain;
                    runtime.CalibrationInProgress = false;
                    runtime.MovementCommandTransmissionSucceeded = false;
                    runtime.OperationCancellation = null;
                    runtime.OperationTask = null;
                    runtime.ExpectedCommandEchoes["Stop"] = AddTimestampDuration(
                        _timeProvider.GetTimestamp(), TimeSpan.FromSeconds(30));
                    runtime.Diagnostic = "Position state could not be saved after hardware-endstop observation; the endpoint estimate is uncertain.";
                    runtime.LastUpdated = _timeProvider.GetUtcNow();
                }
            }
            _logger.LogError(exception, "Unable to persist completed hardware-endstop observation for timed cover {DeviceId}.", runtime.Settings.DeviceId);

            var stopped = false;
            if (_session.Ready)
            {
                try { stopped = await SendBoundedAsync(runtime.Settings.DeviceId, motorKind, "Stop", CancellationToken.None); }
                catch (Exception stopException)
                {
                    _logger.LogWarning(stopException, "Best-effort Stop failed after hardware-endstop completion persistence failed for device {DeviceId}.", runtime.Settings.DeviceId);
                }
            }
            lock (runtime.StateLock)
            {
                runtime.Diagnostic = stopped
                    ? "Position state could not be saved after hardware-endstop observation; a best-effort Stop was transmitted and the endpoint estimate is uncertain."
                    : "Position state could not be saved after hardware-endstop observation; final position and physical movement are uncertain.";
                runtime.LastUpdated = _timeProvider.GetUtcNow();
            }
            try { await PersistAsync(runtime, CancellationToken.None, allowReplaceCorrupt: true); }
            catch (Exception uncertaintyException)
            {
                _logger.LogError(uncertaintyException, "Unable to persist uncertain timed cover {DeviceId} state after endpoint completion failed to save.", runtime.Settings.DeviceId);
            }
        }

        RaiseStateChanged(runtime);
        return true;
    }

    private async Task<bool> CompleteScheduledStopAsync(
        Runtime runtime,
        long generation,
        double target,
        ActuatorCommandTransmissionResult result)
    {
        bool calibrationCompleted;
        double? achievedPosition = null;
        double? achievedTravelCoordinate = null;
        lock (runtime.StateLock)
        {
            if (runtime.Generation != generation || !IsMoving(runtime.Motion)) return true;
            calibrationCompleted = runtime.CalibrationInProgress && result.Succeeded;
            if (result.Succeeded)
            {
                var stopReference = result.Transmission.WriteCompletionTimestamp ?? _timeProvider.GetTimestamp();
                var estimatedPhysicalStop = AddTimestampDuration(stopReference,
                    TimeSpan.FromMilliseconds(runtime.Settings.StopDelayMilliseconds));
                var fullTravel = runtime.Motion == CoverMotionState.Opening
                    ? runtime.Settings.OpenDurationSeconds
                    : runtime.Settings.CloseDurationSeconds;
                achievedTravelCoordinate = EstimateTravelCoordinateAtLocked(runtime, estimatedPhysicalStop);
                achievedPosition = achievedTravelCoordinate == null
                    ? null
                    : runtime.PositionModel.GetPosition(runtime.Motion, achievedTravelCoordinate.Value);
                if (achievedPosition == null && runtime.StartTravelCoordinate == null && (target is 0 or 100)
                    && _timeProvider.GetElapsedTime(runtime.StartTimestamp, estimatedPhysicalStop).TotalSeconds
                        >= fullTravel + runtime.EstimatedStartDelay.TotalSeconds)
                {
                    achievedPosition = target;
                    achievedTravelCoordinate = 1;
                }
            }
            runtime.Position = achievedPosition ?? EstimateCurrentPositionLocked(runtime);
            if (achievedTravelCoordinate != null)
            {
                runtime.CurrentTravelCoordinate = achievedTravelCoordinate;
                runtime.TravelCoordinateDirection = runtime.Motion;
                runtime.TravelCoordinateAmbiguous = false;
            }
            runtime.TargetPosition = null;
            runtime.StartPosition = null;
            runtime.StartTravelCoordinate = null;
            runtime.TargetTravelCoordinate = null;
            runtime.Motion = !result.Succeeded || achievedPosition == null
                ? CoverMotionState.Uncertain
                : achievedPosition <= 0.0001 ? CoverMotionState.Closed
                : achievedPosition >= 99.9999 ? CoverMotionState.Open
                : CoverMotionState.Stopped;
            runtime.Confidence = runtime.Motion == CoverMotionState.Uncertain
                ? CoverPositionConfidence.Uncertain
                : CoverPositionConfidence.Estimated;
            if (calibrationCompleted) runtime.LastEndstopCalibration = _timeProvider.GetUtcNow();
            runtime.CalibrationInProgress = false;
            runtime.MovementCommandTransmissionSucceeded = false;
            runtime.TerminationPolicy = MovementTerminationPolicy.ScheduledStop;
            runtime.LastStopDeadlineLatenessMilliseconds = result.DeadlineLateness?.TotalMilliseconds;
            runtime.LastCommandQueueWaitMilliseconds = result.QueueWait.TotalMilliseconds;
            runtime.LastClientWriteWaitMilliseconds = result.ClientWriteWait.TotalMilliseconds;
            runtime.LastCommandTransmissionMilliseconds = result.TransmissionDuration.TotalMilliseconds;
            runtime.ExpectedCommandEchoes["Stop"] = AddTimestampDuration(
                result.Transmission.WriteCompletionTimestamp ?? _timeProvider.GetTimestamp(), TimeSpan.FromSeconds(30));
            runtime.Diagnostic = !result.Succeeded
                ? $"Scheduled Stop outcome is {result.Outcome}; physical movement may have continued."
                : achievedPosition == null
                    ? "Scheduled Stop was transmitted, but the resulting position could not be estimated."
                    : result.DeadlineLateness is { } lateness && lateness > TimeSpan.Zero
                        ? $"Scheduled Stop was {lateness.TotalMilliseconds:F0} ms late; position uses the configured latency estimate."
                        : null;
            runtime.LastUpdated = _timeProvider.GetUtcNow();
        }

        try
        {
            await PersistAsync(runtime, CancellationToken.None, allowReplaceCorrupt: true);
        }
        catch (Exception exception)
        {
            lock (runtime.StateLock)
            {
                runtime.Motion = CoverMotionState.Uncertain;
                runtime.Confidence = CoverPositionConfidence.Uncertain;
                runtime.CalibrationInProgress = false;
                runtime.MovementCommandTransmissionSucceeded = false;
                runtime.Diagnostic = "Position state could not be saved after scheduled Stop.";
            }
            _logger.LogError(exception, "Unable to persist completed timed cover movement for device {DeviceId}.", runtime.Settings.DeviceId);
        }

        RaiseStateChanged(runtime);
        return true;
    }

    private async Task<bool> StopAsync(Runtime runtime, CancellationToken cancellationToken, bool shutdown)
    {
        if (!TryGetMotorKind(runtime, out _)) return false;
        await runtime.Gate.WaitAsync(cancellationToken);
        try { return await StopLockedAsync(runtime, cancellationToken, shutdown); }
        finally { runtime.Gate.Release(); }
    }

    private async Task<bool> StopLockedAsync(Runtime runtime, CancellationToken cancellationToken, bool shutdown)
    {
        var wasMoving = false;
        var currentMotion = CoverMotionState.Unknown;
        long movementGeneration;
        string? motorKind;
        lock (runtime.StateLock)
        {
            wasMoving = IsMoving(runtime.Motion);
            currentMotion = runtime.Motion;
            motorKind = runtime.MotorKind;
            movementGeneration = runtime.Generation;
        }

        if (!wasMoving)
        {
            var forceHardwareStop = runtime.Settings.EndpointStrategy == CoverEndpointStrategy.HardwareEndstop && !shutdown;
            if (!forceHardwareStop && currentMotion is (CoverMotionState.Stopped or CoverMotionState.Open or CoverMotionState.Closed))
                return !shutdown;
            if (motorKind == null || !_session.Ready) return false;

            lock (runtime.StateLock)
                runtime.ExpectedCommandEchoes["Stop"] = AddTimestampDuration(_timeProvider.GetTimestamp(), TimeSpan.FromSeconds(30));
            var stopped = await SendBoundedAsync(runtime.Settings.DeviceId, motorKind, "Stop", cancellationToken,
                movementGeneration);
            lock (runtime.StateLock)
            {
                runtime.Motion = CoverMotionState.Uncertain;
                runtime.Confidence = CoverPositionConfidence.Uncertain;
                runtime.CalibrationInProgress = false;
                runtime.MovementCommandTransmissionSucceeded = false;
                runtime.TargetPosition = null;
                runtime.StartPosition = null;
                runtime.StartTravelCoordinate = null;
                runtime.TargetTravelCoordinate = null;
                runtime.Diagnostic = stopped
                    ? shutdown
                        ? "Shutdown sent a best-effort Stop, but the protocol does not confirm physical movement ended. The position remains uncertain."
                        : "Stop was transmitted, but the protocol does not confirm that physical movement ended. Correct or recalibrate the position after checking the cover."
                    : "Stop could not be confirmed; physical movement may continue.";
                runtime.LastUpdated = _timeProvider.GetUtcNow();
            }
            try { await PersistAsync(runtime, CancellationToken.None, allowReplaceCorrupt: true); }
            catch (Exception exception) { _logger.LogError(exception, "Unable to persist timed cover {DeviceId} after Stop.", runtime.Settings.DeviceId); }
            RaiseStateChanged(runtime);
            return stopped;
        }

        var position = GetCurrentPosition(runtime);
        CancelOperation(runtime);
        lock (runtime.StateLock)
        {
            runtime.Generation++;
            movementGeneration = runtime.Generation;
            runtime.Position = position;
            runtime.StartPosition = null;
            runtime.TargetPosition = null;
            runtime.StartTravelCoordinate = null;
            runtime.TargetTravelCoordinate = null;
            runtime.CalibrationInProgress = false;
            runtime.MovementCommandTransmissionSucceeded = false;
            runtime.TerminationPolicy = MovementTerminationPolicy.ScheduledStop;
            runtime.Motion = CoverMotionState.Uncertain;
            runtime.Confidence = CoverPositionConfidence.Uncertain;
            runtime.LastUpdated = _timeProvider.GetUtcNow();
            runtime.Diagnostic = shutdown
                ? "Bridge is shutting down; movement was stopped best-effort and the final physical position is uncertain."
                : "Stop was requested; the SmartFriends protocol does not confirm the physical stop or exact position.";
            if (motorKind != null)
                runtime.ExpectedCommandEchoes["Stop"] = AddTimestampDuration(_timeProvider.GetTimestamp(), TimeSpan.FromSeconds(30));
        }

        try { await PersistAsync(runtime, CancellationToken.None, allowReplaceCorrupt: true); }
        catch (Exception exception) { _logger.LogError(exception, "Unable to persist timed cover {DeviceId} before Stop.", runtime.Settings.DeviceId); }

        var sent = false;
        if (motorKind != null && _session.Ready)
        {
            try
            {
                sent = await SendBoundedAsync(runtime.Settings.DeviceId, motorKind, "Stop", cancellationToken,
                movementGeneration);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "Best-effort Stop failed for timed cover {DeviceId}.", runtime.Settings.DeviceId);
            }
        }

        lock (runtime.StateLock)
        {
            if (shutdown && !sent) runtime.Diagnostic = "Bridge is shutting down and SmartFriends did not confirm Stop transmission; movement outcome is unknown.";
            runtime.LastUpdated = _timeProvider.GetUtcNow();
        }
        QueuePersistence(runtime);
        RaiseStateChanged(runtime);
        return sent;
    }

    private async Task ProcessDeviceUpdatesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var item in _deviceUpdates.Reader.ReadAllAsync(cancellationToken))
            {
                if (item.SessionEpoch != Volatile.Read(ref _sessionEpoch) || !_session.Ready) continue;
                await HandleExternalDeviceUpdateAsync(item.Value, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected during host shutdown.
        }
    }

    private async Task HandleExternalDeviceUpdateAsync(DeviceValue value, CancellationToken cancellationToken)
    {
        var runtime = _runtimes.Values.FirstOrDefault(x => x.MotorDeviceId == value.DeviceId);
        if (runtime == null) return;
        await runtime.Gate.WaitAsync(cancellationToken);
        try
        {
            var rawValue = value.Value.Value;
            var command = rawValue == null ? null : Convert.ToString(rawValue, CultureInfo.InvariantCulture)?.Trim();
            if (rawValue != null && long.TryParse(command, NumberStyles.Integer, CultureInfo.InvariantCulture, out var commandValue))
            {
                lock (runtime.StateLock)
                {
                    if (runtime.MotorCommandNames.TryGetValue(commandValue, out var mappedCommand)) command = mappedCommand;
                }
            }
            if (command == null || !EqualsAny(command, "up", "down", "stop")) return;

            var nowTimestamp = _timeProvider.GetTimestamp();
            var now = _timeProvider.GetUtcNow();
            bool duplicateOrEcho;
            bool stale;
            bool repeatedExternalCommand;
            lock (runtime.StateLock)
            {
                stale = (value.ValueTimestamp > 0 && value.ValueTimestamp < runtime.LastValueTimestamp)
                    || (value.ValueTimestamp == 0 && value.Counter > 0 && value.Counter < runtime.LastCounter);
                if (value.ValueTimestamp > runtime.LastValueTimestamp) runtime.LastValueTimestamp = value.ValueTimestamp;
                if (value.Counter > runtime.LastCounter) runtime.LastCounter = value.Counter;

                var expired = runtime.ExpectedCommandEchoes.Where(x => x.Value < nowTimestamp).Select(x => x.Key).ToArray();
                foreach (var key in expired) runtime.ExpectedCommandEchoes.Remove(key);
                duplicateOrEcho = runtime.ExpectedCommandEchoes.ContainsKey(command);
                if (!duplicateOrEcho)
                {
                    duplicateOrEcho = command.ToLowerInvariant() switch
                    {
                        "up" => runtime.Motion == CoverMotionState.Opening,
                        "down" => runtime.Motion == CoverMotionState.Closing,
                        "stop" => !IsMoving(runtime.Motion),
                        _ => false
                    };
                }
                repeatedExternalCommand = runtime.Motion == CoverMotionState.Uncertain
                    && string.Equals(runtime.LastExternalCommand, command, StringComparison.OrdinalIgnoreCase);
            }

            if (stale || duplicateOrEcho || repeatedExternalCommand) return;

            var position = GetCurrentPosition(runtime);
            CancelOperation(runtime);
            lock (runtime.StateLock)
            {
                runtime.Generation++;
                runtime.Position = position;
                runtime.StartPosition = null;
                runtime.TargetPosition = null;
                runtime.StartTravelCoordinate = null;
                runtime.TargetTravelCoordinate = null;
                runtime.CurrentTravelCoordinate = null;
                runtime.TravelCoordinateDirection = null;
                runtime.TravelCoordinateAmbiguous = true;
                runtime.CalibrationInProgress = false;
                runtime.Motion = CoverMotionState.Uncertain;
                runtime.Confidence = CoverPositionConfidence.Uncertain;
                runtime.MovementCommandTransmissionSucceeded = false;
                runtime.LastExternalCommand = command;
                runtime.LastUpdated = now;
                runtime.Diagnostic = $"SmartFriends reported an external {command} value. The event does not prove motor movement or reveal its start time.";
            }

            QueuePersistence(runtime);
            RaiseStateChanged(runtime);
            _logger.LogWarning("Timed cover {DeviceId} received external SmartFriends state {Command}; estimate marked uncertain.", runtime.Settings.DeviceId, command);
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    private void SessionDeviceUpdated(object? sender, DeviceValue value)
    {
        if (!_session.Ready) return;
        var item = new DeviceUpdateWorkItem(value, Volatile.Read(ref _sessionEpoch));
        if (_deviceUpdates.Writer.TryWrite(item)) return;

        _logger.LogError("Timed cover event queue is full; movement estimates are marked uncertain.");
        foreach (var runtime in _runtimes.Values)
        {
            CancellationTokenSource? operation = null;
            lock (runtime.StateLock)
            {
                if (IsMoving(runtime.Motion)) runtime.Position = EstimateCurrentPositionLocked(runtime);
                runtime.StartPosition = null;
                runtime.TargetPosition = null;
                runtime.CalibrationInProgress = false;
                runtime.Motion = CoverMotionState.Uncertain;
                runtime.Confidence = CoverPositionConfidence.Uncertain;
                runtime.MovementCommandTransmissionSucceeded = false;
                operation = DetachOperationLocked(runtime);
                if (operation == null) runtime.Generation++;
                runtime.Diagnostic = "SmartFriends events could not be processed in order; position is uncertain.";
                runtime.LastUpdated = _timeProvider.GetUtcNow();
            }
            CancelSafely(operation);
            QueuePersistence(runtime);
            RaiseStateChanged(runtime);
        }
    }

    private void SessionReadinessChanged(object? sender, bool ready)
    {
        if (ready)
        {
            ReconcileMotorCommands(_session.GetDeviceMastersSnapshot(), force: true);
            return;
        }

        Interlocked.Increment(ref _sessionEpoch);
        foreach (var runtime in _runtimes.Values)
        {
            var changed = false;
            CancellationTokenSource? operation = null;
            lock (runtime.StateLock)
            {
                if (IsMoving(runtime.Motion))
                {
                    runtime.Position = EstimateCurrentPositionLocked(runtime);
                    runtime.StartPosition = null;
                    runtime.TargetPosition = null;
                    runtime.CalibrationInProgress = false;
                    runtime.Motion = CoverMotionState.Uncertain;
                    runtime.Confidence = CoverPositionConfidence.Uncertain;
                    runtime.MovementCommandTransmissionSucceeded = false;
                    operation = DetachOperationLocked(runtime);
                    if (operation == null) runtime.Generation++;
                    runtime.Diagnostic = runtime.TerminationPolicy == MovementTerminationPolicy.HardwareEndstopObservation
                        ? "SmartFriends disconnected during hardware-endstop observation; movement completion is uncertain."
                        : "SmartFriends disconnected during movement; the bridge cannot guarantee that Stop reached the motor.";
                    runtime.LastUpdated = _timeProvider.GetUtcNow();
                    changed = true;
                }
            }

            if (!changed) continue;
            CancelSafely(operation);
            QueuePersistence(runtime);
            RaiseStateChanged(runtime);
        }
    }

    private void SessionStateChanged(object? sender, SmartFriends.Api.SessionStateChangedEventArgs state)
    {
        if (state.TopologyChanged) ReconcileMotorCommands(_session.GetDeviceMastersSnapshot(), force: true);
    }

    private async Task ProcessPersistenceQueueAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await _persistenceSignal.WaitAsync(cancellationToken);
                (int DeviceId, string Fingerprint)[] pending;
                lock (_pendingPersistenceLock)
                {
                    pending = _pendingPersistence.Select(x => (x.Key, x.Value)).ToArray();
                    _pendingPersistence.Clear();
                }

                foreach (var item in pending)
                {
                    if (!_runtimes.TryGetValue(item.DeviceId, out var runtime)) continue;
                    await _persistenceWriteGate.WaitAsync(cancellationToken);
                    try
                    {
                        PersistedCoverState state;
                        lock (runtime.StateLock)
                        {
                            state = new PersistedCoverState(runtime.Position, runtime.Motion, runtime.Confidence,
                                runtime.TargetPosition, runtime.LastPositionCorrection, runtime.LastEndstopCalibration, runtime.LastUpdated,
                                runtime.CurrentTravelCoordinate, runtime.TravelCoordinateDirection, runtime.TravelCoordinateAmbiguous);
                        }
                        await _stateStore.SaveAsync(item.DeviceId, state, item.Fingerprint, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                    catch (Exception exception)
                    {
                        _logger.LogError(exception, "Unable to persist uncertain position for timed cover {DeviceId}.", item.DeviceId);
                    }
                    finally
                    {
                        _persistenceWriteGate.Release();
                    }
                }

                if (Volatile.Read(ref _stoppingRequested) != 0)
                {
                    lock (_pendingPersistenceLock)
                    {
                        if (_pendingPersistence.Count == 0) return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected only if shutdown exceeds its bounded drain period.
        }
    }

    private void QueuePersistence(Runtime runtime)
    {
        lock (_pendingPersistenceLock)
        {
            _pendingPersistence[runtime.Settings.DeviceId] = runtime.Settings.ConfigurationFingerprint;
            if (_persistenceSignal.CurrentCount == 0)
            {
                try { _persistenceSignal.Release(); }
                catch (SemaphoreFullException) { }
            }
        }
    }

    private void RestoreState(CoverStateLoadResult stored)
    {
        foreach (var runtime in _runtimes.Values)
        {
            if (stored.InvalidDeviceIds.Contains(runtime.Settings.DeviceId))
            {
                runtime.Diagnostic = "Persisted position data is invalid; correct the position or recalibrate at an endstop.";
                continue;
            }

            if (!stored.Devices.TryGetValue(runtime.Settings.DeviceId, out var state)) continue;
            var configurationChanged = !stored.ConfigurationFingerprints.TryGetValue(runtime.Settings.DeviceId, out var fingerprint)
                || !string.Equals(fingerprint, runtime.Settings.ConfigurationFingerprint, StringComparison.Ordinal);
            lock (runtime.StateLock)
            {
                runtime.LastEndstopCalibration = state.LastEndstopCalibration;
                runtime.Position = state.Position;
                runtime.CurrentTravelCoordinate = state.TravelCoordinate;
                runtime.TravelCoordinateDirection = state.TravelCoordinateDirection;
                runtime.TravelCoordinateAmbiguous = state.TravelCoordinateAmbiguous;
                runtime.LastPositionCorrection = state.LastPositionCorrection;
                runtime.LastUpdated = state.LastUpdated;
                runtime.TargetPosition = null;

                if (configurationChanged || IsMoving(state.Motion) || state.Motion == CoverMotionState.Uncertain
                    || state.Confidence == CoverPositionConfidence.Uncertain)
                {
                    runtime.CalibrationInProgress = false;
                    runtime.CurrentTravelCoordinate = null;
                    runtime.TravelCoordinateDirection = null;
                    runtime.StartTravelCoordinate = null;
                    runtime.TargetTravelCoordinate = null;
                    runtime.TravelCoordinateAmbiguous = true;
                    runtime.Motion = CoverMotionState.Uncertain;
                    runtime.Confidence = CoverPositionConfidence.Uncertain;
                    if (configurationChanged) runtime.LastEndstopCalibration = null;
                    runtime.Diagnostic = configurationChanged
                        ? "Timed cover mode, endpoint strategy, or travel calibration changed; correct the position or recalibrate at an endstop."
                        : "The bridge stopped during movement; the prior position is only a starting estimate.";
                }
                else if (state.Position == null || state.Confidence == CoverPositionConfidence.Unknown)
                {
                    runtime.Motion = CoverMotionState.Unknown;
                    runtime.Confidence = CoverPositionConfidence.Unknown;
                }
                else
                {
                    runtime.Motion = state.Position == 0 ? CoverMotionState.Closed
                        : state.Position == 100 ? CoverMotionState.Open : CoverMotionState.Stopped;
                    runtime.Confidence = state.Confidence;
                }
            }
        }
    }

    private void ReconcileMotorCommands(IReadOnlyList<DeviceMaster> deviceMasters, bool force = false)
    {
        foreach (var runtime in _runtimes.Values)
        {
            var master = deviceMasters.FirstOrDefault(x => x.Id == runtime.Settings.DeviceId);
            KeyValuePair<string, DeviceTypeProxy>? motor = null;
            if (master != null)
            {
                foreach (var item in master.Devices)
                {
                    if (!HasRequiredCommands(item.Value.Commands)) continue;
                    motor = item;
                    break;
                }
            }

            CancellationTokenSource? operation = null;
            var changed = false;
            lock (runtime.StateLock)
            {
                if (motor?.Value == null)
                {
                    if (force || runtime.MotorKind != null)
                    {
                        runtime.MotorKind = null;
                        runtime.MotorDeviceId = 0;
                        runtime.MotorCommandNames = new Dictionary<long, string>();
                        runtime.Diagnostic = master == null
                            ? $"Timed cover device {runtime.Settings.DeviceId} is not present in the authoritative SmartFriends device list."
                            : $"Device {runtime.Settings.DeviceId} must expose Up, Down, and Stop commands for timed tracking.";
                        _logger.LogError("{CoverConfigurationError}", runtime.Diagnostic);
                        if (IsMoving(runtime.Motion))
                        {
                            runtime.Position = EstimateCurrentPositionLocked(runtime);
                            runtime.StartPosition = null;
                            runtime.TargetPosition = null;
                            runtime.CalibrationInProgress = false;
                            runtime.Motion = CoverMotionState.Uncertain;
                            runtime.Confidence = CoverPositionConfidence.Uncertain;
                            runtime.MovementCommandTransmissionSucceeded = false;
                            runtime.LastUpdated = _timeProvider.GetUtcNow();
                            operation = DetachOperationLocked(runtime);
                            runtime.Diagnostic = "SmartFriends no longer exposes the required motor commands; movement is uncertain.";
                            changed = true;
                        }
                    }
                }
                else
                {
                    var newMotorKind = motor.Value.Key;
                    var newMotorDeviceId = motor.Value.Value.Id;
                    var motorChanged = runtime.MotorKind != newMotorKind || runtime.MotorDeviceId != newMotorDeviceId;
                    if (motorChanged && IsMoving(runtime.Motion))
                    {
                        runtime.Position = EstimateCurrentPositionLocked(runtime);
                        runtime.StartPosition = null;
                        runtime.TargetPosition = null;
                        runtime.CalibrationInProgress = false;
                        runtime.Motion = CoverMotionState.Uncertain;
                        runtime.Confidence = CoverPositionConfidence.Uncertain;
                        runtime.MovementCommandTransmissionSucceeded = false;
                        runtime.LastUpdated = _timeProvider.GetUtcNow();
                        runtime.Diagnostic = "SmartFriends motor capabilities changed during movement; the physical outcome is uncertain.";
                        operation = DetachOperationLocked(runtime);
                        changed = true;
                    }
                    runtime.MotorKind = newMotorKind;
                    runtime.MotorDeviceId = newMotorDeviceId;
                    runtime.MotorCommandNames = motor.Value.Value.Commands!
                        .GroupBy(x => x.Value)
                        .ToDictionary(x => x.Key, x => x.First().Key);
                    if (runtime.Diagnostic?.StartsWith("Device ", StringComparison.Ordinal) == true
                        || runtime.Diagnostic?.StartsWith("Timed cover device ", StringComparison.Ordinal) == true
                        || runtime.Diagnostic == "SmartFriends device capabilities have not been checked yet.")
                        runtime.Diagnostic = null;
                }
            }
            CancelSafely(operation);
            if (changed)
            {
                QueuePersistence(runtime);
                RaiseStateChanged(runtime);
            }
        }
    }

    private static bool HasRequiredCommands(Dictionary<string, long>? commands) =>
        commands?.ContainsKey("Up") == true && commands.ContainsKey("Down") && commands.ContainsKey("Stop");

    private bool TryGetMotorKind(Runtime runtime, out string motorKind)
    {
        lock (runtime.StateLock)
        {
            motorKind = runtime.MotorKind ?? string.Empty;
            return motorKind.Length != 0;
        }
    }

    private async Task<bool> SendBoundedAsync(
        int deviceId,
        string motorKind,
        string command,
        CancellationToken cancellationToken,
        long movementGeneration = 0)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var isStop = string.Equals(command, "Stop", StringComparison.OrdinalIgnoreCase);
            var options = new ActuatorCommandOptions(deviceId,
                isStop ? "ManualStop" : "Movement",
                MovementGeneration: movementGeneration,
                Priority: isStop ? ActuatorCommandPriority.SafetyStop : ActuatorCommandPriority.Movement,
                MaximumQueueAge: TimeSpan.FromSeconds(30));
            return (await _session.SendMovementCommandAsync(deviceId, motorKind, command,
                options, timeout.Token)).Succeeded;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Timed out transmitting {Command} to timed cover {DeviceId}.", command, deviceId);
            return false;
        }
    }

    private async Task MarkUncertainLockedAsync(Runtime runtime, string diagnostic)
    {
        lock (runtime.StateLock)
        {
            runtime.Position = EstimateCurrentPositionLocked(runtime) ?? runtime.Position;
            runtime.StartPosition = null;
            runtime.TargetPosition = null;
            runtime.StartTravelCoordinate = null;
            runtime.TargetTravelCoordinate = null;
            runtime.CalibrationInProgress = false;
            runtime.MovementCommandTransmissionSucceeded = false;
            runtime.Motion = CoverMotionState.Uncertain;
            runtime.Confidence = CoverPositionConfidence.Uncertain;
            runtime.Generation++;
            runtime.Diagnostic = diagnostic;
            runtime.LastUpdated = _timeProvider.GetUtcNow();
        }
        try { await PersistAsync(runtime, CancellationToken.None, allowReplaceCorrupt: true); }
        catch (Exception exception) { _logger.LogError(exception, "Unable to persist uncertain timed cover {DeviceId} state.", runtime.Settings.DeviceId); }
        RaiseStateChanged(runtime);
    }

    private async Task MarkUncertainForGenerationAsync(Runtime runtime, long generation, string diagnostic)
    {
        await runtime.Gate.WaitAsync();
        try { MarkUncertainForGenerationLocked(runtime, generation, diagnostic); }
        finally { runtime.Gate.Release(); }
    }

    private void MarkUncertainForGenerationLocked(Runtime runtime, long generation, string diagnostic)
    {
        lock (runtime.StateLock)
        {
            if (runtime.Generation != generation) return;
            runtime.Position = EstimateCurrentPositionLocked(runtime) ?? runtime.Position;
            runtime.StartPosition = null;
            runtime.TargetPosition = null;
            runtime.StartTravelCoordinate = null;
            runtime.TargetTravelCoordinate = null;
            runtime.CalibrationInProgress = false;
            runtime.Motion = CoverMotionState.Uncertain;
            runtime.Confidence = CoverPositionConfidence.Uncertain;
            runtime.MovementCommandTransmissionSucceeded = false;
            runtime.OperationCancellation = null;
            runtime.OperationTask = null;
            runtime.Generation++;
            runtime.Diagnostic = diagnostic;
            runtime.LastUpdated = _timeProvider.GetUtcNow();
        }
        QueuePersistence(runtime);
        RaiseStateChanged(runtime);
    }

    private async Task PersistAsync(Runtime runtime, CancellationToken cancellationToken, bool allowReplaceCorrupt)
    {
        await _persistenceWriteGate.WaitAsync(cancellationToken);
        try
        {
            PersistedCoverState state;
            lock (runtime.StateLock)
            {
                state = new PersistedCoverState(runtime.Position, runtime.Motion, runtime.Confidence,
                    runtime.TargetPosition, runtime.LastPositionCorrection, runtime.LastEndstopCalibration, runtime.LastUpdated,
                    runtime.CurrentTravelCoordinate, runtime.TravelCoordinateDirection, runtime.TravelCoordinateAmbiguous);
            }
            await _stateStore.SaveAsync(runtime.Settings.DeviceId, state, runtime.Settings.ConfigurationFingerprint,
                cancellationToken, allowReplaceCorrupt);
        }
        finally { _persistenceWriteGate.Release(); }
    }

    private TimedCoverSnapshot CreateSnapshot(Runtime runtime)
    {
        lock (runtime.StateLock)
        {
            var position = IsMoving(runtime.Motion) ? EstimateCurrentPositionLocked(runtime) : runtime.Position;
            return new TimedCoverSnapshot(runtime.Settings.DeviceId, position, runtime.Motion, runtime.Confidence,
                runtime.TargetPosition, TravelTimesConfigured: true, runtime.LastPositionCorrection,
                runtime.LastEndstopCalibration, runtime.Diagnostic, runtime.LastUpdated)
            {
                CommandDispatchState = IsMoving(runtime.Motion)
                    ? runtime.MovementCommandTransmissionSucceeded ? "Transmitted" : "Queued"
                    : "Idle",
                CommandQueueWaitMilliseconds = runtime.LastCommandQueueWaitMilliseconds,
                ClientWriteWaitMilliseconds = runtime.LastClientWriteWaitMilliseconds,
                CommandTransmissionMilliseconds = runtime.LastCommandTransmissionMilliseconds,
                StopDeadlineLatenessMilliseconds = runtime.LastStopDeadlineLatenessMilliseconds,
                OpenStartDelayMilliseconds = runtime.Settings.OpenStartDelayMilliseconds,
                CloseStartDelayMilliseconds = runtime.Settings.CloseStartDelayMilliseconds,
                StopDelayMilliseconds = runtime.Settings.StopDelayMilliseconds,
                PositionModel = runtime.Settings.PositionModel.ToString(),
                ActiveCurveDirection = (IsMoving(runtime.Motion) ? runtime.Motion : runtime.TravelCoordinateDirection)?.ToString(),
                EstimatedTravelCoordinatePercent = (IsMoving(runtime.Motion)
                    ? EstimateCurrentTravelCoordinateLocked(runtime)
                    : runtime.CurrentTravelCoordinate) is { } coordinate ? coordinate * 100 : null,
                TargetTravelCoordinatePercent = runtime.TargetTravelCoordinate is { } targetCoordinate
                    ? targetCoordinate * 100 : null,
                TravelCoordinateAmbiguous = runtime.TravelCoordinateAmbiguous,
                CalibrationFingerprint = runtime.Settings.CalibrationFingerprint
            };
        }
    }

    private double? GetCurrentPosition(Runtime runtime)
    {
        lock (runtime.StateLock) return EstimateCurrentPositionLocked(runtime);
    }

    private double? GetReliableCurrentPosition(Runtime runtime)
    {
        lock (runtime.StateLock)
        {
            if (runtime.Confidence is CoverPositionConfidence.Unknown or CoverPositionConfidence.Uncertain) return null;
            return EstimateCurrentPositionLocked(runtime);
        }
    }

    private double? EstimateCurrentPositionLocked(Runtime runtime)
    {
        if (!runtime.MovementCommandTransmissionSucceeded) return runtime.Position;
        var coordinate = EstimateCurrentTravelCoordinateLocked(runtime);
        return coordinate == null
            ? runtime.Position
            : runtime.PositionModel.GetPosition(runtime.Motion, coordinate.Value);
    }

    private double? EstimateCurrentTravelCoordinateLocked(Runtime runtime)
    {
        if (!IsMoving(runtime.Motion)) return runtime.CurrentTravelCoordinate;
        if (!runtime.MovementCommandTransmissionSucceeded) return runtime.StartTravelCoordinate;
        var coordinate = EstimateTravelCoordinateAtLocked(runtime, _timeProvider.GetTimestamp());
        if (coordinate != null)
        {
            runtime.CurrentTravelCoordinate = coordinate;
            runtime.TravelCoordinateDirection = runtime.Motion;
        }
        return coordinate;
    }

    private double? EstimateTravelCoordinateAtLocked(Runtime runtime, long timestamp)
    {
        if (runtime.StartTravelCoordinate == null) return null;
        var fullTravel = runtime.Motion == CoverMotionState.Opening
            ? runtime.Settings.OpenDurationSeconds
            : runtime.Settings.CloseDurationSeconds;
        if (!double.IsFinite(fullTravel) || fullTravel <= 0) return null;
        var elapsed = Math.Max(0, _timeProvider.GetElapsedTime(runtime.StartTimestamp, timestamp).TotalSeconds
            - runtime.EstimatedStartDelay.TotalSeconds);
        return Math.Clamp(runtime.StartTravelCoordinate.Value + elapsed / fullTravel, 0, 1);
    }

    private double? GetStartingTravelCoordinate(Runtime runtime, CoverMotionState direction, double position)
    {
        lock (runtime.StateLock)
        {
            var directionStartEndpoint = direction == CoverMotionState.Opening ? 0d : 100d;
            if (position == directionStartEndpoint) return 0;

            if (runtime.TravelCoordinateDirection == direction && runtime.CurrentTravelCoordinate != null)
            {
                var coordinate = IsMoving(runtime.Motion)
                    ? EstimateCurrentTravelCoordinateLocked(runtime)
                    : runtime.CurrentTravelCoordinate;
                if (coordinate != null) return coordinate;
            }

            var range = runtime.PositionModel.GetCoordinateRange(direction, position);
            return range.IsUnique ? range.Minimum : null;
        }
    }

    private static bool IsPositionAmbiguous(Runtime runtime, double position) => position is not (0 or 100)
        && (!runtime.PositionModel.GetCoordinateRange(CoverMotionState.Opening, position).IsUnique
            || !runtime.PositionModel.GetCoordinateRange(CoverMotionState.Closing, position).IsUnique);

    private async Task ReportCoordinateAmbiguityLockedAsync(
        Runtime runtime,
        CoverMotionState direction,
        double position,
        CancellationToken cancellationToken)
    {
        lock (runtime.StateLock)
        {
            runtime.TravelCoordinateAmbiguous = true;
            runtime.Diagnostic = $"Position {position.ToString("0.###", CultureInfo.InvariantCulture)}% maps to multiple {direction.ToString().ToLowerInvariant()} travel coordinates on the configured flat calibration segment. Intermediate movement is withheld until a unique coordinate is known; reference at an endpoint or correct the position away from the plateau.";
            runtime.LastUpdated = _timeProvider.GetUtcNow();
        }
        try { await PersistAsync(runtime, cancellationToken, allowReplaceCorrupt: true); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Unable to persist ambiguous calibration coordinate for timed cover {DeviceId}.", runtime.Settings.DeviceId);
        }
        RaiseStateChanged(runtime);
    }

    private static TimeSpan MaxZero(TimeSpan value) => value < TimeSpan.Zero ? TimeSpan.Zero : value;

    private static bool IsMoving(CoverMotionState state) => state is CoverMotionState.Opening or CoverMotionState.Closing;
    private static bool IsValidPosition(double position) => double.IsFinite(position) && position is >= 0 and <= 100;
    private static bool EqualsAny(string value, params string[] choices) => choices.Any(x => string.Equals(value, x, StringComparison.OrdinalIgnoreCase));

    private static bool TryParsePosition(string input, out double position)
    {
        return double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out position) && IsValidPosition(position);
    }

    private long AddTimestampDuration(long timestamp, TimeSpan duration) =>
        timestamp + (long)(duration.TotalSeconds * _timeProvider.TimestampFrequency);

    private void RestartMovementTaskLocked(Runtime runtime, string motorKind)
    {
        var oldOperation = DetachOperation(runtime);
        CancelSafely(oldOperation);
        CancellationTokenSource operationCancellation;
        long generation;
        lock (runtime.StateLock)
        {
            generation = runtime.Generation;
            operationCancellation = new CancellationTokenSource();
            runtime.OperationCancellation = operationCancellation;
            runtime.OperationTasks.RemoveAll(x => x.IsCompleted);
            runtime.OperationTask = RunMovementAsync(runtime, motorKind, generation, operationCancellation);
            runtime.OperationTasks.Add(runtime.OperationTask);
        }
    }

    private CancellationTokenSource? DetachOperation(Runtime runtime)
    {
        CancellationTokenSource? operation;
        lock (runtime.StateLock) operation = DetachOperationLocked(runtime);
        return operation;
    }

    private static CancellationTokenSource? DetachOperationLocked(Runtime runtime)
    {
        var operation = runtime.OperationCancellation;
        runtime.OperationCancellation = null;
        runtime.OperationTask = null;
        if (operation != null) runtime.Generation++;
        return operation;
    }

    private void CancelOperation(Runtime runtime)
    {
        var operation = DetachOperation(runtime);
        CancelSafely(operation);
    }

    private static void CancelSafely(CancellationTokenSource? operation)
    {
        try { operation?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void SignalPersistenceWorker()
    {
        try { _persistenceSignal.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private void RaiseStateChanged(Runtime runtime)
    {
        var handlers = StateChanged;
        if (handlers == null) return;
        var snapshot = CreateSnapshot(runtime);
        foreach (EventHandler<TimedCoverSnapshot> handler in handlers.GetInvocationList())
        {
            try { handler(this, snapshot); }
            catch (Exception exception) { _logger.LogError(exception, "Timed cover state handler failed for device {DeviceId}.", snapshot.DeviceId); }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _stoppingRequested, 1) != 0) return;
        if (Volatile.Read(ref _started) == 0) return;
        _session.DeviceUpdated -= SessionDeviceUpdated;
        _session.ReadinessChanged -= SessionReadinessChanged;
        _session.StateChanged -= SessionStateChanged;

        foreach (var runtime in _runtimes.Values)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await StopAsync(runtime, timeout.Token, shutdown: true); }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Best-effort shutdown handling failed for timed cover {DeviceId}.", runtime.Settings.DeviceId);
                lock (runtime.StateLock)
                {
                    if (IsMoving(runtime.Motion))
                    {
                        runtime.Position = EstimateCurrentPositionLocked(runtime);
                        runtime.StartPosition = null;
                        runtime.Motion = CoverMotionState.Uncertain;
                        runtime.Confidence = CoverPositionConfidence.Uncertain;
                        runtime.MovementCommandTransmissionSucceeded = false;
                        runtime.TargetPosition = null;
                        runtime.CalibrationInProgress = false;
                        runtime.Diagnostic = "The bridge stopped while movement was active; final physical position is unknown.";
                    }
                }
                QueuePersistence(runtime);
            }
        }

        var movementTasks = _runtimes.Values
            .SelectMany(runtime =>
            {
                lock (runtime.StateLock) return runtime.OperationTasks.ToArray();
            })
            .Distinct()
            .ToArray();
        if (movementTasks.Length > 0)
        {
            using var movementDrain = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            movementDrain.CancelAfter(TimeSpan.FromSeconds(5));
            try { await Task.WhenAll(movementTasks).WaitAsync(movementDrain.Token); }
            catch (OperationCanceledException) when (movementDrain.IsCancellationRequested)
            {
                _logger.LogWarning("Timed cover movement tasks exceeded the shutdown drain timeout.");
            }
        }

        _deviceUpdates.Writer.TryComplete();
        SignalPersistenceWorker();
        var tasks = new[] { _deviceUpdateTask, _persistenceTask }.Where(x => x != null).Cast<Task>().ToArray();
        if (tasks.Length != 0)
        {
            using var drainTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drainTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            try { await Task.WhenAll(tasks).WaitAsync(drainTimeout.Token); }
            catch (OperationCanceledException) when (drainTimeout.IsCancellationRequested)
            {
                CancelSafely(_stopping);
                _logger.LogWarning("Timed cover event and persistence workers exceeded the shutdown drain timeout.");
            }
        }

        _stopping?.Dispose();
        _stopping = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        foreach (var runtime in _runtimes.Values) runtime.Gate.Dispose();
        _persistenceSignal.Dispose();
        _persistenceWriteGate.Dispose();
        _stopping?.Dispose();
    }
}

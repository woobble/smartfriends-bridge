using Microsoft.Extensions.Logging;

namespace SmartFriends.Api;

public enum ActuatorCommandPriority
{
    SafetyStop = 0,
    DeadlineStop = 1,
    Movement = 2
}

public enum ActuatorCommandType
{
    Movement,
    ManualStop,
    ScheduledStop,
    Native
}

public enum ActuatorCommandOutcome
{
    Transmitted,
    FailedBeforeWrite,
    Ambiguous,
    Cancelled,
    Superseded,
    Expired,
    QueueFull,
    SessionInvalidated,
    SchedulerStopped
}

public sealed record ActuatorCommandOptions(
    int DeviceId,
    string CommandType,
    long MovementGeneration = 0,
    ActuatorCommandPriority Priority = ActuatorCommandPriority.Movement,
    long? EarliestDispatchTimestamp = null,
    long? RequestedDispatchDeadlineTimestamp = null,
    long SessionGeneration = 0,
    TimeSpan? MaximumQueueAge = null);

public sealed record ClientCommandTransmission(
    bool WriteStarted,
    bool Succeeded,
    long? WriteStartTimestamp,
    long? WriteCompletionTimestamp,
    bool Ambiguous = false,
    string? Error = null);

public sealed record ActuatorCommandTransmissionResult(
    Guid CommandId,
    int DeviceId,
    string CommandType,
    long MovementGeneration,
    ActuatorCommandPriority Priority,
    long EnqueuedTimestamp,
    long DispatchTimestamp,
    ClientCommandTransmission Transmission,
    TimeSpan QueueWait,
    TimeSpan TransmissionDuration,
    TimeSpan? DeadlineLateness,
    ActuatorCommandOutcome Outcome,
    int QueueDepth,
    string? Error = null)
{
    public bool Succeeded => Outcome == ActuatorCommandOutcome.Transmitted;
    public TimeSpan ClientWriteWait { get; init; }
}

/// <summary>Serializes actuator writes while leaving authentication, refresh and keepalive traffic outside the queue.</summary>
public sealed class ActuatorCommandScheduler : IAsyncDisposable, IDisposable
{
    private sealed class PendingCommand(
        Guid id,
        ActuatorCommandOptions options,
        Func<CancellationToken, Task<ClientCommandTransmission>> transmit,
        long sequence,
        long enqueueTimestamp,
        CancellationToken cancellationToken)
    {
        public readonly Guid Id = id;
        public readonly ActuatorCommandOptions Options = options;
        public readonly Func<CancellationToken, Task<ClientCommandTransmission>> Transmit = transmit;
        public readonly long Sequence = sequence;
        public readonly long EnqueueTimestamp = enqueueTimestamp;
        public readonly CancellationToken CancellationToken = cancellationToken;
        public readonly TaskCompletionSource<ActuatorCommandTransmissionResult> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration Registration;
    }

    private const int MaximumQueueCapacity = 256;
    private const int NormalQueueCapacity = 224;
    private const int MaximumConsecutiveStops = 8;
    private static readonly TimeSpan DefaultCommandExpiry = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly List<PendingCommand> _pending = [];
    private readonly Dictionary<int, long> _latestMovementGenerations = [];
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly TimeSpan _minimumInterval;
    private readonly Task _worker;
    private long _sequence;
    private long _sessionGeneration;
    private bool _sessionReady;
    private bool _disposed;
    private long? _lastWriteStartTimestamp;
    private int _consecutiveStops;
    private CancellationTokenSource? _inFlightCancellation;

    public ActuatorCommandScheduler(
        int minimumCommandIntervalMilliseconds,
        TimeProvider timeProvider,
        ILogger logger)
    {
        if (minimumCommandIntervalMilliseconds is < 0 or > 60_000)
            throw new ArgumentOutOfRangeException(nameof(minimumCommandIntervalMilliseconds), "Minimum command interval must be between 0 and 60000 milliseconds.");
        _minimumInterval = TimeSpan.FromMilliseconds(minimumCommandIntervalMilliseconds);
        _timeProvider = timeProvider;
        _logger = logger;
        _worker = RunAsync(_stopping.Token);
    }

    public int QueueDepth
    {
        get { lock (_gate) return _pending.Count; }
    }

    public event Action<long>? DispatchWaitScheduled;

    public Task<ActuatorCommandTransmissionResult> Enqueue(
        ActuatorCommandOptions options,
        Func<CancellationToken, Task<ClientCommandTransmission>> transmit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetTimestamp();
        var command = new PendingCommand(Guid.NewGuid(), options, transmit,
            Interlocked.Increment(ref _sequence), now, cancellationToken);
        ActuatorCommandOutcome? rejection = null;
        List<PendingCommand> superseded = [];
        int depth;
        lock (_gate)
        {
            if (_disposed) rejection = ActuatorCommandOutcome.SchedulerStopped;
            else if (!_sessionReady || options.SessionGeneration != _sessionGeneration)
                rejection = ActuatorCommandOutcome.SessionInvalidated;
            else
            {
                var hasCurrent = _latestMovementGenerations.TryGetValue(options.DeviceId, out var currentGeneration);
                if (options.CommandType == "Movement" && options.MovementGeneration > 0)
                {
                    if (hasCurrent && options.MovementGeneration < currentGeneration)
                        rejection = ActuatorCommandOutcome.Superseded;
                    else
                    {
                        _latestMovementGenerations[options.DeviceId] = options.MovementGeneration;
                        superseded = RemoveObsoleteCommandsLocked(options.DeviceId, options.MovementGeneration);
                    }
                }
                else if (options.CommandType == "ManualStop" && options.MovementGeneration > 0)
                {
                    _latestMovementGenerations[options.DeviceId] = options.MovementGeneration;
                    superseded = RemoveObsoleteCommandsLocked(options.DeviceId, options.MovementGeneration);
                }
                else if (options.CommandType == "ScheduledStop" && options.MovementGeneration > 0
                    && hasCurrent && options.MovementGeneration < currentGeneration)
                {
                    rejection = ActuatorCommandOutcome.Superseded;
                }
                else if (options.CommandType == "ScheduledStop" && options.MovementGeneration > 0
                    && (!hasCurrent || options.MovementGeneration > currentGeneration))
                {
                    // A cover may revise its target while continuing the same transmitted
                    // movement. Its coordinator generation advances without another Up/Down
                    // write; accepting this newer Stop generation also invalidates older Stops.
                    _latestMovementGenerations[options.DeviceId] = options.MovementGeneration;
                    superseded = RemoveObsoleteCommandsLocked(options.DeviceId, options.MovementGeneration);
                }

                if (rejection == null && (_pending.Count >= MaximumQueueCapacity
                    || options.Priority == ActuatorCommandPriority.Movement && _pending.Count >= NormalQueueCapacity))
                    rejection = ActuatorCommandOutcome.QueueFull;
                if (rejection == null)
                {
                    _pending.Add(command);
                    depth = _pending.Count;
                    command.Registration = cancellationToken.Register(() => CancelPending(command));
                    SignalWorker();
                    foreach (var old in superseded)
                    {
                        old.Registration.Dispose();
                        old.Completion.TrySetResult(CreateRejection(old, ActuatorCommandOutcome.Superseded, depth));
                    }
                    return command.Completion.Task;
                }
            }
            depth = _pending.Count;
        }

        foreach (var old in superseded)
        {
            old.Registration.Dispose();
            old.Completion.TrySetResult(CreateRejection(old, ActuatorCommandOutcome.Superseded, depth));
        }
        _logger.LogWarning("Actuator command {CommandType} for device {DeviceId} was not queued: {Outcome}.",
            command.Options.CommandType, command.Options.DeviceId, rejection!.Value);
        command.Completion.TrySetResult(CreateRejection(command, rejection!.Value, depth));
        return command.Completion.Task;
    }

    public void SetConnection(long generation, bool ready)
    {
        List<PendingCommand> invalidated = [];
        CancellationTokenSource? cancelInFlight = null;
        lock (_gate)
        {
            var generationChanged = _sessionGeneration != generation;
            _sessionGeneration = generation;
            _sessionReady = ready;
            if (!ready || generationChanged)
            {
                invalidated = [.. _pending.Where(x => !ready || x.Options.SessionGeneration != generation)];
                foreach (var command in invalidated) _pending.Remove(command);
                _latestMovementGenerations.Clear();
                if (_inFlightCancellation != null) cancelInFlight = _inFlightCancellation;
            }
            SignalWorker();
        }
        try { cancelInFlight?.Cancel(); }
        catch (ObjectDisposedException) { }
        foreach (var command in invalidated)
        {
            command.Registration.Dispose();
            command.Completion.TrySetResult(CreateRejection(command,
                ActuatorCommandOutcome.SessionInvalidated, 0));
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<PendingCommand> abandoned;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _sessionReady = false;
            abandoned = [.. _pending];
            _pending.Clear();
            SignalWorker();
        }
        foreach (var command in abandoned)
        {
            command.Registration.Dispose();
            command.Completion.TrySetResult(CreateRejection(command,
                ActuatorCommandOutcome.SchedulerStopped, 0));
        }
        _stopping.Cancel();
        try { await _worker.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        _wake.Dispose();
        _stopping.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            PendingCommand? command = null;
            List<(PendingCommand Command, ActuatorCommandOutcome Outcome)> rejected;
            TimeSpan? wait = null;
            long? waitUntil = null;
            int depth = 0;
            lock (_gate)
            {
                // Queue and session state are inspected under the same lock as producers; older
                // wake signals are therefore already reflected in this snapshot.
                while (_wake.Wait(0)) { }
                rejected = RemoveCancelledAndExpiredLocked();
                var now = _timeProvider.GetTimestamp();
                var nextEligible = _lastWriteStartTimestamp is { } last
                    ? AddDuration(last, _minimumInterval)
                    : now;
                if (nextEligible <= now && _sessionReady)
                {
                    command = SelectNextLocked(now);
                    if (command != null)
                    {
                        _pending.Remove(command);
                        depth = _pending.Count;
                    }
                }

                if (command == null)
                {
                    var wakeAt = NextWakeTimestampLocked(now, nextEligible);
                    if (wakeAt != null)
                    {
                        waitUntil = wakeAt.Value;
                        var seconds = _timeProvider.GetElapsedTime(now, wakeAt.Value).TotalSeconds;
                        wait = TimeSpan.FromSeconds(Math.Max(0, seconds));
                    }
                }
                else if (command.Options.Priority != ActuatorCommandPriority.Movement)
                {
                    _consecutiveStops++;
                }
                else
                {
                    _consecutiveStops = 0;
                }
            }

            foreach (var (rejectedCommand, outcome) in rejected)
            {
                // CancellationTokenRegistration.Dispose can wait for its callback. Dispose only
                // outside _gate because the callback acquires that same lock.
                rejectedCommand.Registration.Dispose();
                _logger.LogDebug("Actuator command {CommandId} for device {DeviceId} left the queue with outcome {Outcome}.",
                    rejectedCommand.Id, rejectedCommand.Options.DeviceId, outcome);
                rejectedCommand.Completion.TrySetResult(CreateRejection(rejectedCommand, outcome, QueueDepth));
            }

            if (command == null)
            {
                if (wait is { } delay)
                {
                    using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var timer = Task.Delay(delay, _timeProvider, waitCancellation.Token);
                    if (waitUntil is { } wakeAt)
                    {
                        try { DispatchWaitScheduled?.Invoke(wakeAt); }
                        catch (Exception exception) { _logger.LogError(exception, "Actuator scheduler dispatch-wait observer failed."); }
                    }
                    var signal = _wake.WaitAsync(waitCancellation.Token);
                    await Task.WhenAny(timer, signal);
                    waitCancellation.Cancel();
                    try { await timer.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                    try { await signal.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                }
                else
                {
                    await _wake.WaitAsync(cancellationToken);
                }
                continue;
            }

            await DispatchAsync(command, depth, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task DispatchAsync(PendingCommand command, int queueDepth, CancellationToken schedulerToken)
    {
        command.Registration.Dispose();
        if (command.CancellationToken.IsCancellationRequested)
        {
            command.Completion.TrySetResult(CreateRejection(command, ActuatorCommandOutcome.Cancelled, queueDepth));
            return;
        }

        var dispatchTimestamp = _timeProvider.GetTimestamp();
        ClientCommandTransmission transmission;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(command.CancellationToken, schedulerToken);
        var sessionValid = false;
        lock (_gate)
        {
            sessionValid = _sessionReady && command.Options.SessionGeneration == _sessionGeneration;
            if (sessionValid) _inFlightCancellation = linked;
        }
        if (!sessionValid)
        {
            command.Completion.TrySetResult(CreateRejection(command, ActuatorCommandOutcome.SessionInvalidated, queueDepth));
            return;
        }
        try
        {
            transmission = await command.Transmit(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            transmission = new ClientCommandTransmission(false, false, null, null, false, exception.Message);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Actuator command {CommandId} for device {DeviceId} failed during transmission.", command.Id, command.Options.DeviceId);
            transmission = new ClientCommandTransmission(false, false, null, null, false, exception.Message);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_inFlightCancellation, linked)) _inFlightCancellation = null;
            }
        }

        if (transmission.WriteStartTimestamp is { } start)
        {
            lock (_gate) _lastWriteStartTimestamp = start;
        }
        var completion = transmission.WriteCompletionTimestamp ?? _timeProvider.GetTimestamp();
        bool sessionStillCurrent;
        lock (_gate)
            sessionStillCurrent = _sessionReady && command.Options.SessionGeneration == _sessionGeneration;
        var deadlineReference = transmission.WriteStartTimestamp
            ?? transmission.WriteCompletionTimestamp
            ?? dispatchTimestamp;
        var deadlineLateness = command.Options.RequestedDispatchDeadlineTimestamp is { } deadline && deadlineReference > deadline
            ? _timeProvider.GetElapsedTime(deadline, deadlineReference)
            : TimeSpan.Zero;
        var outcome = transmission.Succeeded ? ActuatorCommandOutcome.Transmitted
            : !sessionStillCurrent && !transmission.WriteStarted ? ActuatorCommandOutcome.SessionInvalidated
            : command.CancellationToken.IsCancellationRequested && !transmission.WriteStarted ? ActuatorCommandOutcome.Cancelled
            : transmission.Ambiguous ? ActuatorCommandOutcome.Ambiguous
            : ActuatorCommandOutcome.FailedBeforeWrite;
        var result = new ActuatorCommandTransmissionResult(
            command.Id,
            command.Options.DeviceId,
            command.Options.CommandType,
            command.Options.MovementGeneration,
            command.Options.Priority,
            command.EnqueueTimestamp,
            dispatchTimestamp,
            transmission,
            _timeProvider.GetElapsedTime(command.EnqueueTimestamp, dispatchTimestamp),
            transmission.WriteStartTimestamp is { } writeStart
                ? _timeProvider.GetElapsedTime(writeStart, completion)
                : TimeSpan.Zero,
            deadlineLateness,
            outcome,
            queueDepth,
            transmission.Error)
        {
            ClientWriteWait = transmission.WriteStartTimestamp is { } acquiredAt
                ? _timeProvider.GetElapsedTime(dispatchTimestamp, acquiredAt)
                : TimeSpan.Zero
        };
        _logger.LogDebug(
            "Actuator {CommandType} {CommandId} for device {DeviceId} outcome {Outcome}; queue depth {QueueDepth}, wait {QueueWaitMs} ms, write {WriteMs} ms, spacing {SpacingMs} ms, stop lateness {DeadlineLatenessMs} ms.",
            result.CommandType, result.CommandId, result.DeviceId, result.Outcome, result.QueueDepth,
            result.QueueWait.TotalMilliseconds, result.TransmissionDuration.TotalMilliseconds,
            _minimumInterval.TotalMilliseconds, result.DeadlineLateness?.TotalMilliseconds ?? 0);
        if (result.DeadlineLateness is { } lateness && lateness > TimeSpan.Zero)
        {
            _logger.LogWarning("Scheduled Stop {CommandId} for device {DeviceId} missed its dispatch deadline by {LatenessMs} ms.",
                result.CommandId, result.DeviceId, lateness.TotalMilliseconds);
        }
        if (result.Outcome is ActuatorCommandOutcome.QueueFull or ActuatorCommandOutcome.SessionInvalidated
            or ActuatorCommandOutcome.Expired or ActuatorCommandOutcome.SchedulerStopped)
        {
            _logger.LogWarning("Actuator command {CommandType} for device {DeviceId} was not dispatched: {Outcome}.",
                result.CommandType, result.DeviceId, result.Outcome);
        }
        command.Completion.TrySetResult(result);
    }

    private PendingCommand? SelectNextLocked(long now)
    {
        var eligible = _pending.Where(x => x.Options.EarliestDispatchTimestamp is null || x.Options.EarliestDispatchTimestamp <= now).ToArray();
        if (eligible.Length == 0) return null;
        var stops = eligible.Where(x => x.Options.Priority != ActuatorCommandPriority.Movement)
            .OrderBy(x => x.Options.Priority)
            .ThenBy(x => x.Options.RequestedDispatchDeadlineTimestamp ?? long.MaxValue)
            .ThenBy(x => x.Sequence).ToArray();
        var oldestMovement = eligible.Where(x => x.Options.Priority == ActuatorCommandPriority.Movement)
            .OrderBy(x => x.Sequence).FirstOrDefault();
        if (oldestMovement != null && _consecutiveStops >= MaximumConsecutiveStops
            && stops.All(x => x.Options.Priority != ActuatorCommandPriority.SafetyStop))
            return oldestMovement;
        return stops.FirstOrDefault() ?? oldestMovement;
    }

    private long? NextWakeTimestampLocked(long now, long spacingEligible)
    {
        if (_pending.Count == 0 || !_sessionReady) return null;
        var next = _pending.Min(x => x.Options.EarliestDispatchTimestamp ?? now);
        if (_lastWriteStartTimestamp != null) next = Math.Max(next, spacingEligible);
        return next;
    }

    private List<(PendingCommand Command, ActuatorCommandOutcome Outcome)> RemoveCancelledAndExpiredLocked()
    {
        var now = _timeProvider.GetTimestamp();
        List<(PendingCommand Command, ActuatorCommandOutcome Outcome)> removed = [];
        foreach (var command in _pending.ToArray())
        {
            var expiry = command.Options.MaximumQueueAge ?? DefaultCommandExpiry;
            var expired = command.Options.Priority == ActuatorCommandPriority.Movement
                && _timeProvider.GetElapsedTime(command.EnqueueTimestamp, now) > expiry;
            if (!command.CancellationToken.IsCancellationRequested && !expired) continue;
            _pending.Remove(command);
            var outcome = expired ? ActuatorCommandOutcome.Expired : ActuatorCommandOutcome.Cancelled;
            removed.Add((command, outcome));
        }
        return removed;
    }

    private void CancelPending(PendingCommand command)
    {
        var removed = false;
        int depth;
        lock (_gate)
        {
            removed = _pending.Remove(command);
            depth = _pending.Count;
            SignalWorker();
        }
        if (removed)
        {
            _logger.LogDebug("Actuator command {CommandId} for device {DeviceId} was cancelled before dispatch.",
                command.Id, command.Options.DeviceId);
            command.Completion.TrySetResult(CreateRejection(command, ActuatorCommandOutcome.Cancelled, depth));
        }
    }

    private List<PendingCommand> RemoveObsoleteCommandsLocked(int deviceId, long movementGeneration)
    {
        var removed = _pending.Where(x => x.Options.DeviceId == deviceId
            && x.Options.MovementGeneration != movementGeneration
            && x.Options.Priority != ActuatorCommandPriority.SafetyStop).ToList();
        foreach (var command in removed) _pending.Remove(command);
        return removed;
    }

    private ActuatorCommandTransmissionResult CreateRejection(PendingCommand command, ActuatorCommandOutcome outcome, int depth)
    {
        var now = _timeProvider.GetTimestamp();
        return new ActuatorCommandTransmissionResult(command.Id, command.Options.DeviceId,
            command.Options.CommandType, command.Options.MovementGeneration, command.Options.Priority,
            command.EnqueueTimestamp, now, new ClientCommandTransmission(false, false, null, null),
            _timeProvider.GetElapsedTime(command.EnqueueTimestamp, now), TimeSpan.Zero, null,
            outcome, depth);
    }

    private long AddDuration(long timestamp, TimeSpan duration) =>
        timestamp + (long)(duration.TotalSeconds * _timeProvider.TimestampFrequency);

    private void SignalWorker()
    {
        if (_wake.CurrentCount == 0)
        {
            try { _wake.Release(); }
            catch (SemaphoreFullException) { }
        }
    }
}

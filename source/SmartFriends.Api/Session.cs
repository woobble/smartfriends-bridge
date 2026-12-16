using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using SmartFriends.Api.Helpers;
using SmartFriends.Api.Interfaces;
using SmartFriends.Api.Models;
using SmartFriends.Api.Models.Commands;
using System.Collections.Concurrent;

namespace SmartFriends.Api;

public sealed class Session : BackgroundService
{
    private sealed record CachedDeviceValue(DeviceValue Value, long Revision);

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _refreshSemaphore = new(1, 1);
    private readonly IClient _client;
    private readonly ILogger<Session> _logger;
    private readonly Configuration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly ActuatorCommandScheduler _actuatorScheduler;
    private readonly Dictionary<string, DeviceDefinition> _definitions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, RoomInfo> _rooms = [];
    private readonly Dictionary<int, DeviceInfo> _deviceInfos = [];
    private readonly Dictionary<int, CachedDeviceValue> _deviceValues = [];
    private readonly ConcurrentDictionary<int, long> _nativeMovementGenerations = [];
    private readonly List<DeviceMaster> _deviceMasters = [];
    private TaskCompletionSource _connectionLost = NewSignal();
    private JToken? _raw;
    private long _lastUpdate;
    private long _stateRevision;
    private int _ready;
    private long _commandSessionGeneration;

    public bool Ready => Volatile.Read(ref _ready) != 0;
    public long StateRevision => Interlocked.Read(ref _stateRevision);
    public IReadOnlyList<DeviceMaster> DeviceMasters => GetDeviceMastersSnapshot();

    public JToken? Raw
    {
        get
        {
            lock (_stateLock) return _raw?.DeepClone();
        }
    }

    public event EventHandler<DeviceValue>? DeviceUpdated;
    public event EventHandler<bool>? ReadinessChanged;
    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;

    public Session(
        IOptions<Configuration> configuration,
        ILogger<Session> logger,
        IClient? client = null,
        TimeProvider? timeProvider = null,
        ProtocolDiagnosticRecorder? protocolDiagnostics = null)
    {
        _configuration = configuration.Value;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _actuatorScheduler = new ActuatorCommandScheduler(
            _configuration.MinimumCommandIntervalMilliseconds, _timeProvider, logger);
        _client = client ?? new Client(_configuration, logger, protocolDiagnostics);
        _client.DeviceUpdated += ClientDeviceUpdated;
        _client.ConnectionStateChanged += ClientConnectionStateChanged;
    }

    public DeviceMaster? GetDevice(int id)
    {
        lock (_stateLock)
        {
            return _deviceMasters.FirstOrDefault(x => x.Id == id)?.Snapshot();
        }
    }

    public IReadOnlyList<DeviceMaster> GetDeviceMastersSnapshot()
    {
        lock (_stateLock)
        {
            return _deviceMasters.Select(x => x.Snapshot()).ToArray();
        }
    }

    public async Task<bool> Open(CancellationToken cancellationToken = default)
    {
        SetReady(false);
        ResetForAuthoritativeRefresh();

        if (!await _client.Open(cancellationToken)) return false;

        try
        {
            await RefreshDevicesAsync(authoritative: true, cancellationToken);
            if (!_client.Connected)
            {
                throw new IOException("The authenticated SmartFriends connection was lost before the initial refresh completed.");
            }

            SetReady(true);
            return true;
        }
        catch
        {
            await _client.Close(CancellationToken.None);
            ResetForAuthoritativeRefresh();
            throw;
        }
    }

    public async Task<bool> SetDeviceValue(int id, string? kind, bool value, CancellationToken cancellationToken = default)
    {
        return await SendDeviceCommand(id, device => device.GetDigitalCommand(kind, value), cancellationToken);
    }

    public async Task<bool> SetDeviceValue(int id, string? kind, int value, CancellationToken cancellationToken = default)
    {
        var options = string.Equals(kind, "position", StringComparison.OrdinalIgnoreCase)
            ? new ActuatorCommandOptions(id, "Movement", NextNativeMovementGeneration(id))
            : new ActuatorCommandOptions(id, "Native");
        return (await QueueDeviceCommand(id, device => device.GetAnalogCommand(kind, value), options, cancellationToken)).Succeeded;
    }

    public async Task<bool> SetDeviceValue(int id, string? kind, string value, CancellationToken cancellationToken = default)
    {
        var isStop = string.Equals(value, "stop", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "stopped", StringComparison.OrdinalIgnoreCase);
        var isDirectional = string.Equals(value, "up", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "down", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "open", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "close", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "closed", StringComparison.OrdinalIgnoreCase);
        var options = isStop
            ? new ActuatorCommandOptions(id, "ManualStop", NextNativeMovementGeneration(id), ActuatorCommandPriority.SafetyStop)
            : isDirectional
                ? new ActuatorCommandOptions(id, "Movement", NextNativeMovementGeneration(id))
                : new ActuatorCommandOptions(id, "Native");
        return (await QueueDeviceCommand(id, device => device.GetKeywordCommand(kind, value), options, cancellationToken)).Succeeded;
    }

    public async Task<bool> SetDeviceValue(int id, string? kind, HsvValue value, CancellationToken cancellationToken = default)
    {
        return await SendDeviceCommand(id, device => device.GetHsvCommand(kind, value), cancellationToken);
    }

    private async Task<bool> SendDeviceCommand(int id, Func<DeviceMaster, CommandBase?> getCommand, CancellationToken cancellationToken)
    {
        return (await QueueDeviceCommand(id, getCommand, new ActuatorCommandOptions(id, "Native"), cancellationToken)).Succeeded;
    }

    public Task<ActuatorCommandTransmissionResult> QueueMovementCommand(
        int id,
        string kind,
        string commandValue,
        ActuatorCommandOptions options,
        CancellationToken cancellationToken = default) =>
        QueueDeviceCommand(id, device => device.GetKeywordCommand(kind, commandValue), options, cancellationToken);

    private Task<ActuatorCommandTransmissionResult> QueueDeviceCommand(
        int id,
        Func<DeviceMaster, CommandBase?> getCommand,
        ActuatorCommandOptions options,
        CancellationToken cancellationToken)
    {
        if (!Ready || !_client.Connected)
            return Task.FromResult(CreateUnavailableResult(id, options, "SmartFriends session is not ready."));

        CommandBase? command;
        lock (_stateLock)
        {
            var device = _deviceMasters.FirstOrDefault(x => x.Id == id);
            command = device == null ? null : getCommand(device);
        }

        if (command == null)
            return Task.FromResult(CreateUnavailableResult(id, options, "SmartFriends device or command is unavailable."));

        var sessionGeneration = Interlocked.Read(ref _commandSessionGeneration);
        options = options with { DeviceId = id, SessionGeneration = sessionGeneration };
        return _actuatorScheduler.Enqueue(options,
            token => _client.SendCommandWithTiming(command, _timeProvider, token), cancellationToken);
    }

    private long NextNativeMovementGeneration(int deviceId) =>
        _nativeMovementGenerations.AddOrUpdate(deviceId, 1, static (_, generation) => checked(generation + 1));

    public async Task<T?> SendAction<T>(int id, string kind, ObjectActionEnum action, CancellationToken cancellationToken = default)
    {
        if (!Ready || !_client.Connected) return default;

        ObjectAction? command;
        lock (_stateLock)
        {
            command = _deviceMasters.FirstOrDefault(x => x.Id == id)?.GetActionCommand(kind, action);
        }

        if (command == null) return default;

        T? result = default;
        try
        {
            await _client.SendAndReceiveCommand<T>(command, value => result = value,
                timeout: Math.Clamp(_configuration.ResponseTimeoutMilliseconds, 1, 300_000), cancellationToken);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException exception)
        {
            _logger.LogWarning(exception, "Timed out waiting for action {Action} on device {DeviceId}.", action, id);
            return default;
        }
    }

    public Task RefreshDevices(CancellationToken cancellationToken = default) =>
        RefreshDevicesAsync(authoritative: false, cancellationToken);

    private async Task RefreshDevicesAsync(bool authoritative, CancellationToken cancellationToken)
    {
        await _refreshSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (!_client.Connected) throw new IOException("Cannot refresh devices without an authenticated SmartFriends session.");

            var requestRevision = StateRevision;
            Message? response = null;
            await _client.SendAndReceiveCommand<Message>(new GetAllNewInfos(_lastUpdate), message => response = message,
                timeout: _configuration.ResponseTimeoutMilliseconds, cancellationToken);

            if (response == null) throw new IOException("SmartFriends returned an empty device refresh response.");
            var timestamp = response.Response["currentTimestamp"]?.Value<long>()
                ?? throw new IOException("SmartFriends omitted currentTimestamp from its refresh response.");

            var definitions = response.Response["newCompatibilityConfiguration"]?
                ["compatibleRadioStandards"]?.ToObject<CompatibleDevices[]>()?
                .SelectMany(x => x.Definitions)
                .Where(x => !string.IsNullOrWhiteSpace(x.DeviceDesignation) && x.DeviceType != null)
                .ToArray() ?? [];
            var rooms = response.Response["newRoomInfos"]?.ToObject<RoomInfo[]>()?
                .Where(x => x.RoomName != "${Service}").ToArray() ?? [];
            var deviceInfos = response.Response["newDeviceInfos"]?.ToObject<DeviceInfo[]>() ?? [];
            var values = response.Response["newDeviceValues"]?.ToObject<DeviceValue[]>() ?? [];
            var topologyChanged = authoritative;
            var changedValues = new List<DeviceValue>();
            long revision;

            lock (_stateLock)
            {
                if (authoritative)
                {
                    _definitions.Clear();
                    _rooms.Clear();
                    _deviceInfos.Clear();
                    foreach (var stale in _deviceValues.Where(x => x.Value.Revision <= requestRevision).Select(x => x.Key).ToArray())
                    {
                        _deviceValues.Remove(stale);
                    }
                }

                foreach (var definition in definitions)
                {
                    if (definition.DeviceDesignation == null) continue;
                    if (!_definitions.TryGetValue(definition.DeviceDesignation, out var current) || !DefinitionsEqual(current, definition))
                    {
                        topologyChanged = true;
                        _definitions[definition.DeviceDesignation] = definition;
                    }
                }

                foreach (var room in rooms)
                {
                    if (!_rooms.TryGetValue(room.RoomId, out var current)
                        || current.RoomName != room.RoomName
                        || current.RoomTimestamp != room.RoomTimestamp
                        || current.IconName != room.IconName
                        || current.Favorite != room.Favorite)
                    {
                        topologyChanged = true;
                        _rooms[room.RoomId] = room;
                    }
                }

                foreach (var deviceInfo in deviceInfos)
                {
                    if (!_deviceInfos.TryGetValue(deviceInfo.DeviceId, out var current)
                        || current.DeviceDesignation != deviceInfo.DeviceDesignation
                        || current.DeviceName != deviceInfo.DeviceName
                        || current.MasterDeviceName != deviceInfo.MasterDeviceName
                        || current.MasterDeviceId != deviceInfo.MasterDeviceId
                        || current.RoomId != deviceInfo.RoomId
                        || current.Manufacturer != deviceInfo.Manufacturer
                        || current.ProductDesignation != deviceInfo.ProductDesignation
                        || current.DeviceTypClient != deviceInfo.DeviceTypClient
                        || current.DeviceTypServer != deviceInfo.DeviceTypServer
                        || current.FirstLevel != deviceInfo.FirstLevel)
                    {
                        topologyChanged = true;
                        _deviceInfos[deviceInfo.DeviceId] = deviceInfo;
                    }
                }

                foreach (var deviceInfo in _deviceInfos.Values)
                {
                    deviceInfo.Definition = deviceInfo.DeviceDesignation != null
                        && _definitions.TryGetValue(deviceInfo.DeviceDesignation, out var definition)
                            ? definition
                            : null;
                }

                _lastUpdate = timestamp;
                _raw = response.Response.DeepClone();

                foreach (var value in values)
                {
                    if (UpsertValueLocked(value, requestRevision)) changedValues.Add(CloneDeviceValue(value));
                }

                if (authoritative || topologyChanged)
                {
                    RebuildDeviceMastersLocked();
                }
                else
                {
                    ApplyCachedValuesLocked();
                }

                var stateChanged = topologyChanged || changedValues.Count != 0;
                revision = stateChanged ? Interlocked.Increment(ref _stateRevision) : StateRevision;
            }

            foreach (var value in changedValues) RaiseDeviceUpdated(value);
            if (topologyChanged || changedValues.Count != 0)
            {
                RaiseStateChanged(new SessionStateChangedEventArgs(revision, topologyChanged));
            }
        }
        finally
        {
            _refreshSemaphore.Release();
        }
    }

    private void ResetForAuthoritativeRefresh()
    {
        lock (_stateLock)
        {
            _lastUpdate = 0;
            _definitions.Clear();
            _rooms.Clear();
            _deviceInfos.Clear();
            _deviceValues.Clear();
            _deviceMasters.Clear();
            _raw = null;
            Interlocked.Increment(ref _stateRevision);
        }
    }

    private static bool DefinitionsEqual(DeviceDefinition left, DeviceDefinition right)
    {
        return JToken.DeepEquals(JToken.FromObject(left), JToken.FromObject(right));
    }

    private void RebuildDeviceMastersLocked()
    {
        _deviceMasters.Clear();
        var groups = _deviceInfos.Values
            .GroupBy(x => x.MasterDeviceId == 0 ? x.DeviceId : x.MasterDeviceId)
            .OrderBy(x => x.Key);

        foreach (var group in groups)
        {
            var devices = group.OrderBy(x => x.DeviceId).ToArray();
            var room = _rooms.Values.FirstOrDefault(x => devices.Any(y => y.RoomId == x.RoomId));
            if (room == null) continue;

            _deviceMasters.Add(new DeviceMaster(group.Key, room, devices)
            {
                GatewayDevice = _client.GatewayDevice
            });
        }

        ApplyCachedValuesLocked();
    }

    private void ApplyCachedValuesLocked()
    {
        foreach (var cached in _deviceValues.Values)
        {
            var masterId = cached.Value.MasterDeviceId == 0 ? cached.Value.DeviceId : cached.Value.MasterDeviceId;
            _deviceMasters.FirstOrDefault(x => x.Id == masterId)?.SetValues(CloneDeviceValue(cached.Value));
        }
    }

    private bool UpsertValueLocked(DeviceValue value, long revision)
    {
        if (_deviceValues.TryGetValue(value.DeviceId, out var current) && current.Revision > revision) return false;
        var changed = !_deviceValues.TryGetValue(value.DeviceId, out current) || !DeviceValuesEqual(current.Value, value);
        _deviceValues[value.DeviceId] = new CachedDeviceValue(CloneDeviceValue(value), revision);
        return changed;
    }

    private void ClientDeviceUpdated(object? sender, DeviceValue value)
    {
        long revision;
        var clonedValue = CloneDeviceValue(value);
        lock (_stateLock)
        {
            if (_deviceValues.TryGetValue(clonedValue.DeviceId, out var current) && DeviceValuesEqual(current.Value, clonedValue)) return;
            revision = Interlocked.Increment(ref _stateRevision);
            UpsertValueLocked(clonedValue, revision);
            var masterId = clonedValue.MasterDeviceId == 0 ? clonedValue.DeviceId : clonedValue.MasterDeviceId;
            _deviceMasters.FirstOrDefault(x => x.Id == masterId)?.SetValues(clonedValue);
        }

        RaiseDeviceUpdated(clonedValue);
        RaiseStateChanged(new SessionStateChangedEventArgs(revision, TopologyChanged: false));
    }

    private static bool DeviceValuesEqual(DeviceValue left, DeviceValue right)
    {
        var leftValue = left.Value.Value;
        var rightValue = right.Value.Value;
        if (leftValue is HsvValue leftHsv && rightValue is HsvValue rightHsv)
        {
            return leftHsv.H == rightHsv.H && leftHsv.S == rightHsv.S && leftHsv.V == rightHsv.V;
        }

        return Equals(leftValue, rightValue);
    }

    private static DeviceValue CloneDeviceValue(DeviceValue value)
    {
        var current = value.Value.Value;
        var cloned = current switch
        {
            HsvValue hsv => new HsvValue { H = hsv.H, S = hsv.S, V = hsv.V },
            JToken token => token.DeepClone(),
            byte[] bytes => bytes.ToArray(),
            _ => current
        };
        return new DeviceValue
        {
            Counter = value.Counter,
            DeviceId = value.DeviceId,
            MasterDeviceId = value.MasterDeviceId,
            ValueTimestamp = value.ValueTimestamp,
            Value = new FuzzyValue(cloned)
        };
    }

    private async Task WaitForConnectionLossOrRefreshAsync(TaskCompletionSource connectionLost, CancellationToken cancellationToken)
    {
        var refreshDelay = Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_configuration.RefreshIntervalSeconds, 1, 3_600)), cancellationToken);
        var completed = await Task.WhenAny(refreshDelay, connectionLost.Task);
        if (completed == connectionLost.Task)
        {
            throw new IOException("The authenticated SmartFriends connection was lost.");
        }

        await refreshDelay;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var attempt = 0;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var connectionLost = NewSignal();
                Interlocked.Exchange(ref _connectionLost, connectionLost);
                try
                {
                    if (!await Open(stoppingToken)) throw new IOException("SmartFriends connection or login failed.");
                    attempt = 0;

                    while (!stoppingToken.IsCancellationRequested)
                    {
                        await WaitForConnectionLossOrRefreshAsync(connectionLost, stoppingToken);
                        await RefreshDevicesAsync(authoritative: false, stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "SmartFriends session failed; reconnecting.");
                }
                finally
                {
                    Interlocked.CompareExchange(ref _connectionLost, NewSignal(), connectionLost);
                    SetReady(false);
                    await _client.Close(CancellationToken.None);
                }

                if (!stoppingToken.IsCancellationRequested)
                {
                    var minimumSeconds = Math.Clamp(_configuration.ReconnectMinimumSeconds, 1, 3_600);
                    var maximumSeconds = Math.Clamp(_configuration.ReconnectMaximumSeconds, minimumSeconds, 3_600);
                    var minimum = TimeSpan.FromSeconds(minimumSeconds);
                    var maximum = TimeSpan.FromSeconds(maximumSeconds);
                    await Task.Delay(BackoffDelay.Get(attempt++, minimum, maximum), stoppingToken);
                }
            }
        }
        finally
        {
            SetReady(false);
            await _client.Close(CancellationToken.None);
        }
    }

    private void ClientConnectionStateChanged(object? sender, bool connected)
    {
        if (connected) return;

        Volatile.Read(ref _connectionLost).TrySetResult();
        SetReady(false);
    }

    private void SetReady(bool ready)
    {
        var previous = Interlocked.Exchange(ref _ready, ready ? 1 : 0) != 0;
        if (previous == ready) return;
        var generation = Interlocked.Increment(ref _commandSessionGeneration);
        _actuatorScheduler.SetConnection(generation, ready);

        // Readiness changes invalidate MQTT snapshots in flight even when device
        // values themselves have not changed.
        Interlocked.Increment(ref _stateRevision);

        var handlers = ReadinessChanged;
        if (handlers == null) return;
        foreach (EventHandler<bool> handler in handlers.GetInvocationList())
        {
            try { handler(this, ready); }
            catch (Exception exception) { _logger.LogError(exception, "Session readiness handler failed."); }
        }
    }

    private void RaiseDeviceUpdated(DeviceValue value)
    {
        var handlers = DeviceUpdated;
        if (handlers == null) return;
        foreach (EventHandler<DeviceValue> handler in handlers.GetInvocationList())
        {
            try { handler(this, value); }
            catch (Exception exception) { _logger.LogError(exception, "Session device update handler failed."); }
        }
    }

    private void RaiseStateChanged(SessionStateChangedEventArgs args)
    {
        var handlers = StateChanged;
        if (handlers == null) return;
        foreach (EventHandler<SessionStateChangedEventArgs> handler in handlers.GetInvocationList())
        {
            try { handler(this, args); }
            catch (Exception exception) { _logger.LogError(exception, "Session state handler failed."); }
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override void Dispose()
    {
        _client.DeviceUpdated -= ClientDeviceUpdated;
        _client.ConnectionStateChanged -= ClientConnectionStateChanged;
        _refreshSemaphore.Dispose();
        _actuatorScheduler.Dispose();
        _client.Dispose();
        base.Dispose();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        SetReady(false);
        await _actuatorScheduler.DisposeAsync();
    }

    private ActuatorCommandTransmissionResult CreateUnavailableResult(int id, ActuatorCommandOptions options, string error)
    {
        var now = _timeProvider.GetTimestamp();
        return new ActuatorCommandTransmissionResult(Guid.NewGuid(), id, options.CommandType,
            options.MovementGeneration, options.Priority, now, now,
            new ClientCommandTransmission(false, false, null, null, Error: error),
            TimeSpan.Zero, TimeSpan.Zero, null, ActuatorCommandOutcome.SessionInvalidated,
            _actuatorScheduler.QueueDepth, error);
    }
}

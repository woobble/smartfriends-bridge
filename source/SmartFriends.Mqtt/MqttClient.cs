using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using SmartFriends.Api.Helpers;
using SmartFriends.Api.JsonConvertes;
using SmartFriends.Api.Models;
using SmartFriends.Covers.Contracts;
using SmartFriends.Covers.Models;
using SmartFriends.Mqtt.Models;
using System.Globalization;
using System.Buffers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Security;
using System.Text;

namespace SmartFriends.Mqtt;

public sealed class MqttClient : IAsyncDisposable
{
    public const string DeviceMapFile = "deviceMap.json";
    public const string StateTopicManifestFile = "mqtt-state-topics.json";

    private static readonly JsonSerializerSettings SerializerSettings = new()
    {
        NullValueHandling = NullValueHandling.Ignore,
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        Converters = [new FuzzyValueConverter()]
    };
    private static readonly JsonSerializer Serializer = JsonSerializer.Create(SerializerSettings);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const string IdPrefix = "sf_";

    private readonly ILogger<MqttClient> _logger;
    private readonly MqttConfiguration _mqttConfig;
    private readonly TypeTemplateEngine _typeTemplateEngine;
    private readonly ITimedCoverService? _coverService;
    private readonly MqttClientFactory _mqttFactory = new();
    private readonly DeviceMap[] _deviceMap;
    private readonly string? _stateTopicManifestPath;
    private readonly HashSet<int> _authorizedDeviceIds = [];
    private readonly X509Certificate2Collection _mqttTrustChain = [];
    private readonly byte[]? _serverCertificatePin;
    private readonly string _configurationPath;
    private readonly SemaphoreSlim _publishSemaphore = new(1, 1);
    private readonly SemaphoreSlim _closeSemaphore = new(1, 1);
    private readonly object _lifecycleLock = new();
    private readonly HashSet<string> _knownStateTopics = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _publishedDiscoveryPayloads = new(StringComparer.Ordinal);

    private IMqttClient? _client;
    private CancellationTokenSource? _lifecycleCancellation;
    private Task? _lifecycleTask;
    private string _baseTopic;
    private long _latestStateRevision;
    private int _connected;
    private int _disposed;

    public Func<int, string?, string, Task<bool>>? RelayAction { get; set; }
    public bool IsConnected => Volatile.Read(ref _connected) != 0;

    public event EventHandler<bool>? ConnectionStateChanged;
    public event EventHandler? HomeAssistantBirthReceived;
    internal event EventHandler<Exception>? ConnectionAttemptFailed;

    public MqttClient(
        IOptions<MqttConfiguration> mqttConfig,
        ILogger<MqttClient> logger,
        TypeTemplateEngine templateEngine,
        ITimedCoverService? coverService = null)
    {
        _logger = logger;
        _mqttConfig = mqttConfig.Value;
        _typeTemplateEngine = templateEngine;
        _coverService = coverService;
        _baseTopic = _mqttConfig.BaseTopic.TrimEnd('/');
        _configurationPath = string.IsNullOrWhiteSpace(_mqttConfig.ConfigurationPath)
            ? _mqttConfig.DataPath
            : Path.GetFullPath(_mqttConfig.ConfigurationPath, AppContext.BaseDirectory);

        if (!_mqttConfig.Enabled)
        {
            _deviceMap = [];
            _stateTopicManifestPath = null;
            return;
        }

        if (string.IsNullOrWhiteSpace(_baseTopic) || _baseTopic.Contains('#') || _baseTopic.Contains('+'))
        {
            throw new InvalidOperationException("Mqtt:BaseTopic must be a non-empty MQTT topic prefix without wildcards.");
        }

        if (!string.IsNullOrWhiteSpace(_mqttConfig.DataPath)) Directory.CreateDirectory(_mqttConfig.DataPath);
        _deviceMap = LoadDeviceMap(Path.Combine(_configurationPath, DeviceMapFile));
        _authorizedDeviceIds.UnionWith(_deviceMap.Select(x => x.Id));
        _stateTopicManifestPath = Path.Combine(_mqttConfig.DataPath, StateTopicManifestFile);
        _knownStateTopics.UnionWith(LoadStateTopicManifest(_stateTopicManifestPath));
        _logger.LogInformation("Loaded {DeviceCount} devices to map.", _deviceMap.Length);

        if (_mqttConfig.UseSsl && !string.IsNullOrWhiteSpace(_mqttConfig.CertificateAuthorityPath))
        {
            var caPath = Path.GetFullPath(_mqttConfig.CertificateAuthorityPath, AppContext.BaseDirectory);
            try { _mqttTrustChain.Add(X509CertificateLoader.LoadCertificateFromFile(caPath)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
            {
                throw new InvalidOperationException($"Unable to load the configured MQTT certificate authority from '{caPath}'.", exception);
            }
        }

        if (_mqttConfig.UseSsl && !string.IsNullOrWhiteSpace(_mqttConfig.ServerCertificateSha256))
            _serverCertificatePin = ParseCertificatePin(_mqttConfig.ServerCertificateSha256);
    }

    private DeviceMap[] LoadDeviceMap(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                if (new FileInfo(path).Length > 1024 * 1024)
                    throw new InvalidDataException("deviceMap.json exceeds the 1 MiB configuration limit.");
                var maps = JsonConvert.DeserializeObject<DeviceMap[]>(File.ReadAllText(path)) ?? [];
                foreach (var map in maps)
                {
                    if (map == null) continue;
                    if (map.Id <= 0 || !IsValidTopicLevel(map.Type)
                        || (map.Class != null && !IsValidTopicLevel(map.Class)))
                    {
                        _logger.LogWarning("Ignored an MQTT device mapping with an invalid ID, type, or class.");
                        continue;
                    }

                    map.Parameters ??= new Dictionary<string, object>();
                }

                return maps
                    .Where(x => x != null && x.Id > 0 && IsValidTopicLevel(x.Type)
                        && (x.Class == null || IsValidTopicLevel(x.Class)))
                    .GroupBy(x => x.Id)
                    .Select(x => x.First())
                    .ToArray();
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Invalid deviceMap.json file.");
                return [];
            }
        }

        _logger.LogInformation("No MQTT device map was found at {Path}; MQTT device commands remain disabled until a map is configured.", path);
        return [];
    }

    public Task Start(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_mqttConfig.Enabled) return Task.CompletedTask;

        lock (_lifecycleLock)
        {
            if (_lifecycleTask != null) return Task.CompletedTask;
            _lifecycleCancellation = new CancellationTokenSource();
            _lifecycleTask = RunConnectionLoopAsync(_lifecycleCancellation.Token);
        }

        return Task.CompletedTask;
    }

    private async Task RunConnectionLoopAsync(CancellationToken cancellationToken)
    {
        var attempt = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                IMqttClient? client = null;
                Func<MqttClientConnectedEventArgs, Task>? connectedHandler = null;
                Func<MqttClientDisconnectedEventArgs, Task>? disconnectedHandler = null;
                Func<MqttApplicationMessageReceivedEventArgs, Task>? messageHandler = null;
                var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                try
                {
                    client = _mqttFactory.CreateMqttClient();
                    var currentClient = client;
                    connectedHandler = args =>
                    {
                        _logger.LogInformation("MQTT connected to {Server}:{Port} ({Reason}).", _mqttConfig.Server, _mqttConfig.Port, args.ConnectResult?.ResultCode);
                        return Task.CompletedTask;
                    };
                    disconnectedHandler = args =>
                    {
                        _logger.LogInformation("MQTT disconnected ({Reason}).", args.Reason);
                        disconnected.TrySetResult();
                        return Task.CompletedTask;
                    };
                    messageHandler = args => HandleMessageAsync(currentClient, args);

                    client.ConnectedAsync += connectedHandler;
                    client.DisconnectedAsync += disconnectedHandler;
                    client.ApplicationMessageReceivedAsync += messageHandler;
                    lock (_lifecycleLock) _client = client;

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_mqttConfig.ConnectionTimeoutSeconds, 1, 300)));
                    await client.ConnectAsync(ClientOptions().Build(), timeout.Token);
                    await SubscribeAsync(client, timeout.Token);
                    if (!client.IsConnected) throw new IOException("MQTT disconnected before topic subscriptions completed.");

                    // Finish any synchronization tied to the previous client before
                    // invalidating its discovery cache and exposing the new connection.
                    await _publishSemaphore.WaitAsync(timeout.Token);
                    try
                    {
                        _publishedDiscoveryPayloads.Clear();
                        SetConnected(true);
                    }
                    finally
                    {
                        _publishSemaphore.Release();
                    }

                    attempt = 0;
                    await disconnected.Task.WaitAsync(cancellationToken);
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        throw new IOException("MQTT broker closed the connection.");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "MQTT connection attempt failed.");
                    RaiseConnectionAttemptFailed(exception);
                }
                finally
                {
                    SetConnected(false);
                    if (client != null)
                    {
                        if (connectedHandler != null) client.ConnectedAsync -= connectedHandler;
                        if (disconnectedHandler != null) client.DisconnectedAsync -= disconnectedHandler;
                        if (messageHandler != null) client.ApplicationMessageReceivedAsync -= messageHandler;

                        if (client.IsConnected)
                        {
                            try
                            {
                                await client.DisconnectAsync(new MqttClientDisconnectOptions(), CancellationToken.None);
                            }
                            catch (Exception exception)
                            {
                                _logger.LogDebug(exception, "Failed to send MQTT DISCONNECT.");
                            }
                        }

                        client.Dispose();
                    }

                    lock (_lifecycleLock)
                    {
                        if (ReferenceEquals(_client, client)) _client = null;
                    }
                }

                if (!cancellationToken.IsCancellationRequested)
                {
                    var minimumSeconds = Math.Clamp(_mqttConfig.ReconnectMinimumSeconds, 1, 3_600);
                    var maximumSeconds = Math.Clamp(_mqttConfig.ReconnectMaximumSeconds, minimumSeconds, 3_600);
                    var minimum = TimeSpan.FromSeconds(minimumSeconds);
                    var maximum = TimeSpan.FromSeconds(maximumSeconds);
                    try
                    {
                        await Task.Delay(BackoffDelay.Get(attempt++, minimum, maximum), cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            SetConnected(false);
        }
    }

    internal MqttClientOptions CreateClientOptions() => ClientOptions().Build();

    private MqttClientOptionsBuilder ClientOptions()
    {
        var protocolVersion = !string.IsNullOrWhiteSpace(_mqttConfig.ProtocolVersion)
            && Enum.TryParse<MqttProtocolVersion>(_mqttConfig.ProtocolVersion, ignoreCase: true, out var result)
                ? result
                : MqttProtocolVersion.V500;

        var options = new MqttClientOptionsBuilder()
            .WithClientId($"smartfriends-bridge-{Guid.NewGuid():N}")
            .WithTcpServer(_mqttConfig.Server, _mqttConfig.Port)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(60))
            .WithProtocolVersion(protocolVersion)
            .WithWillTopic($"{_baseTopic}/bridge/state")
            .WithWillPayload("offline")
            .WithWillRetain(true)
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithTlsOptions(x =>
            {
                x.UseTls(_mqttConfig.UseSsl);
                if (!_mqttConfig.UseSsl) return;
                if (_mqttTrustChain.Count > 0) x.WithTrustChain(_mqttTrustChain);
                x.WithCertificateValidationHandler(ValidateServerCertificate);
            });

        if (!string.IsNullOrEmpty(_mqttConfig.User)) options = options.WithCredentials(_mqttConfig.User, _mqttConfig.Password);
        return options;
    }

    private bool ValidateServerCertificate(MqttClientCertificateValidationEventArgs args)
    {
        if (args.Certificate is not X509Certificate2 certificate)
        {
            _logger.LogError("MQTT TLS validation failed for {Server}: no X.509 server certificate was presented.", _mqttConfig.Server);
            return false;
        }

        if (args.SslPolicyErrors != SslPolicyErrors.None)
        {
            _logger.LogError("MQTT TLS validation failed for {Server}: {Errors}.", _mqttConfig.Server, args.SslPolicyErrors);
            return false;
        }

        if (_serverCertificatePin == null) return true;

        var actualPin = certificate.GetCertHash(HashAlgorithmName.SHA256);
        var matches = CryptographicOperations.FixedTimeEquals(_serverCertificatePin, actualPin);
        if (!matches)
            _logger.LogError("MQTT TLS validation failed for {Server}: the server certificate SHA-256 pin did not match.", _mqttConfig.Server);
        return matches;
    }

    private static byte[] ParseCertificatePin(string value)
    {
        var normalized = value.Replace(":", string.Empty, StringComparison.Ordinal).Trim();
        byte[] pin;
        try { pin = Convert.FromHexString(normalized); }
        catch (FormatException exception)
        {
            throw new InvalidOperationException("Mqtt:ServerCertificateSha256 must be a SHA-256 hex fingerprint.", exception);
        }

        if (pin.Length != 32)
            throw new InvalidOperationException("Mqtt:ServerCertificateSha256 must contain exactly 32 bytes of SHA-256 hex.");
        return pin;
    }

    private async Task SubscribeAsync(IMqttClient client, CancellationToken cancellationToken)
    {
        var protocolVersion = !string.IsNullOrWhiteSpace(_mqttConfig.ProtocolVersion)
            && Enum.TryParse<MqttProtocolVersion>(_mqttConfig.ProtocolVersion, ignoreCase: true, out var result)
                ? result
                : MqttProtocolVersion.V500;
        var birth = new MqttTopicFilterBuilder()
            .WithTopic("homeassistant/status")
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);

        if (protocolVersion == MqttProtocolVersion.V500)
        {
            birth.WithRetainAsPublished();
        }

        var options = _mqttFactory.CreateSubscribeOptionsBuilder().WithTopicFilter(birth.Build());
        var acceptActuatorCommands = protocolVersion == MqttProtocolVersion.V500 || _mqttConfig.AllowMqtt311ActuatorCommands;
        if (!acceptActuatorCommands && _authorizedDeviceIds.Count > 0)
            _logger.LogWarning("MQTT {ProtocolVersion} cannot distinguish live retained commands from fresh commands; actuator command subscriptions are disabled. Set Mqtt:AllowMqtt311ActuatorCommands=true to opt in despite this retained-command risk.", protocolVersion);
        var deviceIds = acceptActuatorCommands ? _authorizedDeviceIds.Order().ToArray() : Array.Empty<int>();
        foreach (var deviceId in deviceIds)
        {
            var commandRoot = new MqttTopicFilterBuilder()
                .WithTopic($"{_baseTopic}/{IdPrefix}{deviceId}/set")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
            var commandSubdevice = new MqttTopicFilterBuilder()
                .WithTopic($"{_baseTopic}/{IdPrefix}{deviceId}/+/set")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
            if (protocolVersion == MqttProtocolVersion.V500)
            {
                commandRoot.WithRetainAsPublished();
                commandSubdevice.WithRetainAsPublished();
            }

            options.WithTopicFilter(commandRoot.Build()).WithTopicFilter(commandSubdevice.Build());
        }

        var subscribeOptions = options.Build();
        await client.SubscribeAsync(subscribeOptions, cancellationToken);
    }

    public void MarkStateRevision(long revision)
    {
        while (true)
        {
            var current = Interlocked.Read(ref _latestStateRevision);
            if (revision <= current || Interlocked.CompareExchange(ref _latestStateRevision, revision, current) == current) return;
        }
    }

    public async Task<bool> SynchronizeAsync(
        IEnumerable<DeviceMaster> deviceMasters,
        long revision,
        bool includeDiscovery,
        CancellationToken cancellationToken = default,
        IReadOnlyList<TimedCoverSnapshot>? coverStates = null)
    {
        ArgumentNullException.ThrowIfNull(deviceMasters);
        await _publishSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (!IsCurrentRevision(revision)) return false;

            var previousStateTopics = _knownStateTopics.ToHashSet(StringComparer.Ordinal);
            var masters = deviceMasters.GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.First());
            var coverStatesById = (coverStates ?? _coverService?.GetStates() ?? [])
                .ToDictionary(x => x.DeviceId);
            _logger.LogDebug("Synchronizing MQTT state revision {Revision} for {MasterCount} device masters.", revision, masters.Count);
            var currentStateTopics = new HashSet<string>(StringComparer.Ordinal);
            var mappedIds = new HashSet<int>();

            foreach (var device in masters.Values.OrderBy(x => x.Id))
            {
                if (!IsCurrentRevision(revision)) return false;
                var map = _deviceMap.FirstOrDefault(x => x.Id == device.Id);
                if (map == null) continue;

                mappedIds.Add(map.Id);
                var deviceId = $"{IdPrefix}{device.Id}";
                var managedCover = _coverService?.IsManaged(device.Id) == true || IsTimedTrackingMap(map);
                var timedCover = _coverService?.IsTimedCover(device.Id) == true;
                if (managedCover && !timedCover)
                {
                    if (includeDiscovery)
                    {
                        if (!await PublishAsync(GetDiscoveryTopic(map, deviceId), [], "application/json", retain: true, revision, cancellationToken)) return false;
                        _publishedDiscoveryPayloads.Remove(GetDiscoveryTopic(map, deviceId));
                        if (!await PublishTimedCoverStateCoreAsync(UnknownCoverState(device.Id,
                            _coverService?.GetConfigurationError(device.Id) ?? "Timed cover is not available."), cancellationToken)) return false;
                    }
                    currentStateTopics.Add(TimedPositionTopic(deviceId));
                    currentStateTopics.Add(TimedStateTopic(deviceId));
                    currentStateTopics.Add(TimedAttributesTopic(deviceId));
                    continue;
                }

                coverStatesById.TryGetValue(device.Id, out var coverState);
                var registration = CreateRegistration(device, map, deviceId, timedCover);
                var discoveryTopic = GetDiscoveryTopic(map, deviceId);
                var discoveryPayload = registration.ToString(Formatting.None);
                if (includeDiscovery && (!_publishedDiscoveryPayloads.TryGetValue(discoveryTopic, out var priorPayload)
                    || !string.Equals(priorPayload, discoveryPayload, StringComparison.Ordinal)))
                {
                    if (!await PublishAsync(discoveryTopic, Encoding.UTF8.GetBytes(discoveryPayload), "application/json", retain: true, revision, cancellationToken)) return false;
                    _publishedDiscoveryPayloads[discoveryTopic] = discoveryPayload;
                }

                var attributesTopic = registration.Value<string>("json_attributes_topic")
                    ?? $"{_baseTopic}/{deviceId}";
                if (timedCover)
                {
                    var rootAttributesTopic = $"{_baseTopic}/{deviceId}";
                    currentStateTopics.Add(rootAttributesTopic);
                    if (!await PublishAsync(rootAttributesTopic, MakePayload(device), "application/json", retain: true, revision, cancellationToken)) return false;
                    currentStateTopics.Add(TimedAttributesTopic(deviceId));
                    currentStateTopics.Add(TimedPositionTopic(deviceId));
                    currentStateTopics.Add(TimedStateTopic(deviceId));
                    if (!await PublishTimedCoverStateCoreAsync(coverState ?? UnknownCoverState(device.Id, "Position is not known yet."), cancellationToken)) return false;
                }
                else if (!await PublishAsync(attributesTopic, MakePayload(device), "application/json", retain: true, revision, cancellationToken)) return false;

                var stateTopic = registration.Value<string>("state_topic")
                    ?? $"{_baseTopic}/{deviceId}/state";
                currentStateTopics.Add(stateTopic);
                if (!timedCover && !await PublishStateAsync(stateTopic, device.State, revision, cancellationToken)) return false;

                foreach (var subdevice in device.Devices.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    if (!IsValidTopicLevel(subdevice.Key))
                    {
                        _logger.LogWarning("Skipped a SmartFriends subdevice with an invalid MQTT topic component for mapped device {DeviceId}.", device.Id);
                        continue;
                    }

                    var subdeviceTopic = $"{_baseTopic}/{deviceId}/{subdevice.Key}";
                    currentStateTopics.Add(subdeviceTopic);
                    if (!await PublishStateAsync(subdeviceTopic, subdevice.Value.CurrentValue, revision, cancellationToken)) return false;
                }
            }

            if (includeDiscovery)
            {
                foreach (var map in _deviceMap.Where(x => !mappedIds.Contains(x.Id)))
                {
                    var deviceId = $"{IdPrefix}{map.Id}";
                    var discoveryTopic = GetDiscoveryTopic(map, deviceId);
                    if (!await PublishAsync(discoveryTopic, [], "application/json", retain: true, revision, cancellationToken)) return false;
                    _publishedDiscoveryPayloads.Remove(discoveryTopic);
                    if (!await PublishAsync($"{_baseTopic}/{deviceId}", [], "application/json", retain: true, revision, cancellationToken)) return false;
                    var stateTopic = $"{_baseTopic}/{deviceId}/state";
                    currentStateTopics.Add(stateTopic);
                    if (!await PublishAsync(stateTopic, [], "text/plain", retain: true, revision, cancellationToken)) return false;
                }

                foreach (var staleTopic in _knownStateTopics.Except(currentStateTopics).ToArray())
                {
                    if (!await PublishAsync(staleTopic, [], "text/plain", retain: true, revision, cancellationToken)) return false;
                }

                _knownStateTopics.Clear();
            }

            _knownStateTopics.UnionWith(currentStateTopics);
            if (!previousStateTopics.SetEquals(_knownStateTopics)) SaveStateTopicManifest();
            return IsCurrentRevision(revision);
        }
        finally
        {
            _publishSemaphore.Release();
        }
    }

    public async Task PublishTimedCoverStatesAsync(
        IReadOnlyList<TimedCoverSnapshot> coverStates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(coverStates);
        if (!IsConnected) return;

        await _publishSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (!IsConnected) return;
            foreach (var state in coverStates)
            {
                if (_coverService?.IsTimedCover(state.DeviceId) != true) continue;
                await PublishTimedCoverStateCoreAsync(state, cancellationToken);
            }
        }
        finally
        {
            _publishSemaphore.Release();
        }
    }

    private string[] LoadStateTopicManifest(string path)
    {
        if (!File.Exists(path)) return [];

        try
        {
            if (new FileInfo(path).Length > 1024 * 1024)
                throw new InvalidDataException("The MQTT state topic manifest exceeds the 1 MiB limit.");
            return (JsonConvert.DeserializeObject<string[]>(File.ReadAllText(path)) ?? [])
                .Where(topic => !string.IsNullOrWhiteSpace(topic)
                    && topic.StartsWith($"{_baseTopic}/", StringComparison.Ordinal)
                    && !topic.Contains('#')
                    && !topic.Contains('+')
                    && !string.Equals(topic, $"{_baseTopic}/bridge/state", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Unable to read the MQTT state topic manifest; stale topic cleanup starts empty.");
            return [];
        }
    }

    private void SaveStateTopicManifest()
    {
        if (_stateTopicManifestPath == null) return;

        var temporaryPath = $"{_stateTopicManifestPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonConvert.SerializeObject(_knownStateTopics.Order(StringComparer.Ordinal), Formatting.Indented));
            File.Move(temporaryPath, _stateTopicManifestPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private JObject CreateRegistration(DeviceMaster device, DeviceMap map, string deviceId, bool timedCover)
    {
        var name = $"{device.Room} {device.Name}".Trim();
        var payload = JObject.FromObject(new DeviceRegistration
        {
            CommandTopic = $"{_baseTopic}/{deviceId}/set",
            JsonAttributesTopic = $"{_baseTopic}/{deviceId}",
            StateTopic = $"{_baseTopic}/{deviceId}/state",
            Availability = new Availability { Topic = $"{_baseTopic}/bridge/state" },
            Device = new Device
            {
                Identifiers = [deviceId],
                Manufacturer = device.Manufacturer,
                Model = device.Model ?? device.Kind,
                Name = name,
                ViaDevice = device.GatewayDevice
            },
            DeviceClass = map.Class,
            UniqueId = $"{deviceId}_{map.Type}_{_mqttConfig.BaseTopic}"
        }, Serializer);

        if (timedCover)
        {
            payload["command_topic"] = $"{_baseTopic}/{deviceId}/rollingShutter/set";
            payload["state_topic"] = TimedStateTopic(deviceId);
            payload["position_topic"] = TimedPositionTopic(deviceId);
            payload["set_position_topic"] = $"{_baseTopic}/{deviceId}/position/set";
            payload["json_attributes_topic"] = TimedAttributesTopic(deviceId);
            payload["position_open"] = 100;
            payload["position_closed"] = 0;
            payload["payload_open"] = "Up";
            payload["payload_close"] = "Down";
            payload["payload_stop"] = "Stop";
            payload["state_open"] = "open";
            payload["state_opening"] = "opening";
            payload["state_closed"] = "closed";
            payload["state_closing"] = "closing";
            payload["state_stopped"] = "stopped";
            payload["optimistic"] = false;
            payload["qos"] = 1;
            payload["retain"] = false;
            _typeTemplateEngine.MergeTimedCoverOverrides(payload, map, deviceId);
        }
        else
        {
            _typeTemplateEngine.Merge(payload, map, deviceId);
        }
        return payload;
    }

    private async Task<bool> PublishTimedCoverStateCoreAsync(TimedCoverSnapshot state, CancellationToken cancellationToken)
    {
        if (!IsConnected) return false;
        var deviceId = $"{IdPrefix}{state.DeviceId}";
        byte[] positionPayload = state.Position == null
            ? []
            : Encoding.UTF8.GetBytes(Math.Round(state.Position.Value, 1, MidpointRounding.AwayFromZero)
                .ToString("0.0", CultureInfo.InvariantCulture));
        var statePayload = state.Motion switch
        {
            CoverMotionState.Opening => "opening",
            CoverMotionState.Closing => "closing",
            CoverMotionState.Open => "open",
            CoverMotionState.Closed => "closed",
            CoverMotionState.Stopped => "stopped",
            _ => "None"
        };
        var attributes = new JObject
        {
            ["position_tracking_mode"] = "timed",
            ["position_model"] = state.PositionModel,
            ["travel_coordinate_ambiguous"] = state.TravelCoordinateAmbiguous,
            ["position_confidence"] = ToSnakeCase(state.Confidence.ToString()),
            ["calibration_status"] = state.Diagnostic?.StartsWith("Endstop calibration", StringComparison.OrdinalIgnoreCase) == true
                ? "in_progress"
                : state.LastEndstopCalibration != null
                    ? "endstop_calibrated"
                    : state.TravelTimesConfigured ? "travel_times_configured" : "invalid_configuration",
            ["motion_uncertain"] = state.Motion == CoverMotionState.Uncertain || state.Confidence == CoverPositionConfidence.Uncertain,
            ["target_position"] = state.TargetPosition,
            ["last_position_correction"] = state.LastPositionCorrection,
            ["last_endstop_calibration"] = state.LastEndstopCalibration,
            ["command_dispatch_state"] = state.CommandDispatchState,
            ["command_queue_wait_ms"] = state.CommandQueueWaitMilliseconds,
            ["client_write_wait_ms"] = state.ClientWriteWaitMilliseconds,
            ["command_transmission_ms"] = state.CommandTransmissionMilliseconds,
            ["stop_deadline_lateness_ms"] = state.StopDeadlineLatenessMilliseconds,
            ["open_start_delay_ms"] = state.OpenStartDelayMilliseconds,
            ["close_start_delay_ms"] = state.CloseStartDelayMilliseconds,
            ["stop_delay_ms"] = state.StopDelayMilliseconds,
            ["diagnostic"] = state.Diagnostic,
            ["last_updated"] = state.LastUpdated
        };

        var client = GetConnectedClient();
        foreach (var message in new[]
        {
            new MqttApplicationMessage
            {
                Topic = TimedPositionTopic(deviceId), Retain = true,
                QualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce, PayloadSegment = positionPayload
            },
            new MqttApplicationMessage
            {
                Topic = TimedStateTopic(deviceId), Retain = true,
                QualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce,
                PayloadSegment = Encoding.UTF8.GetBytes(statePayload)
            },
            new MqttApplicationMessage
            {
                Topic = TimedAttributesTopic(deviceId), Retain = true,
                QualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce,
                ContentType = "application/json", PayloadSegment = Encoding.UTF8.GetBytes(attributes.ToString(Formatting.None))
            }
        })
        {
            await client.PublishAsync(message, cancellationToken);
        }
        return true;
    }

    private TimedCoverSnapshot UnknownCoverState(int deviceId, string diagnostic) =>
        new(deviceId, null, CoverMotionState.Unknown, CoverPositionConfidence.Unknown, null,
            TravelTimesConfigured: false, null, null, diagnostic, DateTimeOffset.UtcNow);

    private static bool IsTimedTrackingMap(DeviceMap map) =>
        map.PositionTracking is JObject tracking
        && string.Equals(tracking.Value<string>("Mode"), "Timed", StringComparison.OrdinalIgnoreCase);

    private string TimedPositionTopic(string deviceId) => $"{_baseTopic}/{deviceId}/timed/position";
    private string TimedStateTopic(string deviceId) => $"{_baseTopic}/{deviceId}/timed/state";
    private string TimedAttributesTopic(string deviceId) => $"{_baseTopic}/{deviceId}/timed/attributes";

    private static string ToSnakeCase(string value)
    {
        var result = new StringBuilder(value.Length + 4);
        foreach (var character in value)
        {
            if (char.IsUpper(character) && result.Length > 0) result.Append('_');
            result.Append(char.ToLowerInvariant(character));
        }
        return result.ToString();
    }

    private string GetDiscoveryTopic(DeviceMap map, string deviceId) =>
        $"homeassistant/{map.Type}/{deviceId}/{map.Class ?? map.Type}/config";

    private async Task<bool> PublishStateAsync(string topic, FuzzyValue? value, long revision, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Publishing mapped state to {Topic}.", topic);
        var payload = value?.Value == null ? [] : MakePayload(value);
        return await PublishAsync(topic, payload, "text/plain", retain: true, revision, cancellationToken);
    }

    private async Task<bool> PublishAsync(
        string topic,
        byte[] payload,
        string contentType,
        bool retain,
        long revision,
        CancellationToken cancellationToken)
    {
        if (!IsCurrentRevision(revision)) return false;
        var client = GetConnectedClient();
        var message = new MqttApplicationMessage
        {
            Topic = topic,
            ContentType = contentType,
            Retain = retain,
            QualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce,
            PayloadSegment = payload
        };

        try
        {
            await client.PublishAsync(message, cancellationToken);
            return IsCurrentRevision(revision);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Failed to publish MQTT topic {Topic}.", topic);
            throw;
        }
    }

    public async Task PublishAvailabilityAsync(bool online, CancellationToken cancellationToken = default)
    {
        if (!_mqttConfig.Enabled) return;
        if (!IsConnected)
        {
            if (online) throw new IOException("Cannot publish online availability while MQTT is disconnected.");
            return;
        }

        await _publishSemaphore.WaitAsync(cancellationToken);
        try
        {
            var client = GetConnectedClient();
            await client.PublishAsync(new MqttApplicationMessage
            {
                Topic = $"{_baseTopic}/bridge/state",
                Retain = true,
                QualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce,
                PayloadSegment = Encoding.UTF8.GetBytes(online ? "online" : "offline")
            }, cancellationToken);
        }
        finally
        {
            _publishSemaphore.Release();
        }
    }

    private async Task HandleMessageAsync(IMqttClient source, MqttApplicationMessageReceivedEventArgs args)
    {
        if (!ReferenceEquals(source, Volatile.Read(ref _client))) return;
        var topic = args.ApplicationMessage.Topic;
        if (topic.Length > 256)
        {
            _logger.LogWarning("Rejected MQTT message with an oversized topic.");
            return;
        }

        var payloadSequence = args.ApplicationMessage.Payload;
        if (payloadSequence.Length > 1024)
        {
            _logger.LogWarning("Rejected an oversized MQTT message on {Topic}.", topic);
            return;
        }
        var payloadBytes = payloadSequence.ToArray();

        if (string.Equals(topic, "homeassistant/status", StringComparison.Ordinal))
        {
            if (string.Equals(Encoding.UTF8.GetString(payloadBytes), "online", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Home Assistant published its online birth message.");
                RaiseHomeAssistantBirth();
            }
            return;
        }

        if (args.ApplicationMessage.Retain)
        {
            _logger.LogWarning("Rejected retained MQTT actuator command on {Topic}.", topic);
            return;
        }

        if (!TryParseCommandTopic(topic, out var deviceId, out var kind))
        {
            _logger.LogWarning("Rejected malformed MQTT actuator topic {Topic}.", topic);
            return;
        }

        if (!_authorizedDeviceIds.Contains(deviceId))
        {
            _logger.LogWarning("Rejected MQTT command for unconfigured device {DeviceId}.", deviceId);
            return;
        }

        if (payloadBytes.Length == 0 || payloadBytes.Length > 1024)
        {
            _logger.LogWarning("Rejected an empty or oversized MQTT command on {Topic}.", topic);
            return;
        }

        string payload;
        try
        {
            payload = StrictUtf8.GetString(payloadBytes);
        }
        catch (DecoderFallbackException)
        {
            _logger.LogWarning("Rejected a non-UTF8 MQTT command on {Topic}.", topic);
            return;
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            _logger.LogWarning("Rejected a blank MQTT command on {Topic}.", topic);
            return;
        }

        var relay = RelayAction;
        if (relay == null)
        {
            _logger.LogWarning("Rejected MQTT command because no SmartFriends command handler is available.");
            return;
        }

        try
        {
            if (!await relay(deviceId, kind, payload))
            {
                _logger.LogWarning("SmartFriends rejected MQTT command on {Topic}.", topic);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "SmartFriends command failed for MQTT topic {Topic}.", topic);
        }
    }

    private bool TryParseCommandTopic(string topic, out int deviceId, out string? kind)
    {
        deviceId = 0;
        kind = null;
        var prefix = $"{_baseTopic}/";
        if (!topic.StartsWith(prefix, StringComparison.Ordinal)) return false;

        var parts = topic[prefix.Length..].Split('/');
        if (parts.Length is not (2 or 3) || !string.Equals(parts[^1], "set", StringComparison.Ordinal)) return false;
        if (!parts[0].StartsWith(IdPrefix, StringComparison.Ordinal)
            || !int.TryParse(parts[0][IdPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out deviceId)
            || deviceId <= 0)
        {
            return false;
        }

        if (parts.Length == 3)
        {
            if (!IsValidTopicLevel(parts[1])) return false;
            kind = parts[1];
        }

        return true;
    }

    internal static bool IsValidTopicLevel(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 128
        && !value.Contains('/')
        && !value.Contains('+')
        && !value.Contains('#')
        && !value.Any(char.IsControl);

    private void SetConnected(bool connected)
    {
        var previous = Interlocked.Exchange(ref _connected, connected ? 1 : 0) != 0;
        if (previous == connected) return;

        var handlers = ConnectionStateChanged;
        if (handlers == null) return;
        foreach (EventHandler<bool> handler in handlers.GetInvocationList())
        {
            try { handler(this, connected); }
            catch (Exception exception) { _logger.LogError(exception, "MQTT connection state handler failed."); }
        }
    }

    private void RaiseHomeAssistantBirth()
    {
        var handlers = HomeAssistantBirthReceived;
        if (handlers == null) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
        {
            try { handler(this, EventArgs.Empty); }
            catch (Exception exception) { _logger.LogError(exception, "Home Assistant birth message handler failed."); }
        }
    }

    private void RaiseConnectionAttemptFailed(Exception exception)
    {
        var handlers = ConnectionAttemptFailed;
        if (handlers == null) return;
        foreach (EventHandler<Exception> handler in handlers.GetInvocationList())
        {
            try { handler(this, exception); }
            catch (Exception handlerException) { _logger.LogError(handlerException, "MQTT connection attempt failure handler failed."); }
        }
    }

    private bool IsCurrentRevision(long revision) =>
        IsConnected && revision >= Interlocked.Read(ref _latestStateRevision);

    private IMqttClient GetConnectedClient()
    {
        lock (_lifecycleLock)
        {
            if (_client?.IsConnected != true || !IsConnected) throw new IOException("MQTT broker is not connected.");
            return _client;
        }
    }

    private static byte[] MakePayload(object? input)
    {
        if (input is FuzzyValue fuzzy)
        {
            if (fuzzy.Value == null) return [];
            if (!fuzzy.ShouldSerialize)
            {
                return Encoding.UTF8.GetBytes(string.Format(CultureInfo.InvariantCulture, "{0}", fuzzy.Value));
            }
        }

        return Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(input, SerializerSettings));
    }

    public async Task Close(CancellationToken cancellationToken = default)
    {
        await _closeSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (IsConnected)
            {
                using var publishTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                publishTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                try { await PublishAvailabilityAsync(false, publishTimeout.Token); }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Failed to publish graceful MQTT offline availability.");
                }
            }

            Task? lifecycleTask;
            CancellationTokenSource? lifecycleCancellation;
            lock (_lifecycleLock)
            {
                lifecycleTask = _lifecycleTask;
                lifecycleCancellation = _lifecycleCancellation;
            }

            lifecycleCancellation?.Cancel();
            if (lifecycleTask != null)
            {
                try { await lifecycleTask.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (OperationCanceledException) when (lifecycleCancellation?.IsCancellationRequested == true) { }
                catch (TimeoutException)
                {
                    _logger.LogWarning("MQTT connection worker did not stop within the shutdown timeout.");
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "MQTT connection worker stopped with an error.");
                }
            }

            if (lifecycleTask == null || lifecycleTask.IsCompleted)
            {
                lock (_lifecycleLock)
                {
                    if (ReferenceEquals(_lifecycleTask, lifecycleTask))
                    {
                        _lifecycleTask = null;
                        _lifecycleCancellation = null;
                    }
                }

                lifecycleCancellation?.Dispose();
            }
        }
        finally
        {
            _closeSemaphore.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await Close();
        foreach (var certificate in _mqttTrustChain) certificate.Dispose();
        lock (_lifecycleLock)
        {
            if (_lifecycleTask == null) _publishSemaphore.Dispose();
        }
        foreach (var certificate in _mqttTrustChain) certificate.Dispose();
        _closeSemaphore.Dispose();
        GC.SuppressFinalize(this);
    }
}

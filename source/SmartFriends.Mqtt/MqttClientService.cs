using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartFriends.Api;
using SmartFriends.Api.JsonConvertes;
using SmartFriends.Covers.Contracts;
using SmartFriends.Mqtt.Models;
using System.Globalization;
using System.Threading.Channels;

namespace SmartFriends.Mqtt;

public sealed class MqttClientService : IHostedService, IAsyncDisposable
{
    private readonly ILogger<MqttClientService> _logger;
    private readonly Session _smartfriendsSession;
    private readonly MqttConfiguration _mqttConfig;
    private readonly MqttClient _mqttClient;
    private readonly ITimedCoverService? _timedCovers;
    private readonly Channel<byte> _signals = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false
    });
    private CancellationTokenSource? _stopping;
    private Task? _coordinatorTask;
    private int _fullSyncRequested;
    private int _stateSyncRequested;
    private int _timedCoverSyncRequested;
    private int _bridgeOnline;

    public MqttClientService(
        ILogger<MqttClientService> logger,
        Session smartfriendsSession,
        IOptions<MqttConfiguration> mqttConfig,
        MqttClient mqttClient,
        ITimedCoverService? timedCovers = null)
    {
        _logger = logger;
        _smartfriendsSession = smartfriendsSession;
        _mqttConfig = mqttConfig.Value;
        _mqttClient = mqttClient;
        _timedCovers = timedCovers;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_mqttConfig.Enabled) return;

        _logger.LogInformation("MQTT coordinator starting.");
        _mqttClient.RelayAction = ReplyActionRelay;
        _smartfriendsSession.ReadinessChanged += SessionReadinessChanged;
        _smartfriendsSession.StateChanged += SessionStateChanged;
        if (_timedCovers != null) _timedCovers.StateChanged += TimedCoverStateChanged;
        _mqttClient.ConnectionStateChanged += MqttConnectionStateChanged;
        _mqttClient.HomeAssistantBirthReceived += HomeAssistantBirthReceived;

        _stopping = new CancellationTokenSource();
        _coordinatorTask = RunCoordinatorAsync(_stopping.Token);
        try
        {
            await _mqttClient.Start(cancellationToken);
        }
        catch
        {
            await StopAsync(CancellationToken.None);
            throw;
        }

        if (_smartfriendsSession.Ready)
        {
            _mqttClient.MarkStateRevision(_smartfriendsSession.StateRevision);
            Signal(fullSync: true);
        }
        else
        {
            Signal(fullSync: false);
        }
    }

    private async Task RunCoordinatorAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var _ in _signals.Reader.ReadAllAsync(cancellationToken))
            {
                var includeDiscovery = Interlocked.Exchange(ref _fullSyncRequested, 0) != 0;
                var stateSyncRequested = Interlocked.Exchange(ref _stateSyncRequested, 0) != 0;
                var timedCoverSyncRequested = Interlocked.Exchange(ref _timedCoverSyncRequested, 0) != 0;
                if (!_mqttClient.IsConnected) continue;

                if (!_smartfriendsSession.Ready)
                {
                    if (includeDiscovery || stateSyncRequested || timedCoverSyncRequested)
                        await PublishTimedCoverStatesAsync(cancellationToken);
                    Interlocked.Exchange(ref _bridgeOnline, 0);
                    try
                    {
                        await _mqttClient.PublishAvailabilityAsync(online: false, cancellationToken);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        _logger.LogWarning(exception, "Failed to publish MQTT offline availability.");
                    }

                    continue;
                }

                if (Volatile.Read(ref _bridgeOnline) == 0) includeDiscovery = true;
                if (!includeDiscovery && !stateSyncRequested)
                {
                    if (timedCoverSyncRequested) await PublishTimedCoverStatesAsync(cancellationToken);
                    continue;
                }

                var revision = _smartfriendsSession.StateRevision;
                _mqttClient.MarkStateRevision(revision);
                try
                {
                    _logger.LogDebug("Synchronizing MQTT revision {Revision} with discovery {IncludeDiscovery}.", revision, includeDiscovery);
                    var completed = await _mqttClient.SynchronizeAsync(
                        _smartfriendsSession.GetDeviceMastersSnapshot(), revision, includeDiscovery, cancellationToken,
                        _timedCovers?.GetStates());
                    if (!completed)
                    {
                        _logger.LogDebug("MQTT synchronization for revision {Revision} was superseded.", revision);
                        if (includeDiscovery) Interlocked.Exchange(ref _fullSyncRequested, 1);
                        Signal(fullSync: false);
                        continue;
                    }

                    if (Volatile.Read(ref _bridgeOnline) == 0)
                    {
                        await _mqttClient.PublishAvailabilityAsync(online: true, cancellationToken);
                        Interlocked.Exchange(ref _bridgeOnline, 1);
                        _logger.LogDebug("Bridge availability published online after revision {Revision} synchronized.", revision);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "MQTT synchronization failed.");
                    Interlocked.Exchange(ref _fullSyncRequested, 1);
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                    Signal(fullSync: false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected during host shutdown.
        }
    }

    private void SessionReadinessChanged(object? sender, bool ready)
    {
        if (ready)
        {
            _mqttClient.MarkStateRevision(_smartfriendsSession.StateRevision);
            Signal(fullSync: true);
        }
        else
        {
            _mqttClient.MarkStateRevision(_smartfriendsSession.StateRevision);
            Interlocked.Exchange(ref _bridgeOnline, 0);
            Signal(fullSync: false);
        }
    }

    private void SessionStateChanged(object? sender, SessionStateChangedEventArgs state)
    {
        _mqttClient.MarkStateRevision(state.Revision);
        Signal(fullSync: state.TopologyChanged);
    }

    private void MqttConnectionStateChanged(object? sender, bool connected)
    {
        Interlocked.Exchange(ref _bridgeOnline, 0);
        if (connected)
        {
            _mqttClient.MarkStateRevision(_smartfriendsSession.StateRevision);
            Signal(fullSync: true);
        }
    }

    private void HomeAssistantBirthReceived(object? sender, EventArgs args)
    {
        Signal(fullSync: true);
    }

    private void TimedCoverStateChanged(object? sender, SmartFriends.Covers.Models.TimedCoverSnapshot state) =>
        Signal(fullSync: false, timedCoverOnly: true);

    private async Task PublishTimedCoverStatesAsync(CancellationToken cancellationToken)
    {
        if (_timedCovers == null) return;
        try
        {
            await _mqttClient.PublishTimedCoverStatesAsync(_timedCovers.GetStates(), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Timed cover state publication failed; retrying the latest snapshots.");
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            Signal(fullSync: false, timedCoverOnly: true);
        }
    }

    private void Signal(bool fullSync, bool timedCoverOnly = false)
    {
        if (fullSync) Interlocked.Exchange(ref _fullSyncRequested, 1);
        else if (timedCoverOnly) Interlocked.Exchange(ref _timedCoverSyncRequested, 1);
        else Interlocked.Exchange(ref _stateSyncRequested, 1);
        _signals.Writer.TryWrite(0);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_mqttConfig.Enabled) return;
        _logger.LogInformation("MQTT coordinator stopping.");

        _smartfriendsSession.ReadinessChanged -= SessionReadinessChanged;
        _smartfriendsSession.StateChanged -= SessionStateChanged;
        if (_timedCovers != null) _timedCovers.StateChanged -= TimedCoverStateChanged;
        _mqttClient.ConnectionStateChanged -= MqttConnectionStateChanged;
        _mqttClient.HomeAssistantBirthReceived -= HomeAssistantBirthReceived;
        _mqttClient.RelayAction = null;

        _signals.Writer.TryComplete();
        _stopping?.Cancel();
        if (_coordinatorTask != null)
        {
            try { await _coordinatorTask.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }

        await _mqttClient.Close(CancellationToken.None);
        _stopping?.Dispose();
        _stopping = null;
    }

    private async Task<bool> ReplyActionRelay(int deviceId, string? kind, string payload)
    {
        if (!_smartfriendsSession.Ready) return false;

        if (_timedCovers?.IsManaged(deviceId) == true)
            return await _timedCovers.HandleCommandAsync(deviceId, kind, payload);

        if (HsvValueConverter.TryParse(payload, out var hsvValue) && hsvValue != null)
        {
            return await _smartfriendsSession.SetDeviceValue(deviceId, kind, hsvValue);
        }
        if (int.TryParse(payload, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
        {
            return await _smartfriendsSession.SetDeviceValue(deviceId, kind, intValue);
        }
        if (bool.TryParse(payload, out var boolValue))
        {
            return await _smartfriendsSession.SetDeviceValue(deviceId, kind, boolValue);
        }

        return await _smartfriendsSession.SetDeviceValue(deviceId, kind, payload);
    }

    public async ValueTask DisposeAsync()
    {
        if (_mqttConfig.Enabled) await StopAsync(CancellationToken.None);
    }
}

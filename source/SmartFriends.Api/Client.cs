using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using SmartFriends.Api.Helpers;
using SmartFriends.Api.Interfaces;
using SmartFriends.Api.JsonConvertes;
using SmartFriends.Api.Models;
using SmartFriends.Api.Models.Commands;
using SmartFriends.Api.Protocol;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SmartFriends.Api;

public class Client : IClient, IAsyncDisposable
{
    private readonly SemaphoreSlim _openSemaphore = new(1, 1);
    private readonly SemaphoreSlim _requestSemaphore = new(1, 1);
    private readonly SemaphoreSlim _writeSemaphore = new(1, 1);
    private readonly object _stateLock = new();
    private readonly object _connectionTransitionLock = new();
    private readonly Configuration _configuration;
    private readonly ILogger _logger;
    private readonly Func<SslClientAuthenticationOptions>? _tlsOptionsFactory;
    private readonly ProtocolDiagnosticRecorder? _protocolDiagnostics;

    private TcpClient? _client;
    private SslStream? _stream;
    private GatewayInfo? _deviceInfo;
    private CancellationTokenSource? _connectionLifetime;
    private Task? _readerTask;
    private int _connected;
    private int _disposed;

    public bool Connected => Volatile.Read(ref _connected) != 0;

    public string? GatewayDevice
    {
        get
        {
            lock (_stateLock) return _deviceInfo?.Hardware;
        }
    }

    public event EventHandler<DeviceValue>? DeviceUpdated;
    public event EventHandler<Message>? MessageReceived;
    public event EventHandler<bool>? ConnectionStateChanged;

    public Client(Configuration configuration, ILogger logger, ProtocolDiagnosticRecorder? protocolDiagnostics = null)
        : this(configuration, logger, tlsOptionsFactory: null, protocolDiagnostics)
    {
    }

    internal Client(
        Configuration configuration,
        ILogger logger,
        Func<SslClientAuthenticationOptions>? tlsOptionsFactory,
        ProtocolDiagnosticRecorder? protocolDiagnostics = null)
    {
        _configuration = configuration;
        _logger = logger;
        _tlsOptionsFactory = tlsOptionsFactory;
        _protocolDiagnostics = protocolDiagnostics;
    }

    public async Task<bool> Open(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _openSemaphore.WaitAsync(cancellationToken);
        try
        {
            if (Connected) return true;
            await Close(cancellationToken);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_configuration.ConnectionTimeoutSeconds, 1, 300)));

            TcpClient? client = null;
            SslStream? stream = null;
            CancellationTokenSource? lifetime = null;
            try
            {
                _logger.LogInformation("Connecting to {Host}:{Port}", _configuration.Host, _configuration.Port);
                client = new TcpClient();
                await client.ConnectAsync(_configuration.Host, _configuration.Port, timeout.Token);

                stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                await AuthenticateAsync(stream, timeout.Token);

                lifetime = new CancellationTokenSource();
                lock (_stateLock)
                {
                    _client = client;
                    _stream = stream;
                    _connectionLifetime = lifetime;
                    _readerTask = ReadMessagesAsync(stream, lifetime.Token);
                }

                var gateway = await StartSession(timeout.Token);
                if (string.IsNullOrWhiteSpace(gateway?.SessionId))
                {
                    _logger.LogError("SmartFriends authentication failed.");
                    await Close(cancellationToken);
                    return false;
                }

                if (!SetConnected(true, stream, gateway))
                    throw new IOException("The SmartFriends connection closed during authentication.");

                _logger.LogInformation("Logged in to {GatewayDevice}", gateway.Hardware);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (stream == null || !CloseOwnedConnection(stream)) ReleaseConnection(stream, client, lifetime);
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Failed to establish an authenticated SmartFriends connection.");
                if (stream == null || !CloseOwnedConnection(stream)) ReleaseConnection(stream, client, lifetime);
                if (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return false;
                }

                return false;
            }
        }
        finally
        {
            _openSemaphore.Release();
        }
    }

    internal async Task AuthenticateAsync(SslStream stream, CancellationToken cancellationToken)
    {
        if (_tlsOptionsFactory != null)
        {
            await stream.AuthenticateAsClientAsync(_tlsOptionsFactory(), cancellationToken);
            return;
        }

        var caPath = string.IsNullOrWhiteSpace(_configuration.CertificateAuthorityPath)
            ? Path.Combine(AppContext.BaseDirectory, "CA.pem")
            : Path.GetFullPath(_configuration.CertificateAuthorityPath, AppContext.BaseDirectory);
        try
        {
            using var rootCertificate = X509CertificateLoader.LoadCertificateFromFile(caPath);
            var chainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck
            };
            chainPolicy.CustomTrustStore.Add(rootCertificate);

            var options = new SslClientAuthenticationOptions
            {
                TargetHost = _configuration.Host,
                EnabledSslProtocols = SslProtocols.Tls12,
                CertificateChainPolicy = chainPolicy
            };
            if (!string.IsNullOrWhiteSpace(_configuration.ServerCertificateSha256))
            {
                var expectedPin = ParseCertificatePin(_configuration.ServerCertificateSha256);
                options.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    if (errors != SslPolicyErrors.None)
                    {
                        _logger.LogError("SmartFriends TLS validation failed for {Host}: {Errors}.", _configuration.Host, errors);
                        return false;
                    }

                    if (certificate is not X509Certificate2 certificate2)
                    {
                        _logger.LogError("SmartFriends TLS validation failed for {Host}: the server did not present an X.509 certificate.", _configuration.Host);
                        return false;
                    }

                    var actualPin = certificate2.GetCertHash(HashAlgorithmName.SHA256);
                    var matches = CryptographicOperations.FixedTimeEquals(expectedPin, actualPin);
                    if (!matches)
                        _logger.LogError("SmartFriends TLS validation failed for {Host}: the server certificate SHA-256 pin did not match.", _configuration.Host);
                    return matches;
                };
            }

            await stream.AuthenticateAsClientAsync(options, cancellationToken);
        }
        catch (AuthenticationException exception)
        {
            _logger.LogError(exception,
                "SmartFriends TLS certificate validation failed for {Host}. Check the hostname, trusted CA file {CaPath}, certificate validity, and optional SHA-256 pin.",
                _configuration.Host, caPath);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            _logger.LogError(exception, "Unable to load the SmartFriends trusted CA certificate from {CaPath}.", caPath);
            throw;
        }
    }

    private static byte[] ParseCertificatePin(string value)
    {
        var normalized = value.Replace(":", string.Empty, StringComparison.Ordinal).Trim();
        byte[] pin;
        try { pin = Convert.FromHexString(normalized); }
        catch (FormatException exception)
        {
            throw new InvalidOperationException("SmartFriends:ServerCertificateSha256 must be a SHA-256 hex fingerprint.", exception);
        }

        if (pin.Length != 32)
            throw new InvalidOperationException("SmartFriends:ServerCertificateSha256 must contain exactly 32 bytes of SHA-256 hex.");
        return pin;
    }

    private async Task<GatewayInfo?> StartSession(CancellationToken cancellationToken)
    {
        SaltInfo? salt = null;
        await SendAndReceiveCommand<SaltInfo>(new Hello(_configuration.Username), value => salt = value,
            timeout: Math.Clamp(_configuration.ResponseTimeoutMilliseconds, 1, 300_000), cancellationToken: cancellationToken);
        if (salt == null)
        {
            _logger.LogError("SmartFriends did not return a login salt.");
            return null;
        }

        var digest = LoginHelper.CalculateDigest(_configuration.Password, salt);
        GatewayInfo? gateway = null;
        await SendAndReceiveCommand<GatewayInfo>(
            new Login(_configuration.Username, digest, _configuration.CSymbol + _configuration.CSymbolAddon,
                _configuration.ShcVersion, _configuration.ShApiVersion),
            value => gateway = value,
            timeout: Math.Clamp(_configuration.ResponseTimeoutMilliseconds, 1, 300_000),
            cancellationToken: cancellationToken);
        return gateway;
    }

    public async Task Close(CancellationToken cancellationToken = default)
    {
        var connection = DetachConnection();
        ReleaseConnection(connection.Stream, connection.Client, connection.Lifetime);
        if (connection.ReaderTask == null || Task.CurrentId == connection.ReaderTask.Id) return;

        try
        {
            await connection.ReaderTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The reader is canceled as part of connection disposal.
        }
        catch (TimeoutException)
        {
            _logger.LogDebug("SmartFriends reader did not stop within the shutdown timeout.");
        }
    }

    public Task SendAndReceiveCommand<T>(
        CommandBase command,
        Action<T?> action,
        int timeout = 2500,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return SendAndReceiveCommand<T>(command, value =>
        {
            action(value);
            return Task.CompletedTask;
        }, timeout, cancellationToken);
    }

    public async Task SendAndReceiveCommand<T>(
        CommandBase command,
        Func<T?, Task> action,
        int timeout = 2500,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(action);
        if (timeout <= 0) throw new ArgumentOutOfRangeException(nameof(timeout));

        await _requestSemaphore.WaitAsync(cancellationToken);
        try
        {
            var (stream, lifetimeToken) = GetConnection();
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeToken);
            operation.CancelAfter(timeout);

            var response = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<Message>? handler = null;
            handler = (_, message) =>
            {
                try
                {
                    if (message.ResponseCode == -1 || command.IsReponse(message))
                    {
                        response.TrySetResult(message);
                    }
                }
                catch (Exception exception)
                {
                    response.TrySetException(exception);
                }
            };

            MessageReceived += handler;
            try
            {
                Message result;
                try
                {
                    await SendCommandCore(command, operation.Token, closeOnCancellation: false);
                    result = await response.Task.WaitAsync(operation.Token);
                }
                catch (OperationCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        CloseOwnedConnection(stream);
                        throw;
                    }

                    if (lifetimeToken.IsCancellationRequested)
                    {
                        throw new IOException("The SmartFriends connection closed while waiting for a response.");
                    }

                    CloseOwnedConnection(stream);
                    throw new TimeoutException($"Timed out waiting for the {command.Command} response.");
                }

                if (result.ResponseCode == -1)
                {
                    throw new IOException($"SmartFriends rejected {command.Command}: {result.Response["errorCode"]}");
                }

                var value = typeof(T) == typeof(Message)
                    ? (T)(object)result
                    : result.Response.ToObject<T>();
                await action(value);
            }
            finally
            {
                MessageReceived -= handler;
            }
        }
        finally
        {
            _requestSemaphore.Release();
        }
    }

    public async Task SendCommand(CommandBase command, CancellationToken cancellationToken = default)
    {
        await SendCommandCore(command, cancellationToken, closeOnCancellation: true);
    }

    public async Task<ClientCommandTransmission> SendCommandWithTiming(
        CommandBase command,
        TimeProvider timeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(timeProvider);
        SslStream stream;
        CancellationToken lifetimeToken;
        try
        {
            (stream, lifetimeToken) = GetConnection();
            if (!command.SkipEnsure && !Connected)
                return new ClientCommandTransmission(false, false, null, null, Error: "SmartFriends session is not authenticated.");
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            return new ClientCommandTransmission(false, false, null, null, Error: exception.Message);
        }

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeToken);
        lock (_stateLock) command.SessionId = _deviceInfo?.SessionId;
        var json = Serialize(command);
        _logger.LogDebug("Sending SmartFriends actuator command {CommandName}.", command.Command);

        await _writeSemaphore.WaitAsync(operation.Token);
        var writeStart = timeProvider.GetTimestamp();
        try
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(json), operation.Token);
            await stream.FlushAsync(operation.Token);
            return new ClientCommandTransmission(true, true, writeStart, timeProvider.GetTimestamp());
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
        {
            _logger.LogWarning(exception, "SmartFriends actuator command transmission failed.");
            CloseOwnedConnection(stream);
            return new ClientCommandTransmission(true, false, writeStart, timeProvider.GetTimestamp(), true, exception.Message);
        }
        catch (OperationCanceledException exception)
        {
            CloseOwnedConnection(stream);
            return new ClientCommandTransmission(true, false, writeStart, timeProvider.GetTimestamp(), true, exception.Message);
        }
        finally
        {
            _writeSemaphore.Release();
        }
    }

    private async Task SendCommandCore(CommandBase command, CancellationToken cancellationToken, bool closeOnCancellation)
    {
        ArgumentNullException.ThrowIfNull(command);
        var (stream, lifetimeToken) = GetConnection();
        if (!command.SkipEnsure && !Connected)
        {
            throw new IOException("The SmartFriends session is not authenticated.");
        }

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeToken);
        lock (_stateLock) command.SessionId = _deviceInfo?.SessionId;
        var json = Serialize(command);
        _logger.LogDebug("Sending SmartFriends command {CommandName}.", command.Command);

        await _writeSemaphore.WaitAsync(operation.Token);
        try
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(json), operation.Token);
            await stream.FlushAsync(operation.Token);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
        {
            _logger.LogWarning(exception, "SmartFriends command transmission failed.");
            CloseOwnedConnection(stream);
            throw;
        }
        catch (OperationCanceledException) when (closeOnCancellation)
        {
            CloseOwnedConnection(stream);
            throw;
        }
        finally
        {
            _writeSemaphore.Release();
        }
    }

    private async Task ReadMessagesAsync(SslStream stream, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var frame in SmartFriendsMessageReader.ReadFramesAsync(stream, cancellationToken))
            {
                var message = Deserialize<Message>(frame);
                if (message == null)
                {
                    _logger.LogWarning("Received a malformed SmartFriends JSON frame; the frame was discarded.");
                    continue;
                }
                if (message.Response is null)
                {
                    _logger.LogWarning("Received a SmartFriends protocol message without an object response; the frame was discarded.");
                    continue;
                }

                try
                {
                    HandleMessage(message);
                }
                catch (Exception exception) when (exception is JsonException or FormatException or InvalidCastException or ArgumentException)
                {
                    _logger.LogWarning(exception, "Discarded a malformed SmartFriends protocol message without closing the connection.");
                }
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("SmartFriends closed the connection.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected when the session is closed or replaced.
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "SmartFriends message reader stopped.");
        }
        finally
        {
            CloseOwnedConnection(stream);
        }
    }

    private void HandleMessage(Message message)
    {
        _protocolDiagnostics?.Record(message);

        if (message.ResponseCode == 5) return;

        if (message.ResponseCode == -1)
        {
            _logger.LogError("SmartFriends error code: {ErrorCode}", message.Response["errorCode"]);
            RaiseMessageReceived(message);
            return;
        }

        switch (message.ResponseMessage)
        {
            case "newDeviceValue":
                var deviceValue = message.Response.ToObject<DeviceValue>();
                if (deviceValue == null || deviceValue.DeviceId <= 0 || deviceValue.MasterDeviceId < 0 || deviceValue.Value == null)
                {
                    _logger.LogWarning("Discarded a malformed SmartFriends device value with invalid identifiers or value shape.");
                    break;
                }

                if (deviceValue.Value.Value is HsvValue hsv
                    && (hsv.H is < 0 or > 360 || hsv.S is < 0 or > 100 || hsv.V is < 0 or > 100))
                {
                    _logger.LogWarning("Discarded a malformed SmartFriends HSV device value.");
                    break;
                }

                RaiseDeviceUpdated(deviceValue);
                break;
            case "newSwitchingSequenceInfo":
                _logger.LogInformation("Received switch sequence info {SequenceId}, next activation {Time}",
                    message.Response["switchingSequenceID"], message.Response["nextActivationTime"]);
                break;
            case "newSwitchingSequenceStatus":
                _logger.LogInformation("Received switch sequence {SequenceId}, status {Status}",
                    message.Response["switchingSequenceID"], message.Response["status"]);
                break;
            case "newDeviceInfo":
                _logger.LogInformation("Received a SmartFriends device information update.");
                break;
            default:
                RaiseMessageReceived(message);
                break;
        }
    }

    private void RaiseDeviceUpdated(DeviceValue value)
    {
        var handlers = DeviceUpdated;
        if (handlers == null) return;

        foreach (EventHandler<DeviceValue> handler in handlers.GetInvocationList())
        {
            try { handler(this, value); }
            catch (Exception exception) { _logger.LogError(exception, "Device update handler failed."); }
        }
    }

    private void RaiseMessageReceived(Message message)
    {
        var handlers = MessageReceived;
        if (handlers == null) return;

        foreach (EventHandler<Message> handler in handlers.GetInvocationList())
        {
            try { handler(this, message); }
            catch (Exception exception) { _logger.LogError(exception, "Message handler failed."); }
        }
    }

    internal T? Deserialize<T>(string input)
    {
        try
        {
            return JsonConvert.DeserializeObject<T>(input, new JsonSerializerSettings
            {
                TypeNameHandling = TypeNameHandling.None,
                MaxDepth = 64,
                Converters = [new BooleanNumberConverter(), new TextOptionArrayConverter(), new HasHsvValueConverter(), new HsvValueConverter()]
            });
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Unable to parse a SmartFriends protocol message.");
            return default;
        }
    }

    private static string Serialize(object input) => JsonConvert.SerializeObject(input) + "\n";

    private (SslStream Stream, CancellationToken LifetimeToken) GetConnection()
    {
        lock (_stateLock)
        {
            if (_stream == null || _connectionLifetime == null)
            {
                throw new IOException("The SmartFriends TCP/TLS connection is not open.");
            }

            return (_stream, _connectionLifetime.Token);
        }
    }

    private (SslStream? Stream, TcpClient? Client, CancellationTokenSource? Lifetime, Task? ReaderTask) DetachConnection()
    {
        EventHandler<bool>? handlers;
        (SslStream? Stream, TcpClient? Client, CancellationTokenSource? Lifetime, Task? ReaderTask) connection;
        lock (_connectionTransitionLock)
        {
            lock (_stateLock)
            {
                connection = DetachConnectionLocked();
                handlers = SetConnectedLocked(false);
            }

            RaiseConnectionStateChanged(handlers, connected: false);
        }

        return connection;
    }

    private (SslStream? Stream, TcpClient? Client, CancellationTokenSource? Lifetime, Task? ReaderTask) DetachConnectionLocked()
    {
        var connection = (_stream, _client, _connectionLifetime, _readerTask);
        _stream = null;
        _client = null;
        _connectionLifetime = null;
        _readerTask = null;
        _deviceInfo = null;
        return connection;
    }

    private bool CloseOwnedConnection(SslStream stream)
    {
        EventHandler<bool>? handlers;
        (SslStream? Stream, TcpClient? Client, CancellationTokenSource? Lifetime, Task? ReaderTask) connection;
        lock (_connectionTransitionLock)
        {
            lock (_stateLock)
            {
                if (!ReferenceEquals(_stream, stream)) return false;
                connection = DetachConnectionLocked();
                handlers = SetConnectedLocked(false);
            }

            RaiseConnectionStateChanged(handlers, connected: false);
        }

        ReleaseConnection(connection.Stream, connection.Client, connection.Lifetime);
        return true;
    }

    private void ReleaseConnection(SslStream? stream, TcpClient? client, CancellationTokenSource? lifetime)
    {
        try { lifetime?.Cancel(); }
        catch (ObjectDisposedException) { }
        try { stream?.Dispose(); }
        catch (Exception exception) { _logger.LogDebug(exception, "Error disposing SmartFriends TLS stream."); }
        try { client?.Dispose(); }
        catch (Exception exception) { _logger.LogDebug(exception, "Error disposing SmartFriends TCP client."); }
        try { lifetime?.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private bool SetConnected(bool connected, SslStream owner, GatewayInfo gateway)
    {
        EventHandler<bool>? handlers;
        lock (_connectionTransitionLock)
        {
            lock (_stateLock)
            {
                if (!ReferenceEquals(_stream, owner) || _connectionLifetime?.IsCancellationRequested != false) return false;
                _deviceInfo = gateway;
                handlers = SetConnectedLocked(connected);
            }

            RaiseConnectionStateChanged(handlers, connected);
        }

        return true;
    }

    private EventHandler<bool>? SetConnectedLocked(bool connected)
    {
        var previous = Interlocked.Exchange(ref _connected, connected ? 1 : 0) != 0;
        return previous == connected ? null : ConnectionStateChanged;
    }

    private void RaiseConnectionStateChanged(EventHandler<bool>? handlers, bool connected)
    {
        if (handlers == null) return;
        foreach (EventHandler<bool> handler in handlers.GetInvocationList())
        {
            try { handler(this, connected); }
            catch (Exception exception) { _logger.LogError(exception, "Connection state handler failed."); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var connection = DetachConnection();
        ReleaseConnection(connection.Stream, connection.Client, connection.Lifetime);
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await Close();
        _openSemaphore.Dispose();
        _requestSemaphore.Dispose();
        _writeSemaphore.Dispose();
        GC.SuppressFinalize(this);
    }
}

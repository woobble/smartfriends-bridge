using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using SmartFriends.Api.Models;
using SmartFriends.Api.Models.Commands;
using Xunit;

namespace SmartFriends.Api.Tests;

public sealed class SmartFriendsClientIntegrationTests
{
    [Fact]
    public void Deserialize_IgnoresUnexpectedClrTypeMetadata()
    {
        DeserializationProbeMessage.Instances = 0;
        var typeName = typeof(DeserializationProbeMessage).AssemblyQualifiedName;
        var json = $$"""{"$type":"{{typeName}}","response":{"value":"safe"},"responseCode":0}""";
        var client = new Client(new Configuration(), NullLogger<Client>.Instance);

        var message = client.Deserialize<Message>(json);

        Assert.Equal(0, DeserializationProbeMessage.Instances);
        Assert.Equal(typeof(Message), message?.GetType());
        Assert.Equal("safe", message?.Response.Value<string>("value"));
    }

    [Fact]
    public async Task Client_ConnectionFailureReturnsOffline()
    {
        await using var client = new Client(new Configuration
        {
            Host = IPAddress.Loopback.ToString(),
            Port = 0,
            ConnectionTimeoutSeconds = 1
        }, NullLogger<Client>.Instance);

        Assert.False(await client.Open(TestContext.Current.CancellationToken));
        Assert.False(client.Connected);
    }

    [Fact]
    public async Task Client_AuthenticatesHandlesPushAndResponseAndDetectsEof()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var server = await SmartFriendsTestServer.StartAsync();
        var releaseServer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = server.RunAsync(async (stream, token) =>
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var hello = JObject.Parse((await reader.ReadLineAsync(token))!);
            Assert.Equal("helo", hello.Value<string>("command"));
            Assert.Equal("TestUser", hello.Value<string>("username"));
            await WriteFrameAsync(stream, """
                {"response":{"salt":"AQID","sessionSalt":"BAUG"},"responseCode":0}
                """, token, fragmentSize: 1);

            var login = JObject.Parse((await reader.ReadLineAsync(token))!);
            Assert.Equal("login", login.Value<string>("command"));
            Assert.Equal("TestUser", login.Value<string>("username"));
            Assert.False(string.IsNullOrWhiteSpace(login.Value<string>("digest")));
            await WriteFrameAsync(stream, """
                {"response":{"sessionID":"session-1","hardware":"Grüße Gateway"},"responseCode":0}
                """, token, fragmentSize: 2);

            var refresh = JObject.Parse((await reader.ReadLineAsync(token))!);
            Assert.Equal("getAllNewInfos", refresh.Value<string>("command"));
            Assert.Equal("session-1", refresh.Value<string>("sessionID"));

            var push = """
                {"response":{"deviceID":100,"MasterDeviceID":100,"value":1},"responseCode":0,"responseMessage":"newDeviceValue"}
                """;
            var response = """
                {"response":{"currentTimestamp":11},"responseCode":0}
                """;
            var malformed = """
                {"response":null,"responseCode":-1}
                """;
            var malformedDeviceValue = """
                {"response":{"value":1},"responseCode":0,"responseMessage":"newDeviceValue"}
                """;
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"not json\n{malformed}\n{malformedDeviceValue}\n{push}\n{response}\n"), token);
            var secondRefresh = JObject.Parse((await reader.ReadLineAsync(token))!);
            Assert.Equal("getAllNewInfos", secondRefresh.Value<string>("command"));
            Assert.Equal("session-1", secondRefresh.Value<string>("sessionID"));
            await WriteFrameAsync(stream, """
                {"response":{"currentTimestamp":12},"responseCode":0}
                """, token);
            await releaseServer.Task.WaitAsync(token);
        });

        var diagnostics = new ProtocolDiagnosticRecorder(enabled: true);
        await using var client = CreateClient(server.Port, diagnostics);
        var pushReceived = new TaskCompletionSource<DeviceValue>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DeviceUpdated += (_, value) => pushReceived.TrySetResult(value);
        client.ConnectionStateChanged += (_, connected) =>
        {
            if (!connected) disconnected.TrySetResult();
        };

        Assert.True(await client.Open(cancellationToken));
        Assert.True(client.Connected);
        Assert.Equal("Grüße Gateway", client.GatewayDevice);

        Message? firstRefreshResponse = null;
        Message? secondRefreshResponse = null;
        var firstRefresh = client.SendAndReceiveCommand<Message>(new GetAllNewInfos(), value => firstRefreshResponse = value,
            timeout: 2_000, cancellationToken);
        var secondRefresh = client.SendAndReceiveCommand<Message>(new GetAllNewInfos(), value => secondRefreshResponse = value,
            timeout: 2_000, cancellationToken);
        await Task.WhenAll(firstRefresh, secondRefresh);
        Assert.Equal(11, firstRefreshResponse?.Response.Value<long>("currentTimestamp"));
        Assert.Equal(12, secondRefreshResponse?.Response.Value<long>("currentTimestamp"));
        var update = await pushReceived.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        Assert.Equal(100, update.DeviceId);
        Assert.Equal(1L, update.Value.Value);
        Assert.Contains(diagnostics.GetSnapshot().Events, item => item.MessageType == "newDeviceValue" && item.DeviceAlias != "100");

        releaseServer.TrySetResult();
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        Assert.False(client.Connected);
        Assert.Null(client.GatewayDevice);
        await Assert.ThrowsAsync<IOException>(() => client.SendCommand(new KeepAlive(), cancellationToken));
        await serverTask;
    }

    [Fact]
    public async Task Client_AuthenticationRejectionLeavesConnectionClosed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var server = await SmartFriendsTestServer.StartAsync();
        var serverTask = server.RunAsync(async (stream, token) =>
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            _ = await reader.ReadLineAsync(token);
            await WriteFrameAsync(stream, """
                {"response":{"salt":"AQID","sessionSalt":"BAUG"},"responseCode":0}
                """, token);
            _ = await reader.ReadLineAsync(token);
            await WriteFrameAsync(stream, """
                {"response":{"errorCode":"invalidLogin"},"responseCode":-1}
                """, token);
        });

        await using var client = CreateClient(server.Port);

        Assert.False(await client.Open(cancellationToken));
        Assert.False(client.Connected);
        await serverTask;
    }

    [Fact]
    public async Task Client_ResponseTimeoutClosesAmbiguousConnection()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var server = await SmartFriendsTestServer.StartAsync();
        var releaseLateResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = server.RunAsync(async (stream, token) =>
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            await CompleteLoginAsync(stream, reader, token);
            var timedOutRequest = JObject.Parse((await reader.ReadLineAsync(token))!);
            Assert.Equal("getAllNewInfos", timedOutRequest.Value<string>("command"));
            await releaseLateResponse.Task.WaitAsync(token);
            try
            {
                await WriteFrameAsync(stream, """
                    {"response":{"currentTimestamp":15},"responseCode":0}
                    """, token);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
            {
                // The client must discard a connection after an ambiguous timeout.
            }
        });

        await using var client = CreateClient(server.Port);
        var disconnected = NewSignal();
        client.ConnectionStateChanged += (_, connected) =>
        {
            if (!connected) disconnected.TrySetResult();
        };
        Assert.True(await client.Open(cancellationToken));

        await Assert.ThrowsAsync<TimeoutException>(() => client.SendAndReceiveCommand<Message>(
            new GetAllNewInfos(), _ => { }, timeout: 500, cancellationToken));
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        Assert.False(client.Connected);
        await Assert.ThrowsAsync<IOException>(() => client.SendAndReceiveCommand<Message>(
            new GetAllNewInfos(), _ => { }, timeout: 2_000, cancellationToken));

        releaseLateResponse.TrySetResult();
        await serverTask;
    }

    private static Client CreateClient(int port, ProtocolDiagnosticRecorder? diagnostics = null) => new(
        new Configuration
        {
            Host = "localhost",
            Port = port,
            Username = "TestUser",
            Password = "secret",
            ConnectionTimeoutSeconds = 3,
            ResponseTimeoutMilliseconds = 1_000
        },
        NullLogger<Client>.Instance,
        () => new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls12,
            RemoteCertificateValidationCallback = (_, _, _, _) => true
        },
        diagnostics);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task CompleteLoginAsync(Stream stream, StreamReader reader, CancellationToken cancellationToken)
    {
        _ = await reader.ReadLineAsync(cancellationToken);
        await WriteFrameAsync(stream, """
            {"response":{"salt":"AQID","sessionSalt":"BAUG"},"responseCode":0}
            """, cancellationToken);
        _ = await reader.ReadLineAsync(cancellationToken);
        await WriteFrameAsync(stream, """
            {"response":{"sessionID":"session-1","hardware":"Test Gateway"},"responseCode":0}
            """, cancellationToken);
    }

    private static async Task WriteFrameAsync(Stream stream, string frame, CancellationToken cancellationToken, int fragmentSize = int.MaxValue)
    {
        var bytes = Encoding.UTF8.GetBytes(frame + "\n");
        for (var offset = 0; offset < bytes.Length; offset += fragmentSize)
        {
            var length = Math.Min(fragmentSize, bytes.Length - offset);
            await stream.WriteAsync(bytes.AsMemory(offset, length), cancellationToken);
        }

        await stream.FlushAsync(cancellationToken);
    }

    private sealed class SmartFriendsTestServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly CancellationTokenSource _stopping = new();
        private Task? _serverTask;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        private SmartFriendsTestServer(TcpListener listener, X509Certificate2 certificate)
        {
            _listener = listener;
            _certificate = certificate;
        }

        public static Task<SmartFriendsTestServer> StartAsync()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var subjectAlternativeNames = new SubjectAlternativeNameBuilder();
            subjectAlternativeNames.AddDnsName("localhost");
            request.CertificateExtensions.Add(subjectAlternativeNames.Build());
            var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return Task.FromResult(new SmartFriendsTestServer(listener, certificate));
        }

        public Task RunAsync(Func<SslStream, CancellationToken, Task> handler)
        {
            _serverTask = RunCoreAsync(handler, _stopping.Token);
            return _serverTask;
        }

        private async Task RunCoreAsync(Func<SslStream, CancellationToken, Task> handler, CancellationToken cancellationToken)
        {
            using var client = await _listener.AcceptTcpClientAsync(cancellationToken);
            using var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            await stream.AuthenticateAsServerAsync(_certificate, clientCertificateRequired: false,
                enabledSslProtocols: SslProtocols.Tls12, checkCertificateRevocation: false);
            await handler(stream, cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            _stopping.Cancel();
            _listener.Stop();
            if (_serverTask != null)
            {
                try { await _serverTask; }
                catch (OperationCanceledException) { }
                catch (SocketException) when (_stopping.IsCancellationRequested) { }
                catch (IOException) when (_stopping.IsCancellationRequested) { }
                catch (Exception) when (_stopping.IsCancellationRequested) { }
            }

            _certificate.Dispose();
            _stopping.Dispose();
        }
    }
}

public sealed class DeserializationProbeMessage : Message
{
    public static int Instances;

    public DeserializationProbeMessage() => Interlocked.Increment(ref Instances);
}

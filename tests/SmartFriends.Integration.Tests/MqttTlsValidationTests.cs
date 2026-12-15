using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet.Server;
using SmartFriends.Mqtt;
using SmartFriends.Mqtt.Models;
using BridgeMqttClient = SmartFriends.Mqtt.MqttClient;
using Xunit;

namespace SmartFriends.Integration.Tests;

public sealed class MqttTlsValidationTests
{
    [Fact]
    public async Task MqttTlsRequiresTrustedCurrentHostnameCertificateAndMatchingOptionalPin()
    {
        using var directory = new TemporaryDirectory();
        using var root = CreateAuthority("MQTT integration test root");
        using var otherRoot = CreateAuthority("Other MQTT integration root");
        var rootPath = Path.Combine(directory.Path, "mqtt-root.pem");
        var otherRootPath = Path.Combine(directory.Path, "other-mqtt-root.pem");
        await File.WriteAllTextAsync(rootPath, root.ExportCertificatePem(), TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(otherRootPath, otherRoot.ExportCertificatePem(), TestContext.Current.CancellationToken);

        using var validCertificate = CreateServerCertificate(root, "localhost", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        using var wrongHostCertificate = CreateServerCertificate(root, "wrong-host.local", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        using var expiredCertificate = CreateServerCertificate(root, "localhost", DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddDays(-1));

        await AssertConnectedAsync(validCertificate, new MqttConfiguration
        {
            Enabled = true,
            Server = "localhost",
            UseSsl = true,
            CertificateAuthorityPath = rootPath,
            ServerCertificateSha256 = validCertificate.GetCertHashString(HashAlgorithmName.SHA256)
        }, directory.Path);
        await AssertRejectedAsync(validCertificate, new MqttConfiguration
        {
            Enabled = true,
            Server = "localhost",
            UseSsl = true,
            CertificateAuthorityPath = rootPath,
            ServerCertificateSha256 = new string('0', 64)
        }, directory.Path);
        await AssertRejectedAsync(validCertificate, new MqttConfiguration
        {
            Enabled = true,
            Server = "localhost",
            UseSsl = true,
            CertificateAuthorityPath = otherRootPath
        }, directory.Path);
        await AssertRejectedAsync(wrongHostCertificate, new MqttConfiguration
        {
            Enabled = true,
            Server = "localhost",
            UseSsl = true,
            CertificateAuthorityPath = rootPath
        }, directory.Path);
        await AssertRejectedAsync(expiredCertificate, new MqttConfiguration
        {
            Enabled = true,
            Server = "localhost",
            UseSsl = true,
            CertificateAuthorityPath = rootPath
        }, directory.Path);
    }

    private static async Task AssertConnectedAsync(X509Certificate2 certificate, MqttConfiguration configuration, string dataPath)
    {
        await using var broker = await TlsBroker.StartAsync(certificate);
        configuration.DataPath = Path.Combine(dataPath, Guid.NewGuid().ToString("N"));
        configuration.Port = broker.Port;
        configuration.BaseTopic = "bridge";
        var options = Options.Create(configuration);
        await using var client = CreateClient(options);
        var changes = Channel.CreateUnbounded<bool>();
        client.ConnectionStateChanged += (_, connected) => changes.Writer.TryWrite(connected);

        await client.Start(TestContext.Current.CancellationToken);
        Assert.True(await ReadConnectionStateAsync(changes.Reader, true));
    }

    private static async Task AssertRejectedAsync(X509Certificate2 certificate, MqttConfiguration configuration, string dataPath)
    {
        await using var broker = await TlsBroker.StartAsync(certificate);
        configuration.DataPath = Path.Combine(dataPath, Guid.NewGuid().ToString("N"));
        configuration.Port = broker.Port;
        configuration.BaseTopic = "bridge";
        var options = Options.Create(configuration);
        await using var client = CreateClient(options);
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionAttemptFailed += (_, exception) => failure.TrySetResult(exception);

        await client.Start(TestContext.Current.CancellationToken);
        var exception = await failure.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.NotNull(exception);
        Assert.False(client.IsConnected);
    }

    private static BridgeMqttClient CreateClient(IOptions<MqttConfiguration> options) =>
        new(options, NullLogger<BridgeMqttClient>.Instance, new TypeTemplateEngine(options));

    private static async Task<bool> ReadConnectionStateAsync(ChannelReader<bool> changes, bool expected)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (await changes.ReadAsync(timeout.Token) != expected) { }
        return expected;
    }

    private static X509Certificate2 CreateAuthority(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(2));
    }

    private static X509Certificate2 CreateServerCertificate(
        X509Certificate2 authority,
        string host,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var subjectAlternativeNames = new SubjectAlternativeNameBuilder();
        subjectAlternativeNames.AddDnsName(host);
        request.CertificateExtensions.Add(subjectAlternativeNames.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        var enhancedKeyUsages = new OidCollection { new("1.3.6.1.5.5.7.3.1") };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(enhancedKeyUsages, true));
        using var certificate = request.Create(authority, notBefore, notAfter, RandomNumberGenerator.GetBytes(16));
        return certificate.CopyWithPrivateKey(key);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"smartfriends-mqtt-tls-{Guid.NewGuid():N}");

        public TemporaryDirectory() => Directory.CreateDirectory(Path);

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class TlsBroker : IAsyncDisposable
    {
        private readonly MqttServer _server;

        private TlsBroker(MqttServer server, int port)
        {
            _server = server;
            Port = port;
        }

        public int Port { get; }

        public static async Task<TlsBroker> StartAsync(X509Certificate2 certificate)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var options = new MqttServerOptionsBuilder()
                .WithEncryptedEndpoint()
                .WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback)
                .WithEncryptedEndpointPort(port)
                .WithEncryptionCertificate(certificate)
                .Build();
            var server = new MqttServerFactory().CreateMqttServer(options);
            await server.StartAsync();
            return new TlsBroker(server, port);
        }

        public async ValueTask DisposeAsync()
        {
            await _server.StopAsync();
            _server.Dispose();
        }
    }
}

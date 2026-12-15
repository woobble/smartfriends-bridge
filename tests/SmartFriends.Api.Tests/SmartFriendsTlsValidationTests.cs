using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging.Abstractions;
using SmartFriends.Api.Models;
using Xunit;

namespace SmartFriends.Api.Tests;

public sealed class SmartFriendsTlsValidationTests
{
    [Fact]
    public async Task Client_ValidatesCustomCaHostnameExpiryAndOptionalPin()
    {
        using var directory = new TemporaryDirectory();
        using var root = CreateAuthority("SmartFriends TLS test root");
        using var otherRoot = CreateAuthority("Untrusted TLS test root");
        var rootPath = Path.Combine(directory.Path, "root.pem");
        var otherRootPath = Path.Combine(directory.Path, "other-root.pem");
        await File.WriteAllTextAsync(rootPath, root.ExportCertificatePem(), TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(otherRootPath, otherRoot.ExportCertificatePem(), TestContext.Current.CancellationToken);

        using var trustedCertificate = CreateServerCertificate(root, "localhost", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        using var wrongHostCertificate = CreateServerCertificate(root, "wrong-host.local", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        using var expiredCertificate = CreateServerCertificate(root, "localhost", DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddDays(-1));

        await AssertAcceptedAsync(trustedCertificate, new Configuration
        {
            Host = "localhost",
            CertificateAuthorityPath = rootPath,
            ServerCertificateSha256 = trustedCertificate.GetCertHashString(HashAlgorithmName.SHA256)
        });
        await AssertRejectedAsync(trustedCertificate, new Configuration
        {
            Host = "localhost",
            CertificateAuthorityPath = rootPath,
            ServerCertificateSha256 = new string('0', 64)
        });
        await AssertRejectedAsync(trustedCertificate, new Configuration
        {
            Host = "localhost",
            CertificateAuthorityPath = otherRootPath
        });
        await AssertRejectedAsync(wrongHostCertificate, new Configuration
        {
            Host = "localhost",
            CertificateAuthorityPath = rootPath
        });
        await AssertRejectedAsync(expiredCertificate, new Configuration
        {
            Host = "localhost",
            CertificateAuthorityPath = rootPath
        });
    }

    private static async Task AssertAcceptedAsync(X509Certificate2 certificate, Configuration configuration)
    {
        await using var server = await TlsTestServer.StartAsync(certificate);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);
        using var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: true);
        var protocolClient = new Client(configuration, NullLogger<Client>.Instance);

        await protocolClient.AuthenticateAsync(stream, TestContext.Current.CancellationToken);
        Assert.True(await server.HandshakeCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
    }

    private static async Task AssertRejectedAsync(X509Certificate2 certificate, Configuration configuration)
    {
        await using var server = await TlsTestServer.StartAsync(certificate);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);
        using var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: true);
        var protocolClient = new Client(configuration, NullLogger<Client>.Instance);

        await Assert.ThrowsAnyAsync<AuthenticationException>(
            () => protocolClient.AuthenticateAsync(stream, TestContext.Current.CancellationToken));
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
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"smartfriends-tls-{Guid.NewGuid():N}");

        public TemporaryDirectory() => Directory.CreateDirectory(Path);

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class TlsTestServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly CancellationTokenSource _stopping = new();
        private Task? _serverTask;

        private TlsTestServer(TcpListener listener, X509Certificate2 certificate)
        {
            _listener = listener;
            _certificate = certificate;
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public TaskCompletionSource<bool> HandshakeCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static async Task<TlsTestServer> StartAsync(X509Certificate2 certificate)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var server = new TlsTestServer(listener, certificate);
            server._serverTask = server.RunAsync();
            await Task.Yield();
            return server;
        }

        private async Task RunAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
                using var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                await stream.AuthenticateAsServerAsync(_certificate, clientCertificateRequired: false,
                    enabledSslProtocols: SslProtocols.Tls12, checkCertificateRevocation: false);
                HandshakeCompleted.TrySetResult(true);
                var buffer = new byte[1];
                _ = await stream.ReadAsync(buffer, _stopping.Token);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                HandshakeCompleted.TrySetException(exception);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stopping.Cancel();
            _listener.Stop();
            if (_serverTask != null)
            {
                try { await _serverTask.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception) { }
            }

            _stopping.Dispose();
        }
    }
}

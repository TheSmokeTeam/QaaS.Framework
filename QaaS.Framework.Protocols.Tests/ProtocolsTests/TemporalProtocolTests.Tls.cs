using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QaaS.Framework.Protocols.ConfigurationObjects.Temporal;
using QaaS.Framework.Protocols.Protocols;
using QaaS.Framework.Protocols.Protocols.Factories;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace QaaS.Framework.Protocols.Tests.ProtocolsTests;

public partial class TemporalProtocolTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void TlsOptInUsesSystemTrustAndTargetHost(bool enableTls)
    {
        TemporalClientConnectOptions? options = null;
        using var protocol = new TemporalProtocol(
            Config with
            {
                Tls = enableTls,
            },
            NullLogger.Instance,
            TimeSpan.FromSeconds(1),
            o =>
            {
                options = o;
                return Mock.Of<ITemporalClient>();
            }
        );
        Assert.That(options!.TargetHost, Is.EqualTo(Config.TargetHost));
        Assert.That(options.Tls != null, Is.EqualTo(enableTls));
        if (enableTls)
        {
            Assert.That(options.Tls!.ServerRootCACert, Is.Null);
            Assert.That(options.Tls.Domain, Is.Null);
            Assert.That(options.Tls.ClientCert, Is.Null);
            Assert.That(options.Tls.ClientPrivateKey, Is.Null);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ClientCertificateAndPrivateKeyMustBeConfiguredTogether(bool omitKey)
    {
        var tls = omitKey
            ? new TemporalTlsCertificatesConfig { ClientCertificatePath = "private-location" }
            : new TemporalTlsCertificatesConfig { ClientPrivateKeyPath = "private-location" };
        var error = Assert.Throws<ValidationException>(() =>
            TransactorFactory.CreateTransactor(
                Config with
                {
                    Tls = true,
                    TlsCertificates = tls,
                },
                NullLogger.Instance,
                TimeSpan.FromSeconds(1)
            )
        );
        Assert.That(error!.Message, Does.Contain("together"));
        Assert.That(error.ToString(), Does.Not.Contain("private-location"));
        Assert.That(error.InnerException, Is.Null);
    }

    [Test]
    public void CertificateOptionsRequireTlsEvenWhenThePathsAreValid()
    {
        var config = Config with
        {
            TlsCertificates = new() { ServerRootCaPath = "private-location" },
        };
        var error = Assert.Throws<ValidationException>(() =>
            TransactorFactory.CreateTransactor(config, NullLogger.Instance, TimeSpan.FromSeconds(1))
        );
        Assert.That(error!.Message, Does.Contain("requires Tls"));
        Assert.That(error.ToString(), Does.Not.Contain("private-location"));
    }

    private sealed class PemFixture : IDisposable
    {
        internal DirectoryInfo Directory { get; } =
            System.IO.Directory.CreateTempSubdirectory("private-location-");
        internal TemporalTlsCertificatesConfig Files { get; }

        internal PemFixture()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
            using var cert = request.CreateSelfSigned(
                DateTimeOffset.Now.AddDays(-1),
                DateTimeOffset.Now.AddDays(1)
            );
            Files = new()
            {
                ServerRootCaPath = Path.Combine(Directory.FullName, "root.pem"),
                ClientCertificatePath = Path.Combine(Directory.FullName, "identity.pem"),
                ClientPrivateKeyPath = Path.Combine(Directory.FullName, "identity.key"),
            };
            File.WriteAllText(Files.ServerRootCaPath, cert.ExportCertificatePem());
            File.WriteAllText(Files.ClientCertificatePath, cert.ExportCertificatePem());
            File.WriteAllText(Files.ClientPrivateKeyPath, key.ExportPkcs8PrivateKeyPem());
        }

        public void Dispose() => Directory.Delete(recursive: true);
    }

    [TestCase("root", "ServerRootCaPath")]
    [TestCase("cert", "matching private key")]
    [TestCase("key", "matching private key")]
    [TestCase("mismatch", "matching private key")]
    [TestCase("empty", "ServerRootCaPath")]
    [TestCase("missing", "ClientPrivateKeyPath")]
    [TestCase("directory", "ServerRootCaPath")]
    public void InvalidPemMaterialIsRejectedWithoutLeakingPathsOrContents(
        string scenario,
        string expected
    )
    {
        using var fixture = new PemFixture();
        var files = fixture.Files;
        const string malformed = "private-pem-contents";
        switch (scenario)
        {
            case "root":
                File.WriteAllText(files.ServerRootCaPath!, malformed);
                break;
            case "cert":
                File.WriteAllText(files.ClientCertificatePath!, malformed);
                break;
            case "key":
                File.WriteAllText(files.ClientPrivateKeyPath!, malformed);
                break;
            case "mismatch":
                using (var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
                    File.WriteAllText(
                        files.ClientPrivateKeyPath!,
                        otherKey.ExportPkcs8PrivateKeyPem()
                    );
                break;
            case "empty":
                files.ServerRootCaPath = "";
                break;
            case "missing":
                File.Delete(files.ClientPrivateKeyPath!);
                break;
            case "directory":
                files.ServerRootCaPath = fixture.Directory.FullName;
                break;
        }
        var failure = Assert.Throws<ValidationException>(() =>
            TransactorFactory.CreateTransactor(
                Config with
                {
                    Tls = true,
                    TlsCertificates = files,
                },
                NullLogger.Instance,
                TimeSpan.FromSeconds(1)
            )
        )!;
        Assert.That(
            failure.ToString(),
            Does.Not.Contain(fixture.Directory.FullName).And.Not.Contain(malformed)
        );
        Assert.That(failure.InnerException, Is.Null);
        Assert.That(failure.Message, Does.Contain(expected));
    }

    [Test]
    public void MutualTlsUsesTheOriginalFilesAndReportsOnlySafeConfigurationDetails()
    {
        using var fixture = new PemFixture();
        var files = fixture.Files;
        var logger = new CollectingLogger();
        var mock = new Mock<ITemporalClient>();
        mock.Setup(StartEcho)
            .ThrowsAsync(
                new InvalidOperationException(
                    "Connection failed: `get_system_info` call error after connection: private-native-details"
                )
            );
        using var protocol = new TemporalProtocol(
            Config with
            {
                Tls = true,
                TlsCertificates = files,
            },
            logger,
            TimeSpan.FromSeconds(1),
            o =>
            {
                Assert.That(
                    o.Tls!.ServerRootCACert,
                    Is.EqualTo(File.ReadAllBytes(files.ServerRootCaPath!))
                );
                Assert.That(
                    o.Tls.ClientCert,
                    Is.EqualTo(File.ReadAllBytes(files.ClientCertificatePath!))
                );
                Assert.That(
                    o.Tls.ClientPrivateKey,
                    Is.EqualTo(File.ReadAllBytes(files.ClientPrivateKeyPath!))
                );
                Assert.That(o.Tls.Domain, Is.Null);
                return mock.Object;
            }
        );
        var connection = Assert.Throws<InvalidOperationException>(() => protocol.Transact(new()))!;
        Assert.That(connection.Message, Does.Contain("configured client certificate and key"));
        Assert.That(connection.ToString(), Does.Not.Contain("private-native-details"));
        Assert.That(
            logger.Entries.Select(entry => entry.Message),
            Has.None.Contains(fixture.Directory.FullName)
        );
        Assert.That(
            logger.Entries.Select(entry => entry.Message),
            Has.Some.Contains("TLS enabled=True, client identity configured=True")
        );
    }

    [Test]
    public void TlsClientConstructionRedactsNativeExceptions()
    {
        var failure = Assert.Throws<InvalidOperationException>(() =>
            new TemporalProtocol(
                Config with
                {
                    Tls = true,
                },
                NullLogger.Instance,
                TimeSpan.FromSeconds(1),
                _ =>
                    throw new InvalidOperationException(
                        "private-native-details",
                        new Exception("private-file-path")
                    )
            )
        )!;
        Assert.That(failure.Message, Is.EqualTo("Temporal TLS client initialization failed."));
        Assert.That(failure.InnerException, Is.Null);
        Assert.That(failure.ToString(), Does.Not.Contain("private-"));
    }

    private const string NativeConnect =
        "Connection failed: Server connection error: tonic::transport::Error(";
    private const string NativeCertificate =
        NativeConnect
        + "Transport, ConnectError(Custom { kind: InvalidData, error: InvalidCertificate(";

    [TestCase(NativeCertificate + "UnknownIssuer)", "issuer is not trusted")]
    [TestCase(NativeCertificate + "NotValidForNameContext {", "hostname mismatch")]
    [TestCase(NativeCertificate + "ExpiredContext {", "certificate expired")]
    [TestCase(NativeCertificate + "Revoked)", "server certificate validation failed")]
    [TestCase(
        NativeConnect + "Transport, ConnectError(ConnectError(tcp connect error",
        "connection to TLS endpoint failed"
    )]
    [TestCase(
        "Connection failed: `get_system_info` call error after connection: BrokenPipe ",
        "connection to TLS endpoint failed"
    )]
    [TestCase(
        "Conversion error: InvalidCertificate(UnknownIssuer)",
        "payload conversion or transport: InvalidOperationException"
    )]
    [TestCase("unavailable RPC", "service RPC: Unavailable")]
    public void TlsDiagnosticsDistinguishNativeEvidenceFromOtherFailures(
        string cause,
        string expected
    )
    {
        const string secret = "private-native-details";
        var mock = new Mock<ITemporalClient>();
        Exception error =
            cause == "unavailable RPC"
                ? new RpcException(RpcException.StatusCode.Unavailable, secret, null)
                : new InvalidOperationException(cause + secret);
        mock.Setup(StartEcho).ThrowsAsync(error);
        var logger = new CollectingLogger();
        using var protocol = new TemporalProtocol(
            Config with
            {
                Tls = true,
                TlsCertificates = new(),
            },
            logger,
            TimeSpan.FromSeconds(1),
            _ => mock.Object
        );
        var failure = Assert.Throws<InvalidOperationException>(() => protocol.Transact(new()))!;
        Assert.That(failure.Message, Does.Contain(expected));
        Assert.That(failure.ToString(), Does.Not.Contain(secret));
        Assert.That(failure.InnerException, Is.Null);
        Assert.That(logger.Entries.Select(entry => entry.Message), Has.None.Contains(secret));
        mock.Verify(StartEcho, Times.Once);
    }
}

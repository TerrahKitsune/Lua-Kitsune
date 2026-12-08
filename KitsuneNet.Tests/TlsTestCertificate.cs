using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace KitsuneNet.Tests;

/// <summary>
/// A self-signed certificate for localhost, written as PEM files for the server under test.
/// </summary>
internal sealed class TlsTestCertificate : IDisposable
{
    private readonly string directory;
    private readonly string thumbprint;

    private TlsTestCertificate(string directory, string thumbprint)
    {
        this.directory = directory;
        this.thumbprint = thumbprint;
        CertPath = Path.Combine(directory, "cert.pem");
        KeyPath = Path.Combine(directory, "key.pem");
    }

    public string CertPath { get; }

    public string KeyPath { get; }

    // Forward slashes, so the path can sit inside a Lua string literal.
    public string LuaCertPath => CertPath.Replace('\\', '/');

    public string LuaKeyPath => KeyPath.Replace('\\', '/');

    public static TlsTestCertificate Create()
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());

        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        string directory = Path.Combine(Path.GetTempPath(), "_kitsune_tls_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var result = new TlsTestCertificate(directory, certificate.Thumbprint);
        File.WriteAllText(result.CertPath, certificate.ExportCertificatePem());
        File.WriteAllText(result.KeyPath, rsa.ExportPkcs8PrivateKeyPem());
        return result;
    }

    // Accepts only this certificate, so a test fails if the server presented another one.
    public HttpClientHandler CreateHandler()
    {
        return new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented?.Thumbprint == thumbprint,
        };
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}

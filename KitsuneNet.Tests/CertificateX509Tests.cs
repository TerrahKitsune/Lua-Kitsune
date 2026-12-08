using KitsuneNet;
using Shouldly;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace KitsuneNet.Tests;

/// <summary>
/// Tests for the Certificate module's certificates: self-signing, inspection and the match checks,
/// cross-checked with .NET.
/// </summary>
[Collection("KitsuneSequential")]
public sealed class CertificateX509Tests
{
    [Theory]
    [InlineData("ec")]
    [InlineData("rsa")]
    public async Task SelfSign_ProducesACertificateDotNetAccepts(string type)
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local key = Certificate.GenerateKey({{ Type = '{type}', Bits = 2048 }})
            local cert = assert(Certificate.SelfSign(key, {{
                CommonName = 'test.local', Days = 30,
                DnsNames = {{ 'test.local', 'alt.local' }}, IpAddresses = {{ '127.0.0.1', '::1' }} }}))
            return cert:ToPem()
        ");
        using X509Certificate2 certificate = X509Certificate2.CreateFromPem(r.String);

        certificate.Subject.ShouldBe("CN=test.local");
        certificate.Issuer.ShouldBe("CN=test.local");
        certificate.GetNameInfo(X509NameType.DnsName, false).ShouldBe("test.local");
        certificate.NotAfter.ToUniversalTime().ShouldBe(DateTime.UtcNow.AddDays(30), TimeSpan.FromMinutes(2));
        certificate.NotBefore.ToUniversalTime().ShouldBe(DateTime.UtcNow, TimeSpan.FromMinutes(2));

        X509BasicConstraintsExtension constraints = certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single();
        constraints.CertificateAuthority.ShouldBeFalse();
        constraints.Critical.ShouldBeTrue();

        X509KeyUsageFlags expected = type == "rsa"
            ? X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment
            : X509KeyUsageFlags.DigitalSignature;
        certificate.Extensions.OfType<X509KeyUsageExtension>().Single().KeyUsages.ShouldBe(expected);

        string[] usages = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single()
            .EnhancedKeyUsages.Cast<Oid>().Select(oid => oid.Value!).Order().ToArray();
        usages.ShouldBe(["1.3.6.1.5.5.7.3.1", "1.3.6.1.5.5.7.3.2"]);

        certificate.Extensions.OfType<X509SubjectKeyIdentifierExtension>().Count().ShouldBe(1);
        certificate.Extensions.Cast<X509Extension>().Any(e => e.Oid!.Value == "2.5.29.35").ShouldBeTrue();
    }

    [Fact]
    public async Task SelfSign_IsCa_WritesCaExtensions()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey()
            return Certificate.SelfSign(key, { CommonName = 'Test CA', IsCa = true }):ToPem()
        ");
        using X509Certificate2 certificate = X509Certificate2.CreateFromPem(r.String);

        certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority.ShouldBeTrue();
        certificate.Extensions.OfType<X509KeyUsageExtension>().Single().KeyUsages
            .ShouldBe(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign);
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Count().ShouldBe(0);
    }

    [Fact]
    public async Task SelfSign_KeyUsageOptions_OverrideTheDefaults()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey()
            return Certificate.SelfSign(key, { CommonName = 'x', KeyUsage = { 'keyAgreement' }, ExtendedKeyUsage = { 'codeSigning' } }):ToPem()
        ");
        using X509Certificate2 certificate = X509Certificate2.CreateFromPem(r.String);

        certificate.Extensions.OfType<X509KeyUsageExtension>().Single().KeyUsages.ShouldBe(X509KeyUsageFlags.KeyAgreement);
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single()
            .EnhancedKeyUsages.Cast<Oid>().Single().Value.ShouldBe("1.3.6.1.5.5.7.3.3");
    }

    [Fact]
    public async Task Inspection_ReportsTheCertificateFields()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey({ Type = 'ed25519' })
            local cert = Certificate.SelfSign(key, {
                CommonName = 'inspect.local', Days = 10,
                DnsNames = { 'inspect.local', 'b.local' }, IpAddresses = { '10.1.2.3', '2001:db8::1', '::1', '0:0:0:1:0:0:0:1' } })
            local parts = {
                cert:GetSubject(), cert:GetIssuer(), cert:GetSerial(), cert:GetFingerprint(),
                table.concat(cert:GetDnsNames(), ','), table.concat(cert:GetIpAddresses(), ','),
                tostring(math.floor(cert:GetNotBefore():UnixSeconds())), tostring(math.floor(cert:GetNotAfter():UnixSeconds())),
                tostring(cert:IsExpired()), tostring(cert) }
            return table.concat(parts, '|')
        ");
        string[] parts = r.String!.Split('|');

        parts[0].ShouldBe("CN=inspect.local");
        parts[1].ShouldBe("CN=inspect.local");
        parts[2].ShouldMatch("^[0-9A-F]{32}$");
        parts[3].ShouldMatch("^([0-9A-F]{2}:){31}[0-9A-F]{2}$");
        parts[4].ShouldBe("inspect.local,b.local");
        parts[5].ShouldBe("10.1.2.3,2001:db8::1,::1,::1:0:0:0:1");
        long notBefore = long.Parse(parts[6]);
        long notAfter = long.Parse(parts[7]);
        (notAfter - notBefore).ShouldBe(10 * 86400);
        DateTimeOffset.FromUnixTimeSeconds(notBefore).ShouldBe(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(2));
        parts[8].ShouldBe("false");
        parts[9].ShouldStartWith("Certificate (");
    }

    [Fact]
    public async Task Fingerprint_MatchesDotNet()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local cert = Certificate.SelfSign(Certificate.GenerateKey(), { CommonName = 'fp' })
            return cert:ToPem() .. '\0' .. cert:GetFingerprint()
        ");
        string[] parts = r.String!.Split('\0');
        using X509Certificate2 certificate = X509Certificate2.CreateFromPem(parts[0]);

        parts[1].ShouldBe(string.Join(':', certificate.GetCertHash(HashAlgorithmName.SHA256).Select(b => b.ToString("X2"))));
    }

    [Fact]
    public async Task Serial_IsRandomPerCertificate()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey()
            local a = Certificate.SelfSign(key, { CommonName = 'x' }):GetSerial()
            local b = Certificate.SelfSign(key, { CommonName = 'x' }):GetSerial()
            return tostring(a ~= b)
        ");
        r.String.ShouldBe("true");
    }

    [Fact]
    public async Task ToPem_RoundTripsThroughLoad()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local cert = Certificate.SelfSign(Certificate.GenerateKey(), { CommonName = 'round' })
            local loaded = assert(Certificate.Load(cert:ToPem()))
            return tostring(loaded:ToPem() == cert:ToPem() and loaded:GetSerial() == cert:GetSerial())
        ");
        r.String.ShouldBe("true");
    }

    [Fact]
    public async Task Load_ReadsACertificateMadeByDotNet()
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=dotnet.local, O=Example", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName("dotnet.local");
        names.AddIpAddress(IPAddress.Parse("192.168.1.20"));
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(5));

        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local cert = assert(Certificate.Load([[{made.ExportCertificatePem()}]]))
            return cert:GetSubject() .. '|' .. table.concat(cert:GetDnsNames(), ',') .. '|' .. table.concat(cert:GetIpAddresses(), ',')
                .. '|' .. cert:GetSerial() .. '|' .. math.floor(cert:GetNotAfter():UnixSeconds())
        ");
        string[] parts = r.String!.Split('|');

        parts[0].ShouldBe("CN=dotnet.local,O=Example");
        parts[1].ShouldBe("dotnet.local");
        parts[2].ShouldBe("192.168.1.20");
        parts[3].TrimStart('0').ShouldBe(made.SerialNumber.TrimStart('0'));
        Math.Abs(long.Parse(parts[4]) - new DateTimeOffset(made.NotAfter).ToUnixTimeSeconds()).ShouldBeLessThanOrEqualTo(1);
    }

    [Fact]
    public async Task IsExpired_IsTrueForAnExpiredCertificate()
    {
        using ECDsa ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=old", ec, HashAlgorithmName.SHA256);
        using X509Certificate2 old = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow.AddDays(-5));

        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            return tostring(assert(Certificate.Load([[{old.ExportCertificatePem()}]])):IsExpired())
        ");
        r.String.ShouldBe("true");
    }

    [Theory]
    [InlineData("ec")]
    [InlineData("rsa")]
    [InlineData("ed25519")]
    public async Task MatchesKey_IsTrueOnlyForTheSigningKey(string type)
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local key = Certificate.GenerateKey({{ Type = '{type}', Bits = 2048 }})
            local other = Certificate.GenerateKey({{ Type = '{type}', Bits = 2048 }})
            local cert = Certificate.SelfSign(key, {{ CommonName = 'm' }})
            local reloaded = Certificate.LoadKey(key:ToPem())
            return tostring(cert:MatchesKey(key)) .. '|' .. tostring(cert:MatchesKey(other)) .. '|' .. tostring(cert:MatchesKey(reloaded))
        ");
        r.String.ShouldBe("true|false|true");
    }

    [Fact]
    public async Task MatchesHost_ChecksNamesAndAddresses()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local cert = Certificate.SelfSign(Certificate.GenerateKey(), {
                CommonName = 'host', DnsNames = { 'example.com', '*.wild.example' }, IpAddresses = { '127.0.0.1', '::1' } })
            local out = {}
            for _, name in ipairs({ 'example.com', 'EXAMPLE.com', 'a.wild.example', 'wild.example', 'other.com', '127.0.0.1', '127.0.0.2', '::1', '::2' }) do
                out[#out + 1] = tostring(cert:MatchesHost(name))
            end
            return table.concat(out, ' ')
        ");
        r.String.ShouldBe("true true true false false true false true false");
    }

    [Fact]
    public async Task Load_NotACertificate_ReturnsNilAndError()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey()
            local a, aerr = Certificate.Load('hello')
            local b, berr = Certificate.Load(key:ToPem())
            return tostring(a) .. '|' .. aerr .. '|' .. tostring(b) .. '|' .. berr
        ");
        r.String.ShouldStartWith("nil|Certificate.Load: not a certificate");
        r.String.ShouldContain("|nil|Certificate.Load: not a certificate");
    }

    [Theory]
    [InlineData("{}", "CommonName is required")]
    [InlineData("{ CommonName = '' }", "CommonName must be")]
    [InlineData("{ CommonName = 'x', Days = 0 }", "Days must be between")]
    [InlineData("{ CommonName = 'x', Days = 'many' }", "Days must be an integer")]
    [InlineData("{ CommonName = 'x', IsCa = 'yes' }", "IsCa must be a boolean")]
    [InlineData("{ CommonName = 'x', DnsNames = 'a.com' }", "DnsNames must be an array of strings")]
    [InlineData("{ CommonName = 'x', DnsNames = { 5 } }", "DnsNames must be an array of strings")]
    [InlineData("{ CommonName = 'x', IpAddresses = { 'not-an-ip' } }", "is not an IP address")]
    [InlineData("{ CommonName = 'x', KeyUsage = { 'fly' } }", "unknown KeyUsage")]
    [InlineData("{ CommonName = 'x', ExtendedKeyUsage = { 'fly' } }", "unknown ExtendedKeyUsage")]
    [InlineData("'options'", "table expected")]
    public async Task SelfSign_BadOptions_Raise(string options, string message)
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local key = Certificate.GenerateKey()
            local ok, err = pcall(Certificate.SelfSign, key, {options})
            return tostring(ok) .. '|' .. tostring(err)
        ");
        r.String.ShouldStartWith("false|");
        r.String.ShouldContain(message);
    }
}

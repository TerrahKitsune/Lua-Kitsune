using KitsuneNet;
using Shouldly;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace KitsuneNet.Tests;

/// <summary>
/// Tests for the Certificate module's certificate requests and CA signing, cross-checked with .NET.
/// </summary>
[Collection("KitsuneSequential")]
public sealed class CertificateSigningTests
{
    private const string MakeCa = @"
        local caKey = Certificate.GenerateKey({ Type = 'ec', Curve = 'P-384' })
        local ca = Certificate.SelfSign(caKey, { CommonName = 'Test Root CA', IsCa = true, Days = 3650 })
    ";

    [Theory]
    [InlineData("ec")]
    [InlineData("rsa")]
    public async Task CreateRequest_ProducesACsrDotNetReads(string type)
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local key = Certificate.GenerateKey({{ Type = '{type}', Bits = 2048 }})
            return assert(Certificate.CreateRequest(key, {{
                CommonName = 'csr.local', DnsNames = {{ 'csr.local', 'b.local' }}, IpAddresses = {{ '10.0.0.5' }} }}))
        ");
        r.String.ShouldStartWith("-----BEGIN CERTIFICATE REQUEST-----");

        CertificateRequest request = CertificateRequest.LoadSigningRequestPem(
            r.String, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);

        request.SubjectName.Name.ShouldBe("CN=csr.local");
        request.CertificateExtensions.Cast<X509Extension>().Any(e => e.Oid!.Value == "2.5.29.17").ShouldBeTrue();
    }

    [Fact]
    public async Task Sign_IssuesALeafThatChainsToTheCaInDotNet()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(MakeCa + @"
            local leafKey = Certificate.GenerateKey({ Type = 'rsa', Bits = 2048 })
            local csr = Certificate.CreateRequest(leafKey, { CommonName = 'leaf.local', DnsNames = { 'leaf.local' } })
            local leaf = assert(Certificate.Sign(csr, ca, caKey, { Days = 30 }))
            return ca:ToPem() .. '\0' .. leaf:ToPem() .. '\0' .. leaf:GetIssuer() .. '\0' .. tostring(leaf:MatchesKey(leafKey))
        ");
        string[] parts = r.String!.Split('\0');
        using X509Certificate2 ca = X509Certificate2.CreateFromPem(parts[0]);
        using X509Certificate2 leaf = X509Certificate2.CreateFromPem(parts[1]);

        parts[2].ShouldBe("CN=Test Root CA");
        parts[3].ShouldBe("true");
        leaf.Subject.ShouldBe("CN=leaf.local");
        leaf.GetNameInfo(X509NameType.DnsName, false).ShouldBe("leaf.local");
        leaf.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority.ShouldBeFalse();
        leaf.Extensions.OfType<X509KeyUsageExtension>().Single().KeyUsages
            .ShouldBe(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment);
        leaf.NotAfter.ToUniversalTime().ShouldBe(DateTime.UtcNow.AddDays(30), TimeSpan.FromMinutes(2));

        using X509Chain chain = new();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.Build(leaf).ShouldBeTrue(string.Join("; ", chain.ChainStatus.Select(s => s.StatusInformation)));
        chain.ChainElements.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Sign_AcceptsACsrMadeByDotNet()
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=net.local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName("net.local");
        names.AddDnsName("www.net.local");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        string csrPem = request.CreateSigningRequestPem();

        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(MakeCa + $@"
            local leaf = assert(Certificate.Sign([[{csrPem}]], ca, caKey))
            return leaf:ToPem() .. '\0' .. table.concat(leaf:GetDnsNames(), ',')
        ");
        string[] parts = r.String!.Split('\0');
        using X509Certificate2 leaf = X509Certificate2.CreateFromPem(parts[0]);

        parts[1].ShouldBe("net.local,www.net.local");
        leaf.GetRSAPublicKey()!.ExportSubjectPublicKeyInfo().ShouldBe(rsa.ExportSubjectPublicKeyInfo());
        leaf.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority.ShouldBeFalse();
    }

    [Fact]
    public async Task Sign_IsCa_IssuesAnIntermediateThatSignsAChainDotNetAccepts()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(MakeCa + @"
            local midKey = Certificate.GenerateKey()
            local midCsr = Certificate.CreateRequest(midKey, { CommonName = 'Test Intermediate' })
            local mid = assert(Certificate.Sign(midCsr, ca, caKey, { IsCa = true, Days = 365 }))
            local leafKey = Certificate.GenerateKey({ Type = 'ed25519' })
            local leafCsr = Certificate.CreateRequest(leafKey, { CommonName = 'deep.local', DnsNames = { 'deep.local' } })
            local leaf = assert(Certificate.Sign(leafCsr, mid, midKey))
            return ca:ToPem() .. '\0' .. mid:ToPem() .. '\0' .. leaf:ToPem()
        ");
        string[] parts = r.String!.Split('\0');
        using X509Certificate2 ca = X509Certificate2.CreateFromPem(parts[0]);
        using X509Certificate2 mid = X509Certificate2.CreateFromPem(parts[1]);

        mid.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority.ShouldBeTrue();
        mid.Issuer.ShouldBe("CN=Test Root CA");
        parts[2].ShouldStartWith("-----BEGIN CERTIFICATE-----");
    }

    [Fact]
    public async Task Sign_BadInput_ReturnsNilAndError()
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=bad", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        byte[] der = request.CreateSigningRequest();
        der[^1] ^= 0xff;
        string tampered = PemEncoding.WriteString("CERTIFICATE REQUEST", der);

        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(MakeCa + $@"
            local otherKey = Certificate.GenerateKey()
            local leafCsr = Certificate.CreateRequest(otherKey, {{ CommonName = 'x' }})
            local leafCert = Certificate.SelfSign(otherKey, {{ CommonName = 'not a ca' }})
            local out = {{}}
            local function try(...)
                local cert, err = Certificate.Sign(...)
                out[#out + 1] = tostring(cert) .. ':' .. tostring(err)
            end
            try('garbage', ca, caKey)
            try([[{tampered}]], ca, caKey)
            try(leafCsr, ca, otherKey)
            try(leafCsr, leafCert, otherKey)
            return table.concat(out, '|')
        ");
        string[] results = r.String!.Split('|');

        results[0].ShouldStartWith("nil:Certificate.Sign: not a certificate request");
        results[1].ShouldStartWith("nil:Certificate.Sign: the request signature is not valid");
        results[2].ShouldStartWith("nil:Certificate.Sign: the CA key does not match the CA certificate");
        results[3].ShouldStartWith("nil:Certificate.Sign: the CA certificate is not a CA");
    }

    [Theory]
    [InlineData("{}", "CommonName is required")]
    [InlineData("{ CommonName = 'x', IpAddresses = { 'nope' } }", "is not an IP address")]
    public async Task CreateRequest_BadOptions_Raise(string options, string message)
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local ok, err = pcall(Certificate.CreateRequest, Certificate.GenerateKey(), {options})
            return tostring(ok) .. '|' .. tostring(err)
        ");
        r.String.ShouldStartWith("false|");
        r.String.ShouldContain(message);
    }

    [Fact]
    public async Task Sign_BadOptions_Raise()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(MakeCa + @"
            local csr = Certificate.CreateRequest(caKey, { CommonName = 'x' })
            local ok, err = pcall(Certificate.Sign, csr, ca, caKey, { Days = 0 })
            return tostring(ok) .. '|' .. tostring(err)
        ");
        r.String.ShouldStartWith("false|");
        r.String.ShouldContain("Days must be between");
    }
}

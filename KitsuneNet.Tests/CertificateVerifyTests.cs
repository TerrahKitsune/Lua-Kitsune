using KitsuneNet;
using Shouldly;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace KitsuneNet.Tests;

/// <summary>
/// Tests for Certificate:Verify: trust anchors, intermediates, time, host and purpose,
/// cross-checked with .NET X509Chain.
/// </summary>
[Collection("KitsuneSequential")]
public sealed class CertificateVerifyTests
{
    // root -> intermediate -> leaf (server auth, leaf.local), plus an unrelated root.
    private const string MakeChain = @"
        local function issue(csrKey, csrOptions, issuer, issuerKey, signOptions)
            local csr = Certificate.CreateRequest(csrKey, csrOptions)
            return assert(Certificate.Sign(csr, issuer, issuerKey, signOptions))
        end
        local rootKey = Certificate.GenerateKey()
        local root = Certificate.SelfSign(rootKey, { CommonName = 'Verify Root', IsCa = true, Days = 3650 })
        local midKey = Certificate.GenerateKey()
        local mid = issue(midKey, { CommonName = 'Verify Intermediate' }, root, rootKey, { IsCa = true, Days = 1825 })
        local leafKey = Certificate.GenerateKey()
        local leaf = issue(leafKey, { CommonName = 'leaf.local', DnsNames = { 'leaf.local' }, IpAddresses = { '10.0.0.9' } }, mid, midKey, { Days = 30 })
        local otherRoot = Certificate.SelfSign(Certificate.GenerateKey(), { CommonName = 'Other Root', IsCa = true })
        local function verify(options)
            local ok, reason = leaf:Verify(options)
            return tostring(ok) .. ':' .. tostring(reason)
        end
    ";

    [Fact]
    public async Task Verify_LeafThroughAnIntermediate_NeedsTheIntermediate()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(MakeChain + @"
            return table.concat({
                verify({ Trusted = { root }, Intermediates = { mid } }),
                verify({ Trusted = { root } }),
                verify({ Trusted = { root, mid } }),
                verify({ Trusted = { mid } }),
                verify({ Trusted = { otherRoot }, Intermediates = { mid } }) }, '|')
        ");
        string[] results = r.String!.Split('|');

        results[0].ShouldBe("true:nil");
        results[1].ShouldBe("false:unable to get local issuer certificate");
        results[2].ShouldBe("true:nil");
        results[3].ShouldBe("true:nil");
        results[4].ShouldBe("false:unable to get local issuer certificate");
    }

    [Fact]
    public async Task Verify_Time_ChecksTheValidityWindow()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(MakeChain + @"
            local trust = { Trusted = { root }, Intermediates = { mid } }
            local function at(time)
                return verify({ Trusted = { root }, Intermediates = { mid }, Time = time })
            end
            return table.concat({
                at(DateTime.UtcNow():AddDays(10)),
                at(DateTime.UtcNow():AddDays(60)),
                at(DateTime.UtcNow():AddDays(-10)) }, '|')
        ");
        string[] results = r.String!.Split('|');

        results[0].ShouldBe("true:nil");
        results[1].ShouldBe("false:certificate has expired");
        results[2].ShouldBe("false:certificate is not yet valid");
    }

    [Fact]
    public async Task Verify_Host_ChecksTheSubjectAlternativeNames()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(MakeChain + @"
            local function host(name)
                return verify({ Trusted = { root }, Intermediates = { mid }, Host = name })
            end
            return table.concat({ host('leaf.local'), host('10.0.0.9'), host('other.local'), host('10.0.0.10') }, '|')
        ");
        string[] results = r.String!.Split('|');

        results[0].ShouldBe("true:nil");
        results[1].ShouldBe("true:nil");
        results[2].ShouldBe("false:hostname mismatch");
        results[3].ShouldBe("false:IP address mismatch");
    }

    [Fact]
    public async Task Verify_Purpose_ChecksTheExtendedKeyUsage()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(MakeChain + @"
            local serverOnly = issue(leafKey, { CommonName = 'server.local' }, mid, midKey,
                { ExtendedKeyUsage = { 'serverAuth' } })
            local function purpose(cert, name)
                local ok, reason = cert:Verify({ Trusted = { root }, Intermediates = { mid }, Purpose = name })
                return tostring(ok) .. ':' .. tostring(reason)
            end
            return table.concat({
                purpose(leaf, 'server'), purpose(leaf, 'client'),
                purpose(serverOnly, 'server'), purpose(serverOnly, 'client'),
                purpose(leaf, 'ca'), purpose(mid, 'ca'), purpose(root, 'ca') }, '|')
        ");
        string[] results = r.String!.Split('|');

        results[0].ShouldBe("true:nil");
        results[1].ShouldBe("true:nil");
        results[2].ShouldBe("true:nil");
        results[3].ShouldBe("false:unsuitable certificate purpose");
        results[4].ShouldBe("false:certificate is not a CA");
        results[5].ShouldBe("true:nil");
        results[6].ShouldBe("true:nil");
    }

    [Fact]
    public async Task Verify_SelfSignedCertificate_VerifiesAgainstItself()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local cert = Certificate.SelfSign(Certificate.GenerateKey({ Type = 'ed25519' }), { CommonName = 'self.local', DnsNames = { 'self.local' } })
            local other = Certificate.SelfSign(Certificate.GenerateKey(), { CommonName = 'x' })
            local a, aerr = cert:Verify({ Trusted = { cert }, Host = 'self.local' })
            local b, berr = cert:Verify({ Trusted = { other } })
            return tostring(a) .. ':' .. tostring(aerr) .. '|' .. tostring(b) .. ':' .. berr
        ");
        r.String.ShouldBe("true:nil|false:self-signed certificate");
    }

    [Fact]
    public async Task Verify_AgreesWithDotNetChain()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(MakeChain + @"
            return root:ToPem() .. '\0' .. mid:ToPem() .. '\0' .. leaf:ToPem() .. '\0' .. otherRoot:ToPem()
        ");
        string[] parts = r.String!.Split('\0');
        using X509Certificate2 root = X509Certificate2.CreateFromPem(parts[0]);
        using X509Certificate2 mid = X509Certificate2.CreateFromPem(parts[1]);
        using X509Certificate2 leaf = X509Certificate2.CreateFromPem(parts[2]);
        using X509Certificate2 otherRoot = X509Certificate2.CreateFromPem(parts[3]);

        BuildChain(leaf, root, mid, DateTime.Now).ShouldBeTrue();
        BuildChain(leaf, root, null, DateTime.Now).ShouldBeFalse();
        BuildChain(leaf, otherRoot, mid, DateTime.Now).ShouldBeFalse();
        BuildChain(leaf, root, mid, DateTime.Now.AddDays(60)).ShouldBeFalse();
    }

    [Fact]
    public async Task Verify_BadArguments_Raise()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local cert = Certificate.SelfSign(Certificate.GenerateKey(), { CommonName = 'x' })
            local cases = {
                'nil', '{}', '{ Trusted = {} }', '{ Trusted = cert }', '{ Trusted = { 5 } }',
                '{ Trusted = { cert }, Intermediates = { 5 } }', '{ Trusted = { cert }, Purpose = \'mail\' }',
                '{ Trusted = { cert }, Purpose = 5 }', '{ Trusted = { cert }, Time = 5 }', '{ Trusted = { cert }, Host = 5 }',
                '{ Trusted = { cert }, Host = \'\' }' }
            local out = {}
            for _, source in ipairs(cases) do
                local options = load('local cert = ...; return ' .. source)(cert)
                local ok, err = pcall(cert.Verify, cert, options)
                out[#out + 1] = tostring(ok) .. ':' .. (tostring(err):match('Verify: .*') or tostring(err))
            end
            return table.concat(out, '|')
        ");
        string[] results = r.String!.Split('|');

        results.Length.ShouldBe(11);
        results.ShouldAllBe(result => result.StartsWith("false:"));
    }

    private static bool BuildChain(X509Certificate2 leaf, X509Certificate2 trusted, X509Certificate2? intermediate, DateTime verificationTime)
    {
        using X509Chain chain = new();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(trusted);
        if (intermediate != null)
        {
            chain.ChainPolicy.ExtraStore.Add(intermediate);
        }
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = verificationTime;
        return chain.Build(leaf);
    }
}

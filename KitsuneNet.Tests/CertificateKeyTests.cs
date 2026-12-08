using KitsuneNet;
using Shouldly;
using System.Security.Cryptography;
using Xunit;

namespace KitsuneNet.Tests;

/// <summary>
/// Tests for the Certificate module's private keys: generation, PEM round trips and passwords,
/// cross-checked with the .NET key classes.
/// </summary>
[Collection("KitsuneSequential")]
public sealed class CertificateKeyTests
{
    [Fact]
    public async Task Certificate_Module_IsTable()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync("return type(Certificate)");
        r.String.ShouldBe("table");
    }

    // Generation
    [Theory]
    [InlineData("{ Type = 'ec' }", "ec", 256)]
    [InlineData("{ Type = 'ec', Curve = 'P-384' }", "ec", 384)]
    [InlineData("{ Type = 'rsa', Bits = 2048 }", "rsa", 2048)]
    [InlineData("{ Type = 'rsa' }", "rsa", 3072)]
    [InlineData("{ Type = 'ed25519' }", "ed25519", 256)]
    [InlineData("{}", "ec", 256)]
    [InlineData("", "ec", 256)]
    public async Task GenerateKey_ProducesTheRequestedKey(string options, string type, int bits)
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local key = assert(Certificate.GenerateKey({options}))
            return key:GetType() .. '|' .. key:GetBits()
        ");
        r.String.ShouldBe($"{type}|{bits}");
    }

    [Theory]
    [InlineData("{ Type = 'dsa' }", "Type must be")]
    [InlineData("{ Type = 'ec', Curve = 'P-521' }", "Curve must be")]
    [InlineData("{ Type = 'rsa', Bits = 1024 }", "Bits must be")]
    [InlineData("{ Type = 5 }", "Type must be a string")]
    [InlineData("{ Type = 'rsa', Bits = 'big' }", "Bits must be an integer")]
    [InlineData("'ec'", "table expected")]
    public async Task GenerateKey_BadOptions_Raise(string options, string message)
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local ok, err = pcall(Certificate.GenerateKey, {options})
            return tostring(ok) .. '|' .. tostring(err)
        ");
        r.String.ShouldStartWith("false|");
        r.String.ShouldContain(message);
    }

    // PEM round trips
    [Theory]
    [InlineData("ec")]
    [InlineData("rsa")]
    [InlineData("ed25519")]
    public async Task ToPem_RoundTripsThroughLoadKey(string type)
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local key = Certificate.GenerateKey({{ Type = '{type}', Bits = 2048 }})
            local pem = key:ToPem()
            local loaded = assert(Certificate.LoadKey(pem))
            return pem:match('^-----BEGIN PRIVATE KEY-----') and (loaded:GetPublicPem() == key:GetPublicPem() and loaded:GetType() or 'differs') or 'bad header'
        ");
        r.String.ShouldBe(type);
    }

    [Fact]
    public async Task LoadKey_ReadsTraditionalPem()
    {
        using RSA rsa = RSA.Create(2048);
        using ECDsa ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local rsa = assert(Certificate.LoadKey([[{rsa.ExportRSAPrivateKeyPem()}]]))
            local ec = assert(Certificate.LoadKey([[{ec.ExportECPrivateKeyPem()}]]))
            return rsa:GetType() .. '|' .. ec:GetType()
        ");
        r.String.ShouldBe("rsa|ec");
    }

    [Fact]
    public async Task LoadKey_NotAKey_ReturnsNilAndError()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local a, aerr = Certificate.LoadKey('hello')
            local b, berr = Certificate.LoadKey('')
            return tostring(a) .. '|' .. aerr .. '|' .. tostring(b) .. '|' .. berr
        ");
        r.String.ShouldStartWith("nil|Certificate.LoadKey: not a private key");
        r.String.ShouldContain("|nil|Certificate.LoadKey: not a private key");
    }

    // Passwords
    [Fact]
    public async Task ToPem_WithPassword_IsEncryptedAndNeedsThePassword()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey({ Type = 'rsa', Bits = 2048 })
            local pem = key:ToPem('hunter2')
            local header = pem:match('^-----BEGIN ([A-Z ]+)-----')
            local right = Certificate.LoadKey(pem, 'hunter2')
            local none, noneErr = Certificate.LoadKey(pem)
            local wrong, wrongErr = Certificate.LoadKey(pem, 'hunter3')
            return header .. '|' .. tostring(right ~= nil and right:GetPublicPem() == key:GetPublicPem())
                .. '|' .. tostring(none) .. '|' .. noneErr
                .. '|' .. tostring(wrong) .. '|' .. wrongErr:sub(1, 50)
        ");
        r.String.ShouldBe(
            "ENCRYPTED PRIVATE KEY|true"
            + "|nil|Certificate.LoadKey: the key is encrypted, a password is needed"
            + "|nil|Certificate.LoadKey: wrong password or damaged key");
    }

    [Fact]
    public async Task Password_EmptyOrNotAString_Raises()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey()
            local out = {}
            for _, password in ipairs({ '', 5, true }) do
                local ok = pcall(key.ToPem, key, password)
                out[#out + 1] = tostring(ok)
            end
            return table.concat(out, ' ')
        ");
        r.String.ShouldBe("false false false");
    }

    // .NET cross-checks
    [Fact]
    public async Task EcKey_IsUsableByDotNet()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey({ Type = 'ec', Curve = 'P-384' })
            return key:ToPem() .. '\0' .. key:ToPem('pw') .. '\0' .. key:GetPublicPem()
        ");
        string[] parts = r.String!.Split('\0');

        using ECDsa privateKey = ECDsa.Create();
        privateKey.ImportFromPem(parts[0]);
        using ECDsa encryptedKey = ECDsa.Create();
        encryptedKey.ImportFromEncryptedPem(parts[1], "pw");
        using ECDsa publicKey = ECDsa.Create();
        publicKey.ImportFromPem(parts[2]);

        byte[] data = [1, 2, 3];
        publicKey.VerifyData(data, privateKey.SignData(data, HashAlgorithmName.SHA384), HashAlgorithmName.SHA384).ShouldBeTrue();
        publicKey.VerifyData(data, encryptedKey.SignData(data, HashAlgorithmName.SHA384), HashAlgorithmName.SHA384).ShouldBeTrue();
        privateKey.KeySize.ShouldBe(384);
    }

    [Fact]
    public async Task RsaKey_IsUsableByDotNet()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey({ Type = 'rsa', Bits = 2048 })
            return key:ToPem() .. '\0' .. key:ToPem('pw') .. '\0' .. key:GetPublicPem()
        ");
        string[] parts = r.String!.Split('\0');

        using RSA privateKey = RSA.Create();
        privateKey.ImportFromPem(parts[0]);
        using RSA encryptedKey = RSA.Create();
        encryptedKey.ImportFromEncryptedPem(parts[1], "pw");
        using RSA publicKey = RSA.Create();
        publicKey.ImportFromPem(parts[2]);

        byte[] data = [1, 2, 3];
        publicKey.VerifyData(data, privateKey.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).ShouldBeTrue();
        publicKey.VerifyData(data, encryptedKey.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).ShouldBeTrue();
        privateKey.KeySize.ShouldBe(2048);
    }

    [Fact]
    public async Task DotNetKeys_LoadIntoTheModule()
    {
        using RSA rsa = RSA.Create(2048);
        using ECDsa ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string encryptedPem = rsa.ExportEncryptedPkcs8PrivateKeyPem("pw", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10000));
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local rsa = assert(Certificate.LoadKey([[{rsa.ExportPkcs8PrivateKeyPem()}]]))
            local ec = assert(Certificate.LoadKey([[{ec.ExportPkcs8PrivateKeyPem()}]]))
            local rsaEnc = assert(Certificate.LoadKey([[{encryptedPem}]], 'pw'))
            return rsa:GetPublicPem() .. '\0' .. ec:GetPublicPem() .. '\0' .. rsaEnc:GetPublicPem()
        ");
        string[] parts = r.String!.Split('\0');

        parts[0].Trim().ShouldBe(rsa.ExportSubjectPublicKeyInfoPem().Trim());
        parts[1].Trim().ShouldBe(ec.ExportSubjectPublicKeyInfoPem().Trim());
        parts[2].Trim().ShouldBe(rsa.ExportSubjectPublicKeyInfoPem().Trim());
    }

    [Fact]
    public async Task ToString_NeverShowsKeyMaterial()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey()
            local ok, err = pcall(key.ToPem, key, '')
            return tostring(key) .. '|' .. tostring(err)
        ");
        r.String.ShouldStartWith("PrivateKey (");
        r.String.ShouldNotContain("PRIVATE KEY");
    }
}

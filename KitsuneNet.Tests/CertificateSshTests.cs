using KitsuneNet;
using Shouldly;
using System.Diagnostics;
using Xunit;

namespace KitsuneNet.Tests;

/// <summary>
/// Tests for the Certificate module's SSH support, cross-checked with ssh-keygen. The
/// ssh-keygen tests are skipped where the tool is not installed.
/// </summary>
[Collection("KitsuneSequential")]
public sealed class CertificateSshTests
{
    // Module output read by ssh-keygen
    [SkippableTheory]
    [InlineData("ed25519")]
    [InlineData("rsa")]
    [InlineData("ec")]
    [InlineData("ec384")]
    public async Task ToOpenSsh_IsReadBySshKeygen(string type)
    {
        string? tool = FindSshKeygen();
        Skip.If(tool == null, "ssh-keygen is not installed");
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local key = Certificate.GenerateKey({KeyOptions(type)})
            return key:ToOpenSsh() .. '\0' .. key:GetPublicSsh() .. '\0' .. key:GetFingerprint()
        ");
        string[] parts = r.String!.Split('\0');
        string directory = NewTempDirectory();
        try
        {
            string privatePath = Path.Combine(directory, "key");
            File.WriteAllText(privatePath, parts[0].Replace("\r\n", "\n"));
            RestrictToOwner(privatePath);
            string publicPath = Path.Combine(directory, "key.pub");
            File.WriteAllText(publicPath, parts[1] + "\n");

            (int code, string derived) = RunSshKeygen(tool, "-y", "-f", privatePath);
            code.ShouldBe(0, derived);
            PublicLineWithoutComment(derived).ShouldBe(parts[1]);

            (int fingerprintCode, string fingerprint) = RunSshKeygen(tool, "-l", "-f", publicPath);
            fingerprintCode.ShouldBe(0, fingerprint);
            fingerprint.Split(' ')[1].ShouldBe(parts[2]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [SkippableTheory]
    [InlineData("ed25519")]
    [InlineData("rsa")]
    [InlineData("ec")]
    [InlineData("ec384")]
    public async Task ToOpenSsh_WithPassword_IsReadBySshKeygen(string type)
    {
        string? tool = FindSshKeygen();
        Skip.If(tool == null, "ssh-keygen is not installed");
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local key = Certificate.GenerateKey({KeyOptions(type)})
            return key:ToOpenSsh('correct horse') .. '\0' .. key:GetPublicSsh()
        ");
        string[] parts = r.String!.Split('\0');
        string directory = NewTempDirectory();
        try
        {
            string privatePath = Path.Combine(directory, "key");
            File.WriteAllText(privatePath, parts[0].Replace("\r\n", "\n"));
            RestrictToOwner(privatePath);

            (int code, string derived) = RunSshKeygen(tool, "-y", "-P", "correct horse", "-f", privatePath);
            code.ShouldBe(0, derived);
            PublicLineWithoutComment(derived).ShouldBe(parts[1]);

            (int wrongCode, _) = RunSshKeygen(tool, "-y", "-P", "wrong", "-f", privatePath);
            wrongCode.ShouldNotBe(0);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    // ssh-keygen output read by the module
    [SkippableTheory]
    [InlineData("ed25519", "256")]
    [InlineData("rsa", "2048")]
    [InlineData("ecdsa", "256")]
    [InlineData("ecdsa", "384")]
    public async Task LoadKey_ReadsSshKeygenKeys(string type, string bits)
    {
        string? tool = FindSshKeygen();
        Skip.If(tool == null, "ssh-keygen is not installed");
        string directory = NewTempDirectory();
        try
        {
            foreach (string password in new[] { string.Empty, "s3cret pass" })
            {
                string privatePath = Path.Combine(directory, "key" + password.Length);
                (int code, string generated) = RunSshKeygen(
                    tool, "-q", "-t", type, "-b", bits, "-N", password, "-C", "test", "-f", privatePath);
                code.ShouldBe(0, generated);

                string privateText = File.ReadAllText(privatePath);
                string publicLine = File.ReadAllText(privatePath + ".pub");
                using KitsuneEngine engine = new();
                LuaValue r = await engine.ExecuteStringAsync($@"
                    local key = assert(Certificate.LoadKey([[{privateText}]], {(password.Length == 0 ? "nil" : $"'{password}'")}))
                    return key:GetPublicSsh()
                ");
                r.String.ShouldBe(PublicLineWithoutComment(publicLine));
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    // Self-contained
    [Theory]
    [InlineData("ed25519")]
    [InlineData("rsa")]
    [InlineData("ec")]
    [InlineData("ec384")]
    public async Task ToOpenSsh_RoundTripsThroughLoadKey(string type)
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync($@"
            local key = Certificate.GenerateKey({KeyOptions(type)})
            local plain = assert(Certificate.LoadKey(key:ToOpenSsh()))
            local encrypted = assert(Certificate.LoadKey(key:ToOpenSsh('pw'), 'pw'))
            return tostring(plain:GetPublicPem() == key:GetPublicPem() and plain:ToPem() == key:ToPem())
                .. '|' .. tostring(encrypted:GetPublicPem() == key:GetPublicPem() and encrypted:ToPem() == key:ToPem())
        ");
        r.String.ShouldBe("true|true");
    }

    [Fact]
    public async Task ToOpenSsh_Header_AndEncryptedMarker()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey({ Type = 'ed25519' })
            local plain = key:ToOpenSsh()
            local encrypted = key:ToOpenSsh('pw')
            return plain:match('^-----BEGIN OPENSSH PRIVATE KEY-----\n') ~= nil and plain:match('-----END OPENSSH PRIVATE KEY-----\n$') ~= nil
                and encrypted ~= plain
        ");
        r.Boolean.ShouldBeTrue();
    }

    [Fact]
    public async Task LoadKey_EncryptedOpenSsh_WithoutOrWithWrongPassword_ReturnsNilAndError()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey({ Type = 'ed25519' })
            local text = key:ToOpenSsh('pw')
            local a, aerr = Certificate.LoadKey(text)
            local b, berr = Certificate.LoadKey(text, 'nope')
            return tostring(a) .. '|' .. aerr .. '|' .. tostring(b) .. '|' .. berr
        ");
        r.String.ShouldBe(
            "nil|Certificate.LoadKey: the key is encrypted, a password is needed"
            + "|nil|Certificate.LoadKey: wrong password or damaged key");
    }

    [Fact]
    public async Task LoadKey_DamagedOpenSsh_ReturnsNilAndError()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local key = Certificate.GenerateKey({ Type = 'ec' })
            local text = key:ToOpenSsh()
            local cut = text:sub(1, 120) .. '\n-----END OPENSSH PRIVATE KEY-----\n'
            local a, aerr = Certificate.LoadKey(cut)
            local b, berr = Certificate.LoadKey('-----BEGIN OPENSSH PRIVATE KEY-----\n!!!\n-----END OPENSSH PRIVATE KEY-----\n')
            return tostring(a) .. '|' .. aerr .. '|' .. tostring(b) .. '|' .. berr
        ");
        r.String.ShouldBe("nil|Certificate.LoadKey: damaged key|nil|Certificate.LoadKey: damaged key");
    }

    [Fact]
    public async Task GetPublicSsh_HasTheExpectedAlgorithmPrefix()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local out = {}
            for _, options in ipairs({
                { Type = 'ed25519' }, { Type = 'rsa', Bits = 2048 },
                { Type = 'ec' }, { Type = 'ec', Curve = 'P-384' } }) do
                out[#out + 1] = Certificate.GenerateKey(options):GetPublicSsh():match('^(%S+) ')
            end
            return table.concat(out, ' ')
        ");
        r.String.ShouldBe("ssh-ed25519 ssh-rsa ecdsa-sha2-nistp256 ecdsa-sha2-nistp384");
    }

    [Fact]
    public async Task GetFingerprint_HasTheSha256Form()
    {
        using KitsuneEngine engine = new();
        LuaValue r = await engine.ExecuteStringAsync(@"
            local fingerprint = Certificate.GenerateKey({ Type = 'ed25519' }):GetFingerprint()
            return fingerprint:match('^SHA256:[A-Za-z0-9+/]+$') ~= nil and #fingerprint == 7 + 43
        ");
        r.Boolean.ShouldBeTrue();
    }

    // Helpers
    private static string? FindSshKeygen()
    {
        string name = OperatingSystem.IsWindows() ? "ssh-keygen.exe" : "ssh-keygen";
        string[] directories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator);
        foreach (string directory in directories)
        {
            if (directory.Length == 0)
            {
                continue;
            }
            string candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        string windowsOpenSsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", name);
        return File.Exists(windowsOpenSsh) ? windowsOpenSsh : null;
    }

    private static (int ExitCode, string Output) RunSshKeygen(string? tool, params string[] arguments)
    {
        ProcessStartInfo info = new(tool!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        using Process process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output.Trim());
    }

    // ssh-keygen ignores a private key file that other users can read.
    private static void RestrictToOwner(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static string NewTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "kitsune-ssh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string KeyOptions(string type) => type switch
    {
        "ec" => "{ Type = 'ec' }",
        "ec384" => "{ Type = 'ec', Curve = 'P-384' }",
        "rsa" => "{ Type = 'rsa', Bits = 2048 }",
        _ => "{ Type = 'ed25519' }",
    };

    private static string PublicLineWithoutComment(string line)
    {
        string[] parts = line.Trim().Split(' ');
        return parts[0] + " " + parts[1];
    }
}

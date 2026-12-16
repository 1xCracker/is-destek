using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Shared;
using Xunit.Abstractions;

namespace Shared.Tests;

public class KeyDerivationTests
{
    private readonly ITestOutputHelper _output;
    public KeyDerivationTests(ITestOutputHelper output) => _output = output;

    private static readonly byte[] Pw = Encoding.UTF8.GetBytes("123456789012");

    [Fact]
    public void Argon2id_is_deterministic_for_same_inputs()
    {
        var a = KeyDerivation.Argon2id(Pw, "label-a", 40);
        var b = KeyDerivation.Argon2id(Pw, "label-a", 40);
        Assert.Equal(40, a.Length);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Argon2id_differs_for_different_salt_label()
    {
        var a = KeyDerivation.Argon2id(Pw, "label-a", 40);
        var b = KeyDerivation.Argon2id(Pw, "label-b", 40);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Argon2id_differs_for_different_password()
    {
        var a = KeyDerivation.Argon2id(Pw, "label-a", 32);
        var b = KeyDerivation.Argon2id(Encoding.UTF8.GetBytes("123456789013"), "label-a", 32);
        Assert.NotEqual(a, b);
    }

    // Known answer: pins the Konscious 1.3.1 Argon2id parameters (m=65536 KiB, t=3, p=1,
    // version 0x13) and the salt rule (salt = first 16 bytes of SHA-256(UTF-8(label))).
    // Any change to the library, parameters or salt rule breaks this test on purpose, because
    // both peers (and the relay routing hash) must derive identical values.
    // Cross-checked against BouncyCastle's independent Argon2 implementation below.
    private const string KnownAnswerHex = "68f2d3a1c93fce718db464da9ec2b9e30190a2945fa49558a6ffd0d29f31d5bc";

    [Fact]
    public void Argon2id_known_answer()
    {
        var actual = KeyDerivation.Argon2id(Encoding.UTF8.GetBytes("000000000000"), "remote-support-v1-route", 32);
        Assert.Equal(KnownAnswerHex, Convert.ToHexString(actual).ToLowerInvariant());
    }

    [Fact]
    public void Known_answer_matches_independent_bouncycastle_argon2id()
    {
        byte[] salt = SHA256.HashData(Encoding.UTF8.GetBytes("remote-support-v1-route"))[..16];
        var p = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
            .WithVersion(Argon2Parameters.Version13)
            .WithMemoryAsKB(65536).WithIterations(3).WithParallelism(1)
            .WithSalt(salt).Build();
        var gen = new Argon2BytesGenerator();
        gen.Init(p);
        var output = new byte[32];
        gen.GenerateBytes(Encoding.UTF8.GetBytes("000000000000"), output);
        Assert.Equal(KnownAnswerHex, Convert.ToHexString(output).ToLowerInvariant());
    }

    // RFC 9106 section 5.3 Argon2id test vector (version 19, m=32 KiB, t=3, p=4, 32-byte tag,
    // with secret and associated data), copied from https://www.rfc-editor.org/rfc/rfc9106.txt.
    // Confirms the Konscious library itself computes standard Argon2id.
    [Fact]
    public void Konscious_matches_rfc9106_argon2id_vector()
    {
        using var argon = new Konscious.Security.Cryptography.Argon2id(Enumerable.Repeat((byte)0x01, 32).ToArray())
        {
            Salt = Enumerable.Repeat((byte)0x02, 16).ToArray(),
            KnownSecret = Enumerable.Repeat((byte)0x03, 8).ToArray(),
            AssociatedData = Enumerable.Repeat((byte)0x04, 12).ToArray(),
            MemorySize = 32,
            Iterations = 3,
            DegreeOfParallelism = 4,
        };
        Assert.Equal(
            "0d640df58d78766c08c037a34a8b53c9d01ef0452d75b65eb52520e96b01e659",
            Convert.ToHexString(argon.GetBytes(32)).ToLowerInvariant());
    }

    [Fact]
    public void Argon2id_single_call_wall_time()
    {
        var sw = Stopwatch.StartNew();
        KeyDerivation.Argon2id(Pw, "remote-support-v1-spake2", 40);
        sw.Stop();
        _output.WriteLine($"Argon2id (m=65536 KiB, t=3, p=1, 40 bytes) wall time: {sw.ElapsedMilliseconds} ms");
    }
}

using System.Diagnostics;
using System.Text;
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

    [Fact]
    public void Argon2id_single_call_wall_time()
    {
        var sw = Stopwatch.StartNew();
        KeyDerivation.Argon2id(Pw, "remote-support-v1-spake2", 40);
        sw.Stop();
        _output.WriteLine($"Argon2id (m=65536 KiB, t=3, p=1, 40 bytes) wall time: {sw.ElapsedMilliseconds} ms");
    }
}

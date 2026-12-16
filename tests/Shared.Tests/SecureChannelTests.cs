using System.Security.Cryptography;
using Shared;

namespace Shared.Tests;

public class SecureChannelTests
{
    private static byte[] Key(byte fill = 7) => Enumerable.Repeat(fill, 32).ToArray();

    [Fact]
    public void Seal_open_roundtrip_and_tamper_detected()
    {
        var key = new byte[32];
        var a = new SecureChannel(key, isClient: true);
        var b = new SecureChannel(key, isClient: false);
        var box = a.Seal(new byte[] { 9, 9 });
        Assert.Equal(new byte[] { 9, 9 }, b.Open(box));
        box[^1] ^= 1;
        Assert.Throws<CryptographicException>(() => b.Open(box));
    }

    [Theory]
    [InlineData(0)]   // counter byte
    [InlineData(8)]   // ciphertext byte
    [InlineData(-1)]  // tag byte
    public void Tampered_fresh_message_rejected_and_does_not_advance_counter(int index)
    {
        var a = new SecureChannel(Key(), isClient: true);
        var b = new SecureChannel(Key(), isClient: false);
        var box = a.Seal(new byte[] { 1, 2, 3 });
        var bad = (byte[])box.Clone();
        bad[index < 0 ? bad.Length + index : index] ^= 0x80;
        Assert.Throws<CryptographicException>(() => b.Open(bad));
        Assert.Equal(new byte[] { 1, 2, 3 }, b.Open(box));
    }

    [Fact]
    public void Bidirectional_traffic_works()
    {
        var c = new SecureChannel(Key(), isClient: true);
        var s = new SecureChannel(Key(), isClient: false);
        for (byte i = 0; i < 5; i++)
        {
            Assert.Equal(new[] { i }, s.Open(c.Seal(new[] { i })));
            Assert.Equal(new[] { (byte)(i + 100) }, c.Open(s.Seal(new[] { (byte)(i + 100) })));
        }
    }

    [Fact]
    public void Empty_plaintext_roundtrips()
    {
        var c = new SecureChannel(Key(), isClient: true);
        var s = new SecureChannel(Key(), isClient: false);
        Assert.Empty(s.Open(c.Seal(ReadOnlySpan<byte>.Empty)));
    }

    [Fact]
    public void Replayed_message_rejected()
    {
        var c = new SecureChannel(Key(), isClient: true);
        var s = new SecureChannel(Key(), isClient: false);
        var box = c.Seal(new byte[] { 1 });
        s.Open(box);
        Assert.Throws<CryptographicException>(() => s.Open(box));
    }

    [Fact]
    public void Out_of_order_message_rejected()
    {
        var c = new SecureChannel(Key(), isClient: true);
        var s = new SecureChannel(Key(), isClient: false);
        var first = c.Seal(new byte[] { 1 });
        var second = c.Seal(new byte[] { 2 });
        Assert.Throws<CryptographicException>(() => s.Open(second));
        Assert.Equal(new byte[] { 1 }, s.Open(first));
        Assert.Equal(new byte[] { 2 }, s.Open(second));
    }

    [Fact]
    public void Reflected_message_rejected()
    {
        // A message sealed by the client must not be accepted by the client itself.
        var c = new SecureChannel(Key(), isClient: true);
        Assert.Throws<CryptographicException>(() => c.Open(c.Seal(new byte[] { 1 })));
    }

    [Fact]
    public void Same_plaintext_produces_different_ciphertext()
    {
        var c = new SecureChannel(Key(), isClient: true);
        Assert.NotEqual(c.Seal(new byte[] { 5, 5, 5 }), c.Seal(new byte[] { 5, 5, 5 }));
    }

    [Fact]
    public void Wrong_key_rejected()
    {
        var c = new SecureChannel(Key(1), isClient: true);
        var s = new SecureChannel(Key(2), isClient: false);
        Assert.Throws<CryptographicException>(() => s.Open(c.Seal(new byte[] { 1 })));
    }

    [Fact]
    public void Truncated_message_rejected()
    {
        var s = new SecureChannel(Key(), isClient: false);
        Assert.Throws<CryptographicException>(() => s.Open(new byte[23]));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(33)]
    public void Key_must_be_32_bytes(int len)
        => Assert.Throws<ArgumentException>(() => new SecureChannel(new byte[len], isClient: true));
}

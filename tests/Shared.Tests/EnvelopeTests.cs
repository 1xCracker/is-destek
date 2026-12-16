using Shared;

namespace Shared.Tests;

public class EnvelopeTests
{
    [Fact]
    public void Serialize_then_parse_roundtrips()
    {
        var env = new Envelope(MessageType.Ciphertext, "abc", new byte[] { 1, 2, 3 });
        var back = Envelope.Parse(env.Serialize());
        Assert.Equal(env, back);
    }

    [Fact]
    public void Roundtrips_empty_payload_and_empty_session_id()
    {
        var env = new Envelope(MessageType.Close, "", Array.Empty<byte>());
        Assert.Equal(env, Envelope.Parse(env.Serialize()));
    }

    [Fact]
    public void Roundtrips_unicode_session_id()
    {
        var env = new Envelope(MessageType.Hello, "oturum-ğüş", new byte[] { 9 });
        Assert.Equal(env, Envelope.Parse(env.Serialize()));
    }

    [Fact]
    public void Serialize_layout_is_type_len_id_payload()
    {
        var bytes = new Envelope(MessageType.Joined, "ab", new byte[] { 7, 8 }).Serialize();
        Assert.Equal(new byte[] { (byte)MessageType.Joined, 2, (byte)'a', (byte)'b', 7, 8 }, bytes);
    }

    [Fact]
    public void Enum_order_is_fixed()
    {
        Assert.Equal(0, (int)MessageType.Hello);
        Assert.Equal(1, (int)MessageType.Joined);
        Assert.Equal(2, (int)MessageType.Spake);
        Assert.Equal(3, (int)MessageType.Ciphertext);
        Assert.Equal(4, (int)MessageType.Error);
        Assert.Equal(5, (int)MessageType.Close);
    }

    [Fact]
    public void Parse_throws_on_empty() => Assert.Throws<FormatException>(() => Envelope.Parse(Array.Empty<byte>()));

    [Fact]
    public void Parse_throws_on_single_byte() => Assert.Throws<FormatException>(() => Envelope.Parse(new byte[] { 0 }));

    [Fact]
    public void Parse_throws_on_truncated_session_id() => Assert.Throws<FormatException>(() => Envelope.Parse(new byte[] { 0, 5, 1, 2 }));

    [Fact]
    public void Parse_throws_on_unknown_type() => Assert.Throws<FormatException>(() => Envelope.Parse(new byte[] { 99, 0 }));

    [Fact]
    public void Parse_throws_on_invalid_utf8_session_id() => Assert.Throws<FormatException>(() => Envelope.Parse(new byte[] { 0, 1, 0xFF }));

    [Fact]
    public void Parse_throws_on_null() => Assert.Throws<FormatException>(() => Envelope.Parse(null!));

    [Fact]
    public void Serialize_throws_when_session_id_exceeds_255_bytes()
        => Assert.Throws<InvalidOperationException>(() => new Envelope(MessageType.Hello, new string('a', 256), Array.Empty<byte>()).Serialize());
}

public class MessageTypeValueTests
{
    [Fact]
    public void Numeric_values_are_stable_and_Create_is_appended()
    {
        Assert.Equal(0, (int)MessageType.Hello);
        Assert.Equal(1, (int)MessageType.Joined);
        Assert.Equal(2, (int)MessageType.Spake);
        Assert.Equal(3, (int)MessageType.Ciphertext);
        Assert.Equal(4, (int)MessageType.Error);
        Assert.Equal(5, (int)MessageType.Close);
        Assert.Equal(6, (int)MessageType.Create);
        Assert.Equal(7, (int)MessageType.Created);
    }
}

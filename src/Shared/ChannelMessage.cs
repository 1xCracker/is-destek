using System.Buffers.Binary;
using System.Drawing;

namespace Shared;

/// <summary>Kinds of plaintext messages carried inside a SecureChannel record.</summary>
public enum ChannelMessageKind : byte
{
    /// <summary>Client to support: one <see cref="TileFrame"/>.</summary>
    Tile = 1,
    /// <summary>Support to client: one 18-byte <see cref="InputEvent"/>.</summary>
    Input = 2,
    /// <summary>Client to support: 1 byte of flags (<see cref="ChannelMessage.ViewFlag"/>, <see cref="ChannelMessage.ControlFlag"/>).</summary>
    Access = 3,
    /// <summary>Client to support: the last input could not be injected (UAC / secure desktop). Empty body.</summary>
    InputBlocked = 4,
    /// <summary>Client to support: captured monitor size, two little-endian int32 (width, height).</summary>
    ScreenInfo = 5,
    /// <summary>Client to support: the customer is using their own mouse or keyboard, remote input is paused. Empty body.</summary>
    InputPaused = 6,
}

/// <summary>
/// Plaintext framing inside SecureChannel records (a new layer; the Envelope and relay formats are
/// unchanged): [kind byte][body]. The relay only ever sees the sealed record in a Ciphertext envelope.
/// </summary>
public static class ChannelMessage
{
    public const byte ViewFlag = 1;
    public const byte ControlFlag = 2;

    public static byte[] Encode(ChannelMessageKind kind, ReadOnlySpan<byte> body)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        var result = new byte[1 + body.Length];
        result[0] = (byte)kind;
        body.CopyTo(result.AsSpan(1));
        return result;
    }

    public static (ChannelMessageKind Kind, byte[] Body) Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 1) throw new FormatException("Channel message is empty.");
        var kind = (ChannelMessageKind)data[0];
        if (!Enum.IsDefined(kind)) throw new FormatException("Unknown channel message kind.");
        return (kind, data[1..].ToArray());
    }

    public static byte[] AccessBody(bool view, bool control)
        => [(byte)((view ? ViewFlag : 0) | (control ? ControlFlag : 0))];

    public static byte[] ScreenInfoBody(Size size)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(b, size.Width);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), size.Height);
        return b;
    }

    public static Size DecodeScreenInfo(ReadOnlySpan<byte> body)
    {
        if (body.Length != 8) throw new FormatException("ScreenInfo must be 8 bytes.");
        int w = BinaryPrimitives.ReadInt32LittleEndian(body);
        int h = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
        if (w <= 0 || h <= 0) throw new FormatException("ScreenInfo size must be positive.");
        return new Size(w, h);
    }
}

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
    /// <summary>Client to support: the monitors that can be captured. Body: count byte, then per monitor x, y, width, height as four little-endian int32 (16 bytes). Index = position.</summary>
    MonitorList = 7,
    /// <summary>Support to client: capture this monitor from now on. Body: one byte, the index from MonitorList.</summary>
    SelectMonitor = 8,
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

    public const int MaxMonitors = 16;

    /// <summary>Screen list the customer can share: count, the index being captured now, then per screen four int32 (x, y, width, height).</summary>
    public static byte[] MonitorListBody(IReadOnlyList<Rectangle> monitors, int current)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        if (monitors.Count is < 1 or > MaxMonitors) throw new ArgumentOutOfRangeException(nameof(monitors));
        if (current < 0 || current >= monitors.Count) throw new ArgumentOutOfRangeException(nameof(current));
        var b = new byte[2 + 16 * monitors.Count];
        b[0] = (byte)monitors.Count;
        b[1] = (byte)current;
        for (int i = 0; i < monitors.Count; i++)
        {
            var r = monitors[i];
            int o = 2 + 16 * i;
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(o), r.X);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(o + 4), r.Y);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(o + 8), r.Width);
            BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(o + 12), r.Height);
        }
        return b;
    }

    /// <summary>Strict parse: wrong length, zero monitors, or an empty rectangle is a protocol error.</summary>
    public static MonitorListInfo DecodeMonitorList(ReadOnlySpan<byte> body)
    {
        if (body.Length < 2) throw new FormatException("MonitorList is too short.");
        int count = body[0];
        int current = body[1];
        if (count < 1 || count > MaxMonitors || body.Length != 2 + 16 * count) throw new FormatException("MonitorList size mismatch.");
        if (current >= count) throw new FormatException("MonitorList current index out of range.");
        var list = new List<Rectangle>(count);
        for (int i = 0; i < count; i++)
        {
            int o = 2 + 16 * i;
            var r = new Rectangle(
                BinaryPrimitives.ReadInt32LittleEndian(body[o..]),
                BinaryPrimitives.ReadInt32LittleEndian(body[(o + 4)..]),
                BinaryPrimitives.ReadInt32LittleEndian(body[(o + 8)..]),
                BinaryPrimitives.ReadInt32LittleEndian(body[(o + 12)..]));
            if (r.Width <= 0 || r.Height <= 0 || r.Width > 16384 || r.Height > 16384) throw new FormatException("Monitor size out of range.");
            list.Add(r);
        }
        return new MonitorListInfo(list, current);
    }

    /// <summary>The customer's screens, and the index of the one being captured.</summary>
    public sealed record MonitorListInfo(IReadOnlyList<Rectangle> Screens, int Current);

    public static byte[] SelectMonitorBody(int index)
    {
        if (index is < 0 or >= MaxMonitors) throw new ArgumentOutOfRangeException(nameof(index));
        return [(byte)index];
    }

    public static int DecodeSelectMonitor(ReadOnlySpan<byte> body)
    {
        if (body.Length != 1 || body[0] >= MaxMonitors) throw new FormatException("SelectMonitor must be one byte below 16.");
        return body[0];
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

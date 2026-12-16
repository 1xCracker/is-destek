using System.Buffers.Binary;

namespace Shared;

public enum InputKind : byte { MouseMove = 0, MouseButton = 1, Wheel = 2, Key = 3, Text = 4 }

/// <summary>
/// One remote-control input event. Wire format is fixed 18 bytes, little-endian:
///   [0]      Kind   (byte)
///   [1..4]   X      (int32)  normalized [0,65535] across the selected monitor
///   [5..8]   Y      (int32)  normalized [0,65535] across the selected monitor
///   [9..12]  Button (int32)  MouseButton: 0=left 1=right 2=middle; Wheel: signed delta (120 = one notch)
///   [13..16] KeyCode(int32)  Key: Windows virtual-key code; Text: UTF-16 code unit
///   (Text: lone surrogates are not validated; Key: Button==1 marks an extended key such as numpad Enter)
///   [17]     Down   (byte)   0 or 1 (MouseButton/Key); ignored for other kinds
/// </summary>
public sealed record InputEvent(InputKind Kind, int X, int Y, int Button, int KeyCode, bool Down)
{
    public const int WireSize = 18;
    public const int NormMax = 65535;

    public byte[] Serialize()
    {
        var b = new byte[WireSize];
        b[0] = (byte)Kind;
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(1), X);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(5), Y);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(9), Button);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(13), KeyCode);
        b[17] = (byte)(Down ? 1 : 0);
        return b;
    }

    public static InputEvent Parse(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length != WireSize) throw new FormatException("Input event must be 18 bytes.");
        if (!Enum.IsDefined(typeof(InputKind), data[0])) throw new FormatException("Unknown input kind.");
        if (data[17] > 1) throw new FormatException("Invalid Down flag.");
        int x = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(1));
        int y = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(5));
        if (x < 0 || x > NormMax || y < 0 || y > NormMax) throw new FormatException("Coordinates out of range.");
        return new InputEvent((InputKind)data[0], x, y,
            BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(9)),
            BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(13)),
            data[17] == 1);
    }
}

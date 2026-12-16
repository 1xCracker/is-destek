using System.Text;

namespace Shared;

public sealed record Envelope(MessageType Type, string SessionId, byte[] Payload)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public byte[] Serialize()
    {
        var id = Encoding.UTF8.GetBytes(SessionId);
        if (id.Length > byte.MaxValue)
            throw new InvalidOperationException("Session id exceeds 255 bytes when UTF-8 encoded.");
        var result = new byte[2 + id.Length + Payload.Length];
        result[0] = (byte)Type;
        result[1] = (byte)id.Length;
        id.CopyTo(result, 2);
        Payload.CopyTo(result, 2 + id.Length);
        return result;
    }

    public static Envelope Parse(byte[] data)
    {
        if (data is null || data.Length < 2)
            throw new FormatException("Envelope too short.");
        if (!Enum.IsDefined(typeof(MessageType), (int)data[0]))
            throw new FormatException("Unknown message type.");
        int idLen = data[1];
        if (data.Length < 2 + idLen)
            throw new FormatException("Envelope truncated.");
        string id;
        try { id = StrictUtf8.GetString(data, 2, idLen); }
        catch (ArgumentException ex) { throw new FormatException("Invalid session id encoding.", ex); }
        var payload = data.AsSpan(2 + idLen).ToArray();
        return new Envelope((MessageType)data[0], id, payload);
    }

    public bool Equals(Envelope? other)
        => other is not null && Type == other.Type && SessionId == other.SessionId
           && Payload.AsSpan().SequenceEqual(other.Payload);

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Type);
        h.Add(SessionId);
        h.AddBytes(Payload);
        return h.ToHashCode();
    }
}

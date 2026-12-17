namespace Shared.Transport;

/// <summary>One relay connection carrying serialized <see cref="Envelope"/> frames. Shared by both apps.</summary>
public interface IRelayTransport : IAsyncDisposable
{
    Task SendAsync(byte[] frame, CancellationToken ct);

    /// <summary>One whole frame, or null when the connection was closed by the other end.</summary>
    Task<byte[]?> ReceiveAsync(CancellationToken ct);

    Task CloseAsync();
}

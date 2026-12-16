using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Shared;

/// <summary>
/// AES-256-GCM record layer over a SPAKE2-derived key.
/// Wire format: 8-byte big-endian counter || ciphertext || 16-byte tag.
/// Nonce = 4-byte direction prefix || 8-byte counter. Each direction has its own
/// counter starting at 0; records must arrive strictly in order, so a replayed,
/// dropped-then-later, or reordered record throws <see cref="CryptographicException"/>.
/// </summary>
public sealed class SecureChannel : IDisposable
{
    public const int KeySize = 32;
    private const int CounterSize = 8;
    private const int TagSize = 16;
    private const int NonceSize = 12;
    private const int Overhead = CounterSize + TagSize;

    private static readonly byte[] ClientToServer = "C2S1"u8.ToArray();
    private static readonly byte[] ServerToClient = "S2C1"u8.ToArray();

    private readonly AesGcm _aes;
    private readonly byte[] _sendPrefix;
    private readonly byte[] _recvPrefix;
    private readonly object _sendLock = new();
    private readonly object _recvLock = new();
    private ulong _sendCounter;
    private ulong _recvCounter;

    public SecureChannel(byte[] key, bool isClient)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != KeySize)
            throw new ArgumentException($"Key must be {KeySize} bytes.", nameof(key));
        _aes = new AesGcm(key, TagSize);
        _sendPrefix = isClient ? ClientToServer : ServerToClient;
        _recvPrefix = isClient ? ServerToClient : ClientToServer;
    }

    public byte[] Seal(ReadOnlySpan<byte> plaintext)
    {
        lock (_sendLock)
        {
            if (_sendCounter == ulong.MaxValue)
                throw new CryptographicException("Send counter exhausted; re-key required.");
            ulong counter = _sendCounter++;

            var output = new byte[Overhead + plaintext.Length];
            BinaryPrimitives.WriteUInt64BigEndian(output.AsSpan(0, CounterSize), counter);
            Span<byte> nonce = stackalloc byte[NonceSize];
            BuildNonce(nonce, _sendPrefix, counter);
            _aes.Encrypt(nonce, plaintext,
                output.AsSpan(CounterSize, plaintext.Length),
                output.AsSpan(CounterSize + plaintext.Length, TagSize));
            return output;
        }
    }

    public byte[] Open(ReadOnlySpan<byte> sealedRecord)
    {
        if (sealedRecord.Length < Overhead)
            throw new CryptographicException("Record too short.");

        lock (_recvLock)
        {
            ulong counter = BinaryPrimitives.ReadUInt64BigEndian(sealedRecord[..CounterSize]);
            if (counter != _recvCounter)
                throw new CryptographicException("Unexpected record counter (replay or reordering).");

            int ctLen = sealedRecord.Length - Overhead;
            var plaintext = new byte[ctLen];
            Span<byte> nonce = stackalloc byte[NonceSize];
            BuildNonce(nonce, _recvPrefix, counter);
            try
            {
                _aes.Decrypt(nonce,
                    sealedRecord.Slice(CounterSize, ctLen),
                    sealedRecord.Slice(CounterSize + ctLen, TagSize),
                    plaintext);
            }
            catch (AuthenticationTagMismatchException ex)
            {
                // Normalize to the documented contract type (plaintext is zeroed by AesGcm).
                throw new CryptographicException("Record authentication failed.", ex);
            }

            // Advance only after successful authentication.
            _recvCounter++;
            return plaintext;
        }
    }

    private static void BuildNonce(Span<byte> nonce, byte[] prefix, ulong counter)
    {
        prefix.CopyTo(nonce);
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
    }

    public void Dispose() => _aes.Dispose();
}

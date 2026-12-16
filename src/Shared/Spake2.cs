using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto.EC;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC.Multiplier;
using Org.BouncyCastle.Utilities;
using BigInteger = Org.BouncyCastle.Math.BigInteger;
using ECPoint = Org.BouncyCastle.Math.EC.ECPoint;

namespace Shared;

/// <summary>Outcome of <see cref="Spake2.Finish"/>: only this party's confirmation tag.</summary>
/// <remarks>
/// Send <see cref="ConfirmationTag"/> to the peer. The session key is never exposed here;
/// it is released only by a successful <see cref="Spake2.VerifyPeerConfirmation"/>.
/// </remarks>
public sealed class SpakeResult
{
    internal SpakeResult(byte[] confirmationTag) => ConfirmationTag = confirmationTag;

    /// <summary>This party's RFC 9382 key confirmation MAC (cA for the client, cB for the server).</summary>
    public byte[] ConfirmationTag { get; }
}

/// <summary>
/// SPAKE2 (RFC 9382), ciphersuite SPAKE2-P256-SHA256-HKDF-HMAC, using the RFC's
/// fixed M and N points. The client is party A (uses M), the other side is party B (uses N).
/// </summary>
public sealed class Spake2
{
    // RFC 9382 section 6, P-256 point generation seeds (SEC1 compressed).
    private const string MHex = "02886e2f97ace46e55ba9dd7242579f2993b64e16ef3dcab95afd497333d8fa12f";
    private const string NHex = "03d8bbd6c639c62937b04d997f38c3770719c629d7014d49a24b4f98baa1292b49";

    private const int ScalarLength = 32;
    private const int PointLength = 65; // SEC1 uncompressed

    internal const string ProtocolLabel = "remote-support-v1";
    private static readonly byte[] KeyInfo = Encoding.ASCII.GetBytes(ProtocolLabel);
    private static readonly byte[] ProtocolAad = Encoding.ASCII.GetBytes(ProtocolLabel);
    private const string PasswordSaltLabel = "remote-support-v1-spake2";
    private static readonly byte[] ClientIdentity = Encoding.ASCII.GetBytes("client");
    private static readonly byte[] ServerIdentity = Encoding.ASCII.GetBytes("server");

    private static readonly X9ECParameters Curve = CustomNamedCurves.GetByName("P-256");
    private static readonly ECPoint G = Curve.G;
    private static readonly BigInteger Order = Curve.N;
    private static readonly ECPoint M = Curve.Curve.DecodePoint(Convert.FromHexString(MHex));
    private static readonly ECPoint N = Curve.Curve.DecodePoint(Convert.FromHexString(NHex));

    private readonly bool _isA;
    private readonly BigInteger _w;
    private readonly BigInteger _scalar;
    private readonly byte[] _idA, _idB, _aad;
    private readonly byte[] _ownMessage;
    private byte[]? _expectedPeerTag;
    private byte[]? _pendingKey;
    private State _state = State.Started;

    private enum State { Started, AwaitingConfirmation, Released, Failed }

    /// <param name="password">The 12-digit session code (display form with hyphens/spaces accepted).</param>
    /// <param name="isClient">True for party A (customer client), false for party B.</param>
    public Spake2(string password, bool isClient)
        : this(DeriveW(password), RandomScalar(), isClient, ClientIdentity, ServerIdentity, ProtocolAad)
    {
    }

    /// <summary>Deterministic constructor for RFC 9382 test vectors.</summary>
    internal Spake2(byte[] w, byte[] scalar, bool isClient, byte[] idA, byte[] idB, byte[] aad)
        : this(new BigInteger(1, w), new BigInteger(1, scalar), isClient, idA, idB, aad)
    {
    }

    private Spake2(BigInteger w, BigInteger scalar, bool isClient, byte[] idA, byte[] idB, byte[] aad)
    {
        if (w.SignValue <= 0 || w.CompareTo(Order) >= 0)
            throw new ArgumentOutOfRangeException(nameof(w));
        if (scalar.SignValue <= 0 || scalar.CompareTo(Order) >= 0)
            throw new ArgumentOutOfRangeException(nameof(scalar));

        _isA = isClient;
        _w = w;
        _scalar = scalar;
        _idA = (byte[])idA.Clone();
        _idB = (byte[])idB.Clone();
        _aad = (byte[])aad.Clone();

        // pA = w*M + x*P   /   pB = w*N + y*P
        var blind = _isA ? M : N;
        var x = new FixedPointCombMultiplier().Multiply(G, _scalar);
        _ownMessage = x.Add(blind.Multiply(_w)).Normalize().GetEncoded(false);
    }

    /// <summary>Ke from RFC 9382 (exposed for test-vector verification only).</summary>
    internal byte[]? Ke { get; private set; }

    /// <summary>This party's public message (pA or pB), 65-byte SEC1 uncompressed point.</summary>
    public byte[] Start() => (byte[])_ownMessage.Clone();

    /// <summary>
    /// Processes the peer's message and returns this party's confirmation tag. The session key
    /// is held internally until <see cref="VerifyPeerConfirmation"/> succeeds.
    /// </summary>
    /// <exception cref="CryptographicException">The peer message is not a valid P-256 point.</exception>
    public SpakeResult Finish(byte[] peerMessage)
    {
        ArgumentNullException.ThrowIfNull(peerMessage);
        if (_state != State.Started)
            throw new InvalidOperationException("Finish may only be called once.");

        var peer = DecodePeerPoint(peerMessage);

        // A: K = h*x*(pB - w*N)   B: K = h*y*(pA - w*M)   (h = 1 for P-256)
        var peerBlind = _isA ? N : M;
        var k = peer.Subtract(peerBlind.Multiply(_w)).Multiply(_scalar).Normalize();
        if (k.IsInfinity)
            throw new CryptographicException("SPAKE2 produced the identity element.");

        byte[] pA = _isA ? _ownMessage : peerMessage;
        byte[] pB = _isA ? peerMessage : _ownMessage;
        byte[] tt = BuildTranscript(_idA, _idB, pA, pB, k.GetEncoded(false),
                                    BigIntegers.AsUnsignedByteArray(ScalarLength, _w));

        // Ke || Ka = Hash(TT)
        byte[] hash = SHA256.HashData(tt);
        byte[] ke = hash[..16];
        byte[] ka = hash[16..];

        // KcA || KcB = HKDF(Ka, salt = nil, info = "ConfirmationKeys" || AAD, L = 32)
        byte[] confInfo = [.. "ConfirmationKeys"u8, .. _aad];
        byte[] kc = HKDF.DeriveKey(HashAlgorithmName.SHA256, ka, 32, salt: [], info: confInfo);
        byte[] cA = HMACSHA256.HashData(kc[..16], tt);
        byte[] cB = HMACSHA256.HashData(kc[16..], tt);

        byte[] key = HKDF.DeriveKey(HashAlgorithmName.SHA256, ke, 32, salt: [], info: KeyInfo);

        CryptographicOperations.ZeroMemory(hash);
        CryptographicOperations.ZeroMemory(ka);
        CryptographicOperations.ZeroMemory(kc);
        CryptographicOperations.ZeroMemory(tt);

        Ke = ke;
        _expectedPeerTag = _isA ? cB : cA;
        _pendingKey = key;
        _state = State.AwaitingConfirmation;
        return new SpakeResult(_isA ? cA : cB);
    }

    /// <summary>
    /// Constant-time check of the peer's confirmation tag. On success the 32-byte session key
    /// (HKDF-SHA256(Ke, info "remote-support-v1")) is released through <paramref name="key"/>,
    /// exactly once. On failure <paramref name="key"/> is empty, all key material is zeroed and
    /// the instance becomes unusable. Either way, any later call throws.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <see cref="Finish"/> was not called, or verification was already attempted.
    /// </exception>
    public bool VerifyPeerConfirmation(ReadOnlySpan<byte> peerTag, out byte[] key)
    {
        if (_state == State.Started)
            throw new InvalidOperationException("Finish must be called first.");
        if (_state != State.AwaitingConfirmation)
            throw new InvalidOperationException("Peer confirmation was already checked; this exchange is closed.");

        bool ok = peerTag.Length == _expectedPeerTag!.Length
               && CryptographicOperations.FixedTimeEquals(peerTag, _expectedPeerTag);

        if (ok)
        {
            key = _pendingKey!;     // ownership moves to the caller
            _state = State.Released;
        }
        else
        {
            CryptographicOperations.ZeroMemory(_pendingKey);
            key = Array.Empty<byte>();
            _state = State.Failed;
        }
        _pendingKey = null;
        CryptographicOperations.ZeroMemory(_expectedPeerTag);
        if (Ke is not null) CryptographicOperations.ZeroMemory(Ke);
        return ok;
    }

    private static ECPoint DecodePeerPoint(byte[] message)
    {
        if (message.Length != PointLength || message[0] != 0x04)
            throw new CryptographicException("SPAKE2 peer message must be an uncompressed P-256 point.");
        ECPoint p;
        try
        {
            // BouncyCastle validates that the point lies on the curve.
            p = Curve.Curve.DecodePoint(message);
        }
        catch (ArgumentException ex)
        {
            throw new CryptographicException("SPAKE2 peer message is not a valid P-256 point.", ex);
        }
        if (p.IsInfinity || !p.IsValid())
            throw new CryptographicException("SPAKE2 peer message is not a valid P-256 point.");
        return p;
    }

    private static byte[] BuildTranscript(params byte[][] parts)
    {
        using var ms = new MemoryStream();
        Span<byte> len = stackalloc byte[8];
        foreach (var part in parts)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(len, (ulong)part.Length);
            ms.Write(len);
            ms.Write(part);
        }
        return ms.ToArray();
    }

    // w = Argon2id(UTF-8(code), "remote-support-v1-spake2", 40 bytes) mod n (Ruling 7).
    // RFC 9382 section 3.2: "w = MHF(pw) mod p", where the RFC (following NIST SP 800-56A r3)
    // suggests reducing a hash value 64 bits longer than needed to represent the group order,
    // to remove the modular bias. The P-256 order n is 256 bits; 40 bytes = 320 bits = 256 + 64,
    // so the bias of the big-endian output reduced mod n is at most 2^-64.
    private static BigInteger DeriveW(string password)
    {
        string code = SessionCode.Normalize(password);
        if (!SessionCode.IsValidFormat(code))
            throw new ArgumentException($"Password must be a {SessionCode.Length}-digit session code.", nameof(password));
        byte[] input = Encoding.UTF8.GetBytes(code);
        byte[] digest = KeyDerivation.Argon2id(input, PasswordSaltLabel, 40);
        var w = new BigInteger(1, digest).Mod(Order);
        CryptographicOperations.ZeroMemory(input);
        CryptographicOperations.ZeroMemory(digest);
        if (w.SignValue == 0) w = BigInteger.One; // probability ~2^-256
        return w;
    }

    private static BigInteger RandomScalar()
    {
        Span<byte> buf = stackalloc byte[ScalarLength];
        while (true)
        {
            RandomNumberGenerator.Fill(buf);
            var k = new BigInteger(1, buf.ToArray());
            if (k.SignValue > 0 && k.CompareTo(Order) < 0)
            {
                CryptographicOperations.ZeroMemory(buf);
                return k;
            }
        }
    }
}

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

/// <summary>Outcome of a SPAKE2 exchange.</summary>
/// <remarks>
/// <see cref="Key"/> must not be used until the peer's confirmation tag has been
/// checked with <see cref="Spake2.VerifyPeerConfirmation"/>; send
/// <see cref="ConfirmationTag"/> to the peer so it can do the same.
/// </remarks>
public sealed class SpakeResult
{
    internal SpakeResult(byte[] key, byte[] confirmationTag)
    {
        Key = key;
        ConfirmationTag = confirmationTag;
    }

    /// <summary>32-byte session key: HKDF-SHA256(Ke, info "remote-support-v1").</summary>
    public byte[] Key { get; }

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
    private static readonly byte[] PasswordDomain = Encoding.ASCII.GetBytes("remote-support-v1 SPAKE2 w");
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

    /// <param name="password">The 9-digit session code.</param>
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

    /// <summary>Processes the peer's message and derives the session key and confirmation tag.</summary>
    /// <exception cref="CryptographicException">The peer message is not a valid P-256 point.</exception>
    public SpakeResult Finish(byte[] peerMessage)
    {
        ArgumentNullException.ThrowIfNull(peerMessage);
        if (_expectedPeerTag is not null)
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
        return new SpakeResult(key, _isA ? cA : cB);
    }

    /// <summary>Constant-time check of the peer's confirmation tag. Call after <see cref="Finish"/>.</summary>
    public bool VerifyPeerConfirmation(byte[] peerTag)
    {
        ArgumentNullException.ThrowIfNull(peerTag);
        if (_expectedPeerTag is null)
            throw new InvalidOperationException("Finish must be called first.");
        return peerTag.Length == _expectedPeerTag.Length
            && CryptographicOperations.FixedTimeEquals(peerTag, _expectedPeerTag);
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

    // w = SHA-512(domain || code) mod n. 512 bits >= log2(n) + 64, per RFC 9382 section 3.2.
    // No memory-hard function: the code is single-use with no stored verifier, so the only
    // attack is one online guess per protocol run.
    private static BigInteger DeriveW(string password)
    {
        if (!SessionCode.IsValidFormat(password))
            throw new ArgumentException("Password must be a 9-digit session code.", nameof(password));
        byte[] input = [.. PasswordDomain, .. Encoding.ASCII.GetBytes(password)];
        byte[] digest = SHA512.HashData(input);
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

using System.Security.Cryptography;
using System.Text;

namespace Shared;

public static class SessionCode
{
    public const int Length = 12;
    private const long Limit = 1_000_000_000_000L;

    public static string Generate()
        => NextInt64(Limit).ToString("D12");

    // RandomNumberGenerator.GetInt64 does not exist in .NET 8; rejection sampling
    // over 63 random bits gives a uniform value in [0, limit).
    private static long NextInt64(long limit)
    {
        Span<byte> buf = stackalloc byte[8];
        long max = long.MaxValue - (long.MaxValue % limit);
        while (true)
        {
            RandomNumberGenerator.Fill(buf);
            long v = BitConverter.ToInt64(buf) & long.MaxValue;
            if (v < max) return v % limit;
        }
    }

    public static bool IsValidFormat(string code)
    {
        if (code is null || code.Length != Length) return false;
        foreach (var c in code)
            if (c < '0' || c > '9') return false;
        return true;
    }

    /// <summary>Groups of 4 separated by hyphens, e.g. 1234-5678-9012.</summary>
    public static string FormatForDisplay(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (!IsValidFormat(code))
            throw new ArgumentException("Session code must be exactly 12 ASCII digits.", nameof(code));
        return $"{code[..4]}-{code.Substring(4, 4)}-{code[8..]}";
    }

    /// <summary>Strips hyphens and spaces; callers must still check IsValidFormat.</summary>
    public static string Normalize(string input)
        => input is null ? string.Empty : new string(input.Where(c => c != '-' && c != ' ').ToArray());

    /// <summary>
    /// The only form of the code the relay ever sees: lowercase hex of Argon2id(UTF-8 of the normalized
    /// 12-digit code, salt label "remote-support-v1-route", 32 bytes) = 64 chars. Costly (~260 ms): clients
    /// compute it; the relay never does. Throws ArgumentException unless the normalized code is 12 digits.
    /// </summary>
    public static string HashForRouting(string code)
    {
        var normalized = Normalize(code);
        if (!IsValidFormat(normalized))
            throw new ArgumentException("Session code must be 12 digits.", nameof(code));
        var hash = KeyDerivation.Argon2id(Encoding.UTF8.GetBytes(normalized), "remote-support-v1-route", 32);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Exactly 64 lowercase hex characters.</summary>
    public static bool IsValidRoutingHash(string? hash)
    {
        if (hash is null || hash.Length != 64) return false;
        foreach (var c in hash)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        return true;
    }
}

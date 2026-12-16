using System.Security.Cryptography;
using System.Text;

namespace Shared;

public static class SessionCode
{
    public const int Length = 9;

    public static string Generate()
        => RandomNumberGenerator.GetInt32(0, 1_000_000_000).ToString("D9");

    public static bool IsValidFormat(string code)
    {
        if (code is null || code.Length != Length) return false;
        foreach (var c in code)
            if (c < '0' || c > '9') return false;
        return true;
    }

    /// <summary>
    /// The only form of the code the relay ever sees: lowercase hex SHA-256 of the UTF-8 code (64 chars).
    /// Clients send this in Hello; the raw code never leaves the client.
    /// </summary>
    public static string HashForRouting(string code)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))).ToLowerInvariant();

    public static bool IsValidRoutingHash(string? hash)
    {
        if (hash is null || hash.Length != 64) return false;
        foreach (var c in hash)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        return true;
    }
}

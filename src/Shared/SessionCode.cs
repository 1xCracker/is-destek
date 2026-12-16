using System.Security.Cryptography;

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
}

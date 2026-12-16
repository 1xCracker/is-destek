using System.Security.Cryptography;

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
        => string.Join('-', Enumerable.Range(0, (code.Length + 3) / 4)
            .Select(i => code.Substring(i * 4, Math.Min(4, code.Length - i * 4))));

    /// <summary>Strips hyphens and spaces; callers must still check IsValidFormat.</summary>
    public static string Normalize(string input)
        => input is null ? string.Empty : new string(input.Where(c => c != '-' && c != ' ').ToArray());
}

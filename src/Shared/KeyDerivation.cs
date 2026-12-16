using System.Security.Cryptography;
using System.Text;

namespace Shared;

/// <summary>
/// The single place where the project's password-hashing rule lives.
/// Argon2id, m = 65536 KiB (64 MiB), t = 3, p = 1.
/// Salt = first 16 bytes of SHA-256(UTF-8(saltLabel)).
/// </summary>
public static class KeyDerivation
{
    public const int MemorySizeKiB = 65536;
    public const int Iterations = 3;
    public const int DegreeOfParallelism = 1;
    public const int SaltLength = 16;

    public static byte[] Argon2id(byte[] password, string saltLabel, int outputBytes)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentException.ThrowIfNullOrEmpty(saltLabel);
        ArgumentOutOfRangeException.ThrowIfLessThan(outputBytes, 4);

        byte[] salt = SHA256.HashData(Encoding.UTF8.GetBytes(saltLabel))[..SaltLength];

        using var argon = new Konscious.Security.Cryptography.Argon2id(password)
        {
            Salt = salt,
            MemorySize = MemorySizeKiB,
            Iterations = Iterations,
            DegreeOfParallelism = DegreeOfParallelism,
        };
        return argon.GetBytes(outputBytes);
    }
}

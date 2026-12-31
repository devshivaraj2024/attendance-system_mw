using System.Security.Cryptography;
using System.Text;

namespace Attendance.Web.Services;

/// <summary>A freshly minted key. <see cref="PlainText"/> exists only in this object — it is never persisted.</summary>
public record IssuedApiKey(string KeyId, string PlainText, string Hash, string Salt);

/// <summary>
/// Issues and verifies agent API keys.
///
/// Key format is "<keyId>.<secret>". The keyId is stored in plaintext purely as
/// a lookup handle, so verifying a presented key is a single indexed row read
/// rather than a hash comparison against every agent. The secret is stored only
/// as a PBKDF2-SHA256 hash and cannot be recovered — a lost key is rotated, not
/// retrieved.
/// </summary>
public class ApiKeyService
{
    private const int KeyIdBytes = 12;
    private const int SecretBytes = 32;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    // Agent keys are 256 bits of CSPRNG output, not a human-chosen password, so
    // they carry no dictionary risk. This iteration count is about bounding the
    // cost of an offline attack on a stolen database, while keeping per-request
    // verification cheap enough for high-volume ingestion.
    private const int Iterations = 100_000;

    public IssuedApiKey Issue()
    {
        var keyId = ToBase64Url(RandomNumberGenerator.GetBytes(KeyIdBytes));
        var secret = ToBase64Url(RandomNumberGenerator.GetBytes(SecretBytes));
        var saltBytes = RandomNumberGenerator.GetBytes(SaltBytes);
        var salt = Convert.ToBase64String(saltBytes);
        var hash = Hash(secret, salt);

        return new IssuedApiKey(keyId, $"{keyId}.{secret}", hash, salt);
    }

    public string Hash(string secret, string salt)
    {
        var bytes = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(secret),
            Convert.FromBase64String(salt),
            Iterations,
            HashAlgorithmName.SHA256,
            HashBytes);

        return Convert.ToBase64String(bytes);
    }

    /// <summary>Splits a presented key into its lookup handle and secret. Returns false if malformed.</summary>
    public bool TryParse(string? presented, out string keyId, out string secret)
    {
        keyId = string.Empty;
        secret = string.Empty;

        if (string.IsNullOrWhiteSpace(presented)) return false;

        var parts = presented.Trim().Split('.', 2);
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0) return false;

        keyId = parts[0];
        secret = parts[1];
        return true;
    }

    public bool Verify(string secret, string salt, string expectedHash)
    {
        try
        {
            var actual = Hash(secret, salt);

            // Fixed-time compare: a byte-by-byte early exit would leak the hash
            // prefix to an attacker who can time responses.
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromBase64String(actual),
                Convert.FromBase64String(expectedHash));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Constant-time comparison for the shared install key.</summary>
    public static bool FixedTimeEquals(string? a, string? b)
    {
        if (a is null || b is null) return false;

        var ab = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);

        // FixedTimeEquals requires equal lengths; hashing first keeps the
        // comparison constant-time without leaking length via an early return.
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(ab), SHA256.HashData(bb));
    }

    /// <summary>Generates an install key for appsettings. Used by the CLI helper and docs.</summary>
    public static string GenerateInstallKey() => ToBase64Url(RandomNumberGenerator.GetBytes(32));

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

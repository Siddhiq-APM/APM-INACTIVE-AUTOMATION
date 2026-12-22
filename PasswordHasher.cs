using System.Security.Cryptography;

namespace ApmIa;

/// <summary>PBKDF2-SHA256 with a random salt per password. The stored text carries its own iteration count
/// ("pbkdf2-sha256$iterations$salt$hash"), so the default can be raised later without breaking old hashes.</summary>
public static class PasswordHasher
{
    /// <summary>OWASP's figure for PBKDF2-HMAC-SHA256. Settable only so tests can run fast.</summary>
    public static int Iterations { get; set; } = 600_000;
    const int SaltBytes = 16, HashBytes = 32;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string stored)
    {
        try
        {
            var p = stored.Split('$');
            if (p.Length != 4 || p[0] != "pbkdf2-sha256" || !int.TryParse(p[1], out var iterations) || iterations is < 1 or > 10_000_000) return false;
            var expected = Convert.FromBase64String(p[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(p[2]), iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception e) when (e is FormatException or ArgumentException) { return false; }
    }
}

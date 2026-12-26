using System.Globalization;
using System.Security.Cryptography;

namespace Warden.Application.Security;

/// <summary>
/// Creates and checks the hash of the dashboard password, so the password itself is never saved.
/// The format is <c>pbkdf2-sha256$iterations$salt$hash</c>, with salt and hash in Base64.
/// </summary>
public static class PasswordHash
{
    private const string Algorithm = "pbkdf2-sha256";

    /// <summary>
    /// The recommendation of OWASP for PBKDF2 with SHA-256. Checking a password takes a moment, so guessing it takes very long.
    /// </summary>
    internal const int Iterations = 600_000;

    /// <summary>
    /// A hash with fewer iterations would be too easy to crack, so it is not accepted.
    /// </summary>
    internal const int MinIterations = 100_000;

    private const int SaltSize = 16;
    private const int HashSize = 32;

    /// <summary>
    /// Creates a hash with a new random salt.
    /// </summary>
    public static string Create(string password) => Create(password, Iterations);

    internal static string Create(string password, int iterations)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, HashSize);
        return string.Join('$', Algorithm, iterations.ToString(CultureInfo.InvariantCulture), Convert.ToBase64String(salt), Convert.ToBase64String(hash));
    }

    /// <summary>
    /// Returns true if the hash has the right format and enough iterations.
    /// </summary>
    public static bool IsValid(string hash) => TryParse(hash, out _, out _, out _);

    /// <summary>
    /// Returns true if the password belongs to the hash. The comparison takes the same time for every wrong password.
    /// </summary>
    public static bool Verify(string password, string hash)
    {
        if (!TryParse(hash, out int iterations, out byte[] salt, out byte[] expected))
            return false;

        byte[] actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static bool TryParse(string hash, out int iterations, out byte[] salt, out byte[] expected)
    {
        iterations = 0;
        salt = expected = [];
        string[] parts = hash.Split('$');

        return parts.Length == 4
            && parts[0] == Algorithm
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out iterations)
            && iterations >= MinIterations
            && TryDecode(parts[2], SaltSize, out salt)
            && TryDecode(parts[3], HashSize, out expected);
    }

    private static bool TryDecode(string text, int size, out byte[] bytes)
    {
        bytes = new byte[size];
        return Convert.TryFromBase64String(text, bytes, out int written) && written == size;
    }
}

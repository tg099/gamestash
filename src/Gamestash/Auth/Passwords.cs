using System.Security.Cryptography;
using System.Text;

namespace Gamestash.Auth;

/// <summary>PBKDF2-SHA512 from the .NET runtime, so no extra crypto library is needed.</summary>
public static class Passwords
{
    private const int Iterations = 210_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const string Scheme = "pbkdf2-sha512";

    // letters and digits that can't be mixed up when read aloud or typed from a screen
    private const string StartAlphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    /// <summary>Compared against for unknown usernames, so a sign-in takes as long either way.</summary>
    private static readonly Lazy<string> Dummy = new(() => Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))));

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA512, HashBytes);
        return $"{Scheme}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string? stored)
    {
        var parts = (stored ?? Dummy.Value).Split('$');
        if (parts.Length != 4 || parts[0] != Scheme || !int.TryParse(parts[1], out var iterations)) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA512, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected) && stored is not null;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>A start password an admin reads out or copies, e.g. "k7mq-2xhp-e9ta".</summary>
    public static string NewStartPassword()
    {
        var chars = RandomNumberGenerator.GetItems<char>(StartAlphabet, 12);
        return $"{new string(chars, 0, 4)}-{new string(chars, 4, 4)}-{new string(chars, 8, 4)}";
    }
}

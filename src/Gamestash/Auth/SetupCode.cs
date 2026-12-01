using System.Security.Cryptography;
using System.Text;

namespace Gamestash.Auth;

/// <summary>
/// Whoever creates the first account becomes admin, so that step needs a code only the person running
/// the container can know: it is written to the container's log at start (a new one each start, kept in
/// memory only), or preset with GAMESTASH_SETUP_CODE for automated installs. Typed with or without the
/// dash, in any case.
/// </summary>
public sealed class SetupCode
{
    // no 0/O, 1/I/L: read off a log and typed by hand
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public SetupCode(IConfiguration env)
    {
        var preset = env["GAMESTASH_SETUP_CODE"];
        Preset = !string.IsNullOrWhiteSpace(preset);
        Code = Preset ? preset!.Trim() : New();
    }

    /// <summary>The code; shown in the log unless it came from the environment.</summary>
    public string Code { get; }

    /// <summary>Set with GAMESTASH_SETUP_CODE (then the log doesn't repeat it).</summary>
    public bool Preset { get; }

    internal static string New()
    {
        var c = RandomNumberGenerator.GetItems<char>(Alphabet, 8);
        return $"{new string(c, 0, 4)}-{new string(c, 4, 4)}";
    }

    public bool Matches(string? given)
    {
        // compared in constant time over a normalized form
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(given ?? "")));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(Code)));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string Normalize(string s) =>
        new(s.Where(ch => !char.IsWhiteSpace(ch) && ch != '-').Select(char.ToUpperInvariant).ToArray());
}

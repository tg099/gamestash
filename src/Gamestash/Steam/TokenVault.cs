using System.Security.Cryptography;
using System.Text;

namespace Gamestash.Steam;

/// <summary>
/// Encrypts Steam refresh tokens at rest (AES-256-GCM). The key comes from GAMESTASH_SECRET_KEY or, if
/// that isn't set, from secret.key in the data folder, created on first use. A copy of the database alone
/// (a backup, a support upload) then gives nobody access to a Steam account.
/// </summary>
public sealed class TokenVault
{
    private const string Prefix = "v1:";
    private readonly byte[] _key;

    public TokenVault(GamestashConfig config, IConfiguration env)
        : this(KeyFrom(env["GAMESTASH_SECRET_KEY"], Path.Combine(config.DataDir, "secret.key")))
    {
    }

    public TokenVault(byte[] key)
    {
        if (key.Length != 32) throw new ArgumentException("key must be 32 bytes", nameof(key));
        _key = key;
    }

    public string Protect(string plain)
    {
        var data = Encoding.UTF8.GetBytes(plain);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[data.Length];
        using (var aes = new AesGcm(_key, 16)) aes.Encrypt(nonce, data, cipher, tag);
        return Prefix + Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
    }

    /// <summary>Null when the value was made with another key or was changed.</summary>
    public string? Unprotect(string stored)
    {
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            var raw = Convert.FromBase64String(stored[Prefix.Length..]);
            if (raw.Length < 28) return null;
            var plain = new byte[raw.Length - 28];
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(raw.AsSpan(0, 12), raw.AsSpan(28), raw.AsSpan(12, 16), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>
    /// Any string works as the configured secret (hashed to 256 bits); a base64 value of exactly 32
    /// bytes is used as it is.
    /// </summary>
    public static byte[] KeyFrom(string? configured, string file)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            try
            {
                var b = Convert.FromBase64String(configured.Trim());
                if (b.Length == 32) return b;
            }
            catch (FormatException)
            {
            }
            return SHA256.HashData(Encoding.UTF8.GetBytes(configured.Trim()));
        }

        if (File.Exists(file))
        {
            var existing = File.ReadAllBytes(file);
            if (existing.Length == 32) return existing;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var key = RandomNumberGenerator.GetBytes(32);
        var tmp = file + ".tmp";
        File.WriteAllBytes(tmp, key);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, file, overwrite: true);
        return key;
    }
}

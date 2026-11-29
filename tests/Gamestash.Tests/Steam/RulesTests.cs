using System.Security.Cryptography;
using System.Text;
using Gamestash.Prefill;
using Gamestash.Steam;

namespace Gamestash.Tests.Steam;

public sealed class RulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);
    private static GameSettings Mode(string m, int days = 30) => GameSettings.Of(new SteamDefaults { UpdateMode = m, PlayedDays = days }, null);

    [Fact]
    public void Update_decisions()
    {
        Assert.Equal(UpdateAction.Load, Rules.Decide(Mode(UpdateModes.Auto), true, null, Now));
        Assert.Equal(UpdateAction.Ask, Rules.Decide(Mode(UpdateModes.Ask), true, null, Now));
        Assert.Equal(UpdateAction.Skip, Rules.Decide(Mode(UpdateModes.Never), true, Now, Now));
        Assert.Equal(UpdateAction.Skip, Rules.Decide(Mode(UpdateModes.Auto), false, Now, Now));
        Assert.Equal(UpdateAction.Load, Rules.Decide(Mode(UpdateModes.Played, 7), true, Now.AddDays(-6), Now));
        Assert.Equal(UpdateAction.Skip, Rules.Decide(Mode(UpdateModes.Played, 7), true, Now.AddDays(-8), Now));
        Assert.Equal(UpdateAction.Skip, Rules.Decide(Mode(UpdateModes.Played, 7), true, null, Now));
    }

    [Fact]
    public void Recently_played_games_come_first()
    {
        var recent = Rules.Priority(PrefillReason.Update, Now.AddDays(-2), Now);
        var old = Rules.Priority(PrefillReason.Update, Now.AddDays(-60), Now);
        Assert.True(recent > old);
        Assert.True(old > Rules.Priority(PrefillReason.Install, null, Now));
        Assert.True(Rules.Priority(PrefillReason.Manual, null, Now) > old);
    }

    [Fact]
    public void Quota()
    {
        Assert.True(Rules.FitsQuota(0, 5_000_000_000_000, 1));
        Assert.True(Rules.FitsQuota(100, 40, 60));
        Assert.False(Rules.FitsQuota(100, 40, 61));
    }

    [Fact]
    public void Tokens_are_encrypted_and_tied_to_the_key()
    {
        var vault = new TokenVault(RandomNumberGenerator.GetBytes(32));
        var stored = vault.Protect("eyJhbGciOi.secret.token");
        Assert.StartsWith("v1:", stored);
        Assert.DoesNotContain("secret", stored);
        Assert.Equal("eyJhbGciOi.secret.token", vault.Unprotect(stored));
        Assert.NotEqual(stored, vault.Protect("eyJhbGciOi.secret.token"));

        Assert.Null(new TokenVault(RandomNumberGenerator.GetBytes(32)).Unprotect(stored));
        var raw = Convert.FromBase64String(stored[3..]);
        raw[^1] ^= 1;
        Assert.Null(vault.Unprotect("v1:" + Convert.ToBase64String(raw)));
        Assert.Null(vault.Unprotect("plain"));
    }

    [Fact]
    public void The_key_comes_from_the_environment_or_a_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var file = Path.Combine(dir, "secret.key");
            var a = TokenVault.KeyFrom(null, file);
            Assert.Equal(32, a.Length);
            Assert.Equal(a, TokenVault.KeyFrom(null, file));
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes("my secret")), TokenVault.KeyFrom(" my secret ", file));
            var b64 = RandomNumberGenerator.GetBytes(32);
            Assert.Equal(b64, TokenVault.KeyFrom(Convert.ToBase64String(b64), file));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Steam_id_from_the_refresh_token_and_error_codes()
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var jwt = $"{B64("{\"typ\":\"JWT\"}")}.{B64("{\"iss\":\"steam\",\"sub\":\"76561198000000001\",\"aud\":[\"client\"]}")}.sig";
        Assert.Equal(76561198000000001ul, SteamLogins.SteamIdOf(jwt));
        Assert.Null(SteamLogins.SteamIdOf("nonsense"));
        Assert.Equal("steam_login_password", SteamLogins.Code("InvalidPassword"));
        Assert.Equal("steam_login_failed", SteamLogins.Code("Banana"));
    }

    [Fact]
    public void Qr_code_rows()
    {
        var rows = SteamLogins.Qr("https://s.team/q/1/1234567890123456789");
        Assert.True(rows.Count >= 21);
        Assert.All(rows, r => Assert.Equal(rows.Count, r.Length));
        Assert.Contains('1', string.Concat(rows));
    }

    [Fact]
    public void Content_servers_fastest_first()
    {
        var ranked = CdnRanking.Rank([
            (new CdnHost("slow", "CDN", 10), 1e6),
            (new CdnHost("broken", "CDN", 0), null),
            (new CdnHost("fast", "SteamCache", 50), 9e6),
        ]);
        Assert.Equal(["fast", "slow", "broken"], ranked.Select(r => r.Host));
    }
}

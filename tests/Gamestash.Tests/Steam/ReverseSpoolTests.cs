using System.Security.Cryptography;
using Dapper;
using Gamestash.Data;
using Gamestash.Proxy;
using Gamestash.Steam;
using SteamKit2;

namespace Gamestash.Tests.Steam;

public sealed class ReverseSpoolTests
{
    private const uint Depot = 441;

    private static byte[] Data(int size)
    {
        var r = new Random(3);
        var b = new byte[size];
        for (var i = 0; i < size; i++) b[i] = i % 5 == 0 ? (byte)r.Next(256) : (byte)"steamapps "[i % 10];
        return b;
    }

    [Fact]
    public async Task What_a_pc_sent_is_packed_after_a_restart_without_the_pc()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var data = Data(300_000);
            var sha = Convert.ToHexStringLower(SHA1.HashData(data));
            var key = FakeSteam.DepotKey(Depot);
            var packed = ChunkBuilder.Packed(data, new ChunkTemplate(ChunkFormat.Lzma, [], null))!.Length;
            var compressed = 16 + (packed / 16 + 1) * 16;

            // the PC sent a chunk, then Gamestash stopped before packing it
            using (var before = new SteamApp(dir))
            {
                var vault = before.Get<TokenVault>();
                using var c = before.Get<Db>().Open();
                c.Execute("INSERT INTO steam_reverse_depots (depot_id, key, format, zstd_extra, content_type) VALUES (@d, @k, 'Lzma', NULL, NULL)",
                    new { d = (long)Depot, k = vault.Protect(Convert.ToBase64String(key)) });
                c.Execute(
                    """
                    INSERT INTO steam_reverse_spool (sha, app_id, depot_id, compressed, uncompressed, checksum, received_at)
                    VALUES (@sha, 440, @d, @compressed, @n, @adler, 0)
                    """,
                    new { sha, d = (long)Depot, compressed, n = data.Length, adler = (long)SteamKit2.CDN.DepotChunk.AdlerHash(data) });
                var spool = Path.Combine(before.Get<CacheStore>().Root, ".reverse");
                Directory.CreateDirectory(spool);
                File.WriteAllBytes(Path.Combine(spool, sha), data);
            }

            using var after = new SteamApp(dir);
            var uri = $"/depot/{Depot}/chunk/{sha}";
            var cache = after.Get<CacheStore>();
            for (var i = 0; i < 200 && cache.Find("steam", uri) is null; i++) await Task.Delay(50);

            var found = cache.Find("steam", uri);
            Assert.NotNull(found);
            Assert.Equal(compressed, found!.Total);
            using var db = after.Get<Db>().Open();
            for (var i = 0; i < 100 && db.ExecuteScalar<int>("SELECT COUNT(*) FROM steam_reverse_spool") > 0; i++) await Task.Delay(50);
            Assert.Equal(0, db.ExecuteScalar<int>("SELECT COUNT(*) FROM steam_reverse_spool"));
            Assert.False(File.Exists(Path.Combine(cache.Root, ".reverse", sha)));
            // the rebuilt chunk unpacks to the PC's bytes
            var chunk = after.Get<CacheFiles>().TryCached("steam", uri, found.Total!.Value)!;
            var info = new SteamKit2.DepotManifest.ChunkData(SHA1.HashData(data), SteamKit2.CDN.DepotChunk.AdlerHash(data), 0, (uint)compressed, (uint)data.Length);
            var back = new byte[data.Length];
            Assert.Equal(data.Length, SteamKit2.CDN.DepotChunk.Process(info, chunk, back, key));
            Assert.Equal(data, back);
            var building = after.Get<ReverseImport>().Building().Single();
            Assert.Equal((440u, 0, 1, (long)data.Length), (building.AppId, building.Queued, building.Done, building.Bytes));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Parts_that_cant_be_packed_come_from_the_internet_once_steam_is_there()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var token = FakeSteam.Token(76561198000000001);
            List<LicenseInfo> licenses = [new LicenseInfo(100, 0, 0, DateTimeOffset.UtcNow.AddYears(-1))];
            // random bytes don't pack into the 64 bytes the CDN's chunk has
            var data = RandomNumberGenerator.GetBytes(100_000);
            var sha = Convert.ToHexStringLower(SHA1.HashData(data));

            using (var before = new SteamApp(dir))
            {
                before.Steam.Licenses[token] = licenses;
                var admin = before.Browser();
                await (await admin.Post("/api/auth/setup", new { username = "tristan", display_name = "Tristan", password = "geheim123", setup_code = TestSetup.Code })).Json();
                await (await admin.Post("/api/steam/login/qr")).Json();
                before.Steam.Qr!.Done.SetResult(new SteamLoginResult("tristan_steam", token));
                for (var i = 0; i < 100; i++)
                {
                    var accounts = await (await admin.GetAsync("/api/steam/accounts")).Json();
                    if (accounts.GetArrayLength() > 0 && accounts[0].GetProperty("games").GetInt32() > 0) break;
                    await Task.Delay(50);
                }
                var vault = before.Get<TokenVault>();
                using var c = before.Get<Db>().Open();
                c.Execute("INSERT INTO steam_reverse_depots (depot_id, key, format, zstd_extra, content_type) VALUES (@d, @k, 'Lzma', NULL, NULL)",
                    new { d = (long)Depot, k = vault.Protect(Convert.ToBase64String(FakeSteam.DepotKey(Depot))) });
                c.Execute(
                    """
                    INSERT INTO steam_reverse_spool (sha, app_id, depot_id, compressed, uncompressed, checksum, received_at)
                    VALUES (@sha, 440, @d, 64, @n, @adler, 0)
                    """,
                    new { sha, d = (long)Depot, n = data.Length, adler = (long)SteamKit2.CDN.DepotChunk.AdlerHash(data) });
                var spool = Path.Combine(before.Get<CacheStore>().Root, ".reverse");
                Directory.CreateDirectory(spool);
                File.WriteAllBytes(Path.Combine(spool, sha), data);
            }

            using var after = new SteamApp(dir);
            after.Steam.Licenses[token] = licenses;
            var reverse = after.Get<ReverseImport>();
            // the job is queued a moment before the game is marked as fetching
            for (var i = 0; i < 300 && !(after.Queue.Jobs.Any(j => j.GameId == "440") && reverse.Building().SingleOrDefault()?.Fetching == true); i++)
                await Task.Delay(50);

            var job = Assert.Single(after.Queue.Jobs, j => j.GameId == "440");
            Assert.Equal(Gamestash.Prefill.PrefillReason.Install, job.Reason);
            var building = reverse.Building().Single();
            Assert.Equal((0, 0, 1, true), (building.Queued, building.Done, building.TooLarge, building.Fetching));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}

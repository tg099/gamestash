using System.Text.Json;
using Gamestash.Riot;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests.Riot;

/// <summary>
/// Against Riot's real configuration, release list and CDN (no account needed): the current League
/// client and game manifests, a plan for German, and one of its bundles. Off by default because it needs
/// the internet (about 20 MB); run with GAMESTASH_PLATFORM_LIVE=1.
/// </summary>
public sealed class RiotLiveTests
{
    private static bool On => Environment.GetEnvironmentVariable("GAMESTASH_PLATFORM_LIVE") == "1";

    [Fact]
    public async Task Plans_the_current_league_of_legends()
    {
        if (!On) return;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        using var cfg = JsonDocument.Parse(await http.GetStringAsync("https://clientconfig.rpg.riotgames.com/api/v1/config/public?namespace=keystone.products.league_of_legends.patchlines"));
        var (client, sieve, _) = RiotPlatform.ReadConfig(cfg.RootElement, "EUW");
        using var releases = JsonDocument.Parse(await http.GetStringAsync(sieve));
        var (game, version) = RiotPlatform.NewestRelease(releases.RootElement);
        Assert.NotNull(RiotPlatform.ParseVersion(version));

        // the manifests come from the plain HTTP host, as Gamestash reads them through the cache
        var c = RmanManifest.Parse(await http.GetByteArrayAsync("http://lol.dyn.riotcdn.net" + RiotPlatform.ManifestPath(client)));
        var g = RmanManifest.Parse(await http.GetByteArrayAsync("http://lol.dyn.riotcdn.net" + RiotPlatform.ManifestPath(game)));
        Assert.Contains(g.Languages, l => l.Name == "windows");
        Assert.Contains(g.Languages, l => l.Name == "de_DE");
        Assert.Contains(g.Files, f => f.Name == "League of Legends.exe");
        Assert.Contains(c.Files, f => f.Name == "LeagueClient.exe");

        var plan = RiotPlatform.Plan(version, c, g, ["de_DE"]);
        Assert.InRange(plan.Size, 5L << 30, 200L << 30);
        Assert.Contains(plan.Options, o => o.Id == "de_DE" && o.Default);

        // a bundle is where the manifest says, at least as long as its chunks
        var item = plan.Items.First();
        var bundleId = Convert.ToUInt64(Path.GetFileNameWithoutExtension(item.Path), 16);
        var length = g.Bundles.Concat(c.Bundles).First(b => b.Id == bundleId).Chunks.Sum(x => (long)x.CompressedSize);
        using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "http://lol.dyn.riotcdn.net" + item.Path));
        head.EnsureSuccessStatusCode();
        Assert.InRange(head.Content.Headers.ContentLength ?? 0, length, length + (1 << 20));
    }

    [Fact]
    public async Task Gamestash_plans_league_through_its_own_cache()
    {
        if (!On) return;
        using var app = new LiveApp();
        var riot = app.Services.GetRequiredService<RiotPlatform>();
        var title = Assert.Single(await riot.TitlesAsync(CancellationToken.None));
        Assert.Equal("League of Legends", title.Name);
        var plan = await riot.PlanAsync(title, ["de_DE"], CancellationToken.None);
        Assert.True(plan.Complete);
        Assert.Equal(title.Version, plan.Version);
        Assert.Equal(2, plan.Items.Count(i => i.Path.StartsWith("/channels/public/releases/", StringComparison.Ordinal)));
        // the manifests are in the cache now: planning again needs no internet for them
        var files = app.Services.GetRequiredService<Gamestash.Proxy.CacheFiles>();
        Assert.All(plan.Items.Take(2), i => Assert.NotNull(files.TryCached("riot", i.Path, 256L << 20)));
    }

    /// <summary>Gamestash with its cache going to the real internet.</summary>
    private sealed class LiveApp : WebApplicationFactory<Program>
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("GAMESTASH_DATA_DIR", Path.Combine(_dir, "data"));
            builder.UseSetting("GAMESTASH_CACHE_DIR", Path.Combine(_dir, "cache"));
            builder.UseSetting("GAMESTASH_WEB_DIR", Path.Combine(_dir, "no-web"));
            builder.UseSetting("GAMESTASH_UPDATE_CHECK", "false");
            builder.UseSetting("GAMESTASH_CACHE_PORT", "9081");
            builder.UseSetting("GAMESTASH_HTTPS_PORT", "0");
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }
    }
}

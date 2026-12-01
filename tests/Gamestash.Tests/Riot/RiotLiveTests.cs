using Gamestash.Riot;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests.Riot;

/// <summary>
/// Against Riot's real configuration, release lists and CDN (no account needed), through Gamestash's own
/// cache: every Riot game is listed with its picture and can be planned. Off by default because it needs
/// the internet (about 40 MB of manifests); run with GAMESTASH_PLATFORM_LIVE=1.
/// </summary>
public sealed class RiotLiveTests
{
    private static bool On => Environment.GetEnvironmentVariable("GAMESTASH_PLATFORM_LIVE") == "1";

    [Fact]
    public async Task Every_riot_game_is_listed_and_planned()
    {
        if (!On) return;
        using var app = new LiveApp();
        var riot = app.Services.GetRequiredService<RiotPlatform>();
        var titles = await riot.TitlesAsync(CancellationToken.None);
        Assert.Equal(RiotPlatform.Known.Select(k => k.Id), titles.Select(t => t.Id));
        Assert.All(titles, t => Assert.StartsWith("https://", t.ImageWide));

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var files = app.Services.GetRequiredService<Gamestash.Proxy.CacheFiles>();
        foreach (var title in titles)
        {
            var plan = await riot.PlanAsync(title, null, CancellationToken.None);
            Assert.True(plan.Complete, title.Id);
            Assert.Equal(title.Version, plan.Version);
            Assert.True(plan.Size > 50L << 20, $"{title.Id}: {plan.Size}");
            // the manifests are in the cache now
            var manifests = plan.Items.Where(i => i.Path.StartsWith("/channels/public/releases/", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(manifests);
            Assert.All(manifests, m => Assert.NotNull(files.TryCached("riot", m.Path, 256L << 20)));
            // a bundle is where the manifest says
            var bundle = plan.Items.First(i => i.Slices is not null);
            using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"http://{bundle.Host}{bundle.Path}"));
            Assert.True(head.IsSuccessStatusCode, $"{title.Id}: {bundle.Host}{bundle.Path} {(int)head.StatusCode}");
            if (title.Id == RiotPlatform.League)
            {
                Assert.Equal(["League Client", "League of Legends"], plan.Parts.Select(p => p.Name));
                Assert.Contains(plan.Options, o => o.Id == "de_DE" && o.Default);
            }
        }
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

using Gamestash.Blizzard;

namespace Gamestash.Tests.Platforms;

/// <summary>
/// Against Blizzard's real version servers and CDN (no account needed): versions, CDN list, build and CDN
/// config, the download manifest and one archive index of a small game. Off by default because it needs
/// the internet; run with GAMESTASH_PLATFORM_LIVE=1.
/// </summary>
public sealed class BlizzardLiveTests
{
    private static bool On => Environment.GetEnvironmentVariable("GAMESTASH_PLATFORM_LIVE") == "1";

    private static string Data(string path, string hash, string kind = "data") => $"/{path}/{kind}/{hash[..2]}/{hash[2..4]}/{hash}";

    [Fact]
    public async Task Reads_a_build_of_starcraft_remastered()
    {
        if (!On) return;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var versions = Psv.Parse(await http.GetStringAsync("https://eu.version.battle.net/v2/products/s1/versions"));
        var cdns = Psv.Parse(await http.GetStringAsync("https://eu.version.battle.net/v2/products/s1/cdns"));
        var v = versions.First(r => r["Region"] == "eu");
        var c = cdns.First(r => r["Name"] == "eu");
        var host = c["Hosts"].Split(' ')[0];
        var path = c["Path"];

        var build = TactConfig.Parse(await http.GetStringAsync($"http://{host}{Data(path, v["BuildConfig"], "config")}"));
        var cdn = TactConfig.Parse(await http.GetStringAsync($"http://{host}{Data(path, v["CDNConfig"], "config")}"));
        Assert.NotNull(build.EKey("download"));
        Assert.NotEmpty(cdn["archives"]);

        var dl = DownloadManifest.Parse(Blte.Decode(await http.GetByteArrayAsync($"http://{host}{Data(path, build.EKey("download")!)}")));
        Assert.NotEmpty(dl.Entries);
        var locales = dl.Locales();
        Assert.Contains(locales, l => l.Locale == "deDE");
        var picked = dl.Select(["deDE"]);
        Assert.InRange(picked.Count, 1, dl.Entries.Count);
        var wanted = picked.Select(i => dl.Entries[i].EKey).ToHashSet();

        // the archives together hold most of what is picked
        var found = 0;
        foreach (var a in cdn["archives"].Take(3))
        {
            var index = await http.GetByteArrayAsync($"http://{host}{Data(path, a)}.index");
            ArchiveIndex.Find(index, wanted, (_, offset, size) =>
            {
                Assert.True(offset >= 0 && size > 0);
                found++;
            });
        }
        Assert.True(found > 0, "no picked file in the first archives");
        Console.WriteLine($"SUMMARY entries {dl.Entries.Count}, picked {picked.Count} = {picked.Sum(i => dl.Entries[i].Size) / 1e9:F2} GB of {dl.Entries.Sum(e => e.Size) / 1e9:F2} GB, archives {cdn["archives"].Count}, found in 3: {found}, locales {string.Join(' ', locales.Select(l => $"{l.Locale}={l.Size / 1e6:F0}MB"))}");
    }
}

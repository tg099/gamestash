using Gamestash.Proxy;
using Gamestash.Steam;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests.Steam;

/// <summary>
/// Against the real Steam, with an anonymous logon (no account needed): PICS, package info, changes,
/// content servers, manifest request code + manifest download (Steamworks SDK Redist, owned by the
/// anonymous user), the speed test and the start of a QR login. Off by default because it needs the
/// internet; run with GAMESTASH_STEAM_LIVE=1.
/// </summary>
public sealed class SteamLiveTests
{
    private static bool On => Environment.GetEnvironmentVariable("GAMESTASH_STEAM_LIVE") == "1";

    private static SteamKitNet Net()
    {
        var config = GamestashConfig.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build());
        return new SteamKitNet(new DnsUpstreamResolver(config), NullLoggerFactory.Instance);
    }

    [Fact]
    public async Task Anonymous_session_reads_pics_and_downloads_a_manifest()
    {
        if (!On) return;
        var net = Net();
        await using var session = new SteamKitSession(net, NullLogger.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await session.LogOnAnonymousAsync(cts.Token);

        var apps = await session.AppInfoAsync([1007, 228980], cts.Token);
        var sdk = Pics.ParseApp(1007, apps.Single(a => a.Id == 1007).ChangeNumber, apps.Single(a => a.Id == 1007).Data);
        var depot = sdk.Depots.Single(d => d.DepotId == 1004);
        var manifest = depot.Manifests["public"];
        Assert.True(manifest.Download > 0);

        var pkg = await session.PackageInfoAsync([new LicenseInfo(17906, 0, 0, DateTimeOffset.UtcNow)], cts.Token);
        Assert.Contains(1007u, Pics.ParsePackage(17906, pkg[0].ChangeNumber, pkg[0].Data).AppIds);

        var changes = await session.ChangesSinceAsync(0, cts.Token);
        Assert.True(changes.Current > 0);

        var hosts = await session.CdnHostsAsync(cts.Token);
        Assert.NotEmpty(hosts);

        var m = await session.ManifestAsync(1007, 1004, manifest.Gid, "public", hosts[0].Host, cts.Token);
        Assert.Equal(manifest.Download, m.Chunks.Download);
        var chunk = m.Chunks.Chunks.OrderByDescending(c => c.Compressed).First();
        var speed = await net.MeasureAsync($"http://{hosts[0].Host}/depot/1004/chunk/{chunk.Sha}", cts.Token);
        Assert.True(speed > 0);
    }

    [Fact]
    public async Task A_qr_login_starts()
    {
        if (!On) return;
        await using var qr = await Net().BeginQrAsync(CancellationToken.None);
        Assert.StartsWith("https://s.team/q/", qr.Url);
    }
}

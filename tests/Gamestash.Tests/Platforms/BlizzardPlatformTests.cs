using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using Gamestash.Blizzard;
using Gamestash.Data;
using Gamestash.Platforms;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Tests.Prefill;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests.Platforms;

public sealed class BlizzardPlatformTests : IAsyncLifetime
{
    private FakeCdn _cdn = null!;
    private PrefillApp _app = null!;
    private readonly FakePatchHandler _patch = new();

    public async Task InitializeAsync()
    {
        _cdn = await FakeCdn.StartAsync();
        _app = new PrefillApp(_cdn.Port, extra: s =>
        {
            s.AddHttpClient(PlatformHttp.Name).ConfigurePrimaryHttpMessageHandler(() => _patch);
        });
        _app.Unleash();
    }

    public async Task DisposeAsync()
    {
        _app.Dispose();
        await _cdn.DisposeAsync();
    }

    private sealed class FakePatchHandler : HttpMessageHandler
    {
        public Func<Uri, string>? Respond { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = Respond?.Invoke(request.RequestUri!) ?? "";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/plain"),
            });
        }
    }

    private static byte[] BltePlain(ReadOnlySpan<byte> payload) =>
        [.. "BLTE"u8, 0, 0, 0, 0, (byte)'N', .. payload];

    private static byte[] BuildDownloadManifest9(params (byte[] Key9, long Size)[] entries)
    {
        var ms = new MemoryStream();
        ms.Write("DL"u8);
        ms.Write([1, 9, 0]);
        Span<byte> counts = stackalloc byte[6];
        BinaryPrimitives.WriteUInt32BigEndian(counts, (uint)entries.Length);
        BinaryPrimitives.WriteUInt16BigEndian(counts[4..], 0);
        ms.Write(counts);
        Span<byte> sz = stackalloc byte[5];
        foreach (var (key9, size) in entries)
        {
            ms.Write(key9);
            for (var i = 4; i >= 0; i--) sz[i] = (byte)((size >> ((4 - i) * 8)) & 0xFF);
            ms.Write(sz);
            ms.WriteByte(0);
        }
        return BltePlain(ms.ToArray());
    }

    private static byte[] BuildArchiveIndex16(params (byte[] Key16, uint Offset, uint Size)[] entries)
    {
        // 1 block of 4 KiB + 16-byte TOC key + 8-byte TOC hash + 28-byte footer
        var index = new byte[4096 + 16 + 8 + 28];
        var pos = 0;
        foreach (var (key16, offset, size) in entries)
        {
            key16.CopyTo(index, pos);
            BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(pos + 16), size);
            BinaryPrimitives.WriteUInt32BigEndian(index.AsSpan(pos + 20), offset);
            pos += 24;
        }
        var f = index.AsSpan(index.Length - 28 + 8);
        f[0] = 1; f[3] = 4; f[4] = 4; f[5] = 4; f[6] = 16; f[7] = 8;
        BinaryPrimitives.WriteUInt32LittleEndian(f[8..], (uint)entries.Length);
        return index;
    }

    private static byte[] BuildEncoding(byte[] fullEKey)
    {
        var data = new byte[22 + 32 + 1024];
        data[0] = (byte)'E';
        data[1] = (byte)'N';
        data[2] = 1;
        data[3] = 16;
        data[4] = 16;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(5), 1);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(7), 1);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(9), 1);
        var page = data.AsSpan(22 + 32);
        page[0] = 1;
        fullEKey.CopyTo(page.Slice(1 + 5 + 16));
        return BltePlain(data);
    }

    private static string DataPath(string path, string hash, string kind = "data") => $"/{path}/{kind}/{hash[..2]}/{hash[2..4]}/{hash}";

    [Fact]
    public async Task Plan_with_9_byte_ekeys_resolves_archives_and_loose_files_via_file_index()
    {
        const string buildHash = "11111111111111111111111111111111";
        const string cdnHash = "22222222222222222222222222222222";
        const string dlHash = "33333333333333333333333333333333";
        const string archHash = "44444444444444444444444444444444";
        const string fiHash = "55555555555555555555555555555555";

        byte[] archPrefix9 = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x11, 0x22, 0x33];
        byte[] archFull16 = [.. archPrefix9, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA];
        byte[] loosePrefix9 = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09];
        byte[] looseFull16 = [.. loosePrefix9, 0x1A, 0x2B, 0x3C, 0x4D, 0x5E, 0x6F, 0x70];

        var dlBytes = BuildDownloadManifest9((archPrefix9, 5000), (loosePrefix9, 1234));
        var archIndexBytes = BuildArchiveIndex16((archFull16, 4096, 5000));
        var fiBytes = BuildArchiveIndex16((looseFull16, 0, 1234));
        var buildCfg = Encoding.UTF8.GetBytes($"download = 00000000000000000000000000000000 {dlHash}\ndownload-size = 100 {dlBytes.Length}\n");
        var cdnCfg = Encoding.UTF8.GetBytes($"archives = {archHash}\narchives-index-size = {archIndexBytes.Length}\nfile-index = {fiHash}\nfile-index-size = {fiBytes.Length}\n");

        _patch.Respond = u => u.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal)
            ? $"Region!STRING:0|BuildConfig!HEX:16|CDNConfig!HEX:16|VersionsName!STRING:0\neu|{buildHash}|{cdnHash}|1.0.0\n"
            : "Name!STRING:0|Path!STRING:0|Hosts!STRING:0\neu|tpr/testgame|cdn-a.blizzard.test\n";

        var served = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [DataPath("tpr/testgame", buildHash, "config")] = buildCfg,
            [DataPath("tpr/testgame", cdnHash, "config")] = cdnCfg,
            [DataPath("tpr/testgame", dlHash)] = dlBytes,
            [DataPath("tpr/testgame", archHash) + ".index"] = archIndexBytes,
            [DataPath("tpr/testgame", fiHash) + ".index"] = fiBytes,
        };
        _cdn.CustomHandler = async ctx =>
        {
            if (!served.TryGetValue(ctx.Request.Path.Value!, out var data)) return false;
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength = data.Length;
            await ctx.Response.Body.WriteAsync(data);
            return true;
        };

        var blizzard = _app.Service<BlizzardPlatform>();
        var title = new PlatformTitle("wow", "World of Warcraft", null, null, "1.0.0", [], null);

        // Stage 1: archive index isn't cached yet
        var stage1 = await blizzard.PlanAsync(title, null, CancellationToken.None);
        Assert.False(stage1.Complete);
        Assert.Equal(["/tpr/testgame"], stage1.Groups);

        // Run Stage 1 job through PrefillEngine so the index files land in CacheStore
        var jobId = await _app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("blizzard", "blizzard", "wow", "Stage 1", PrefillReason.Install, 0, null, [], stage1.Items), CancellationToken.None);
        var done = await _app.WaitFor(jobId, j => j.State == JobStates.Done);
        Assert.Equal(0, done.ItemsFailed);

        // Stage 2: 9-byte EKey matches the 16-byte archive index AND the loose 9-byte EKey resolves to full 16-byte path via file-index
        var stage2 = await blizzard.PlanAsync(title, null, CancellationToken.None);
        Assert.True(stage2.Complete);
        Assert.Equal(["/tpr/testgame"], stage2.Groups);
        Assert.Contains(stage2.Items, i => i.Path == DataPath("tpr/testgame", archHash) && i.Slices == "0");
        var looseHex = Convert.ToHexStringLower(looseFull16);
        Assert.Contains(stage2.Items, i => i.Path == DataPath("tpr/testgame", looseHex) && i.Size == 1234);
        Assert.DoesNotContain(stage2.Items, i => i.Path.EndsWith("00000000000000", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Plan_with_9_byte_ekeys_falls_back_to_encoding_when_file_index_absent()
    {
        const string buildHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string cdnHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string dlHash = "cccccccccccccccccccccccccccccccc";
        const string encHash = "dddddddddddddddddddddddddddddddd";
        const string archHash = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";

        byte[] loosePrefix9 = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x29];
        byte[] looseFull16 = [.. loosePrefix9, 0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6, 0x07];

        var dlBytes = BuildDownloadManifest9((loosePrefix9, 777));
        var encBytes = BuildEncoding(looseFull16);
        var archIndexBytes = BuildArchiveIndex16();
        var buildCfg = Encoding.UTF8.GetBytes(
            $"download = 00000000000000000000000000000000 {dlHash}\ndownload-size = 100 {dlBytes.Length}\n" +
            $"encoding = 00000000000000000000000000000000 {encHash}\nencoding-size = 100 {encBytes.Length}\n");
        var cdnCfg = Encoding.UTF8.GetBytes($"archives = {archHash}\narchives-index-size = {archIndexBytes.Length}\n");

        _patch.Respond = u => u.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal)
            ? $"Region!STRING:0|BuildConfig!HEX:16|CDNConfig!HEX:16\neu|{buildHash}|{cdnHash}\n"
            : "Name!STRING:0|Path!STRING:0|Hosts!STRING:0\neu|tpr/encgame|cdn-enc.blizzard.test\n";

        var served = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [DataPath("tpr/encgame", buildHash, "config")] = buildCfg,
            [DataPath("tpr/encgame", cdnHash, "config")] = cdnCfg,
            [DataPath("tpr/encgame", dlHash)] = dlBytes,
            [DataPath("tpr/encgame", encHash)] = encBytes,
            [DataPath("tpr/encgame", archHash) + ".index"] = archIndexBytes,
        };
        _cdn.CustomHandler = async ctx =>
        {
            if (!served.TryGetValue(ctx.Request.Path.Value!, out var data)) return false;
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength = data.Length;
            await ctx.Response.Body.WriteAsync(data);
            return true;
        };

        var blizzard = _app.Service<BlizzardPlatform>();
        var title = new PlatformTitle("s1", "StarCraft", null, null, "1.0", [], null);
        var stage1 = await blizzard.PlanAsync(title, null, CancellationToken.None);
        Assert.False(stage1.Complete);
        var jobId = await _app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("blizzard", "blizzard", "s1", "Stage 1", PrefillReason.Install, 0, null, [], stage1.Items), CancellationToken.None);
        await _app.WaitFor(jobId, j => j.State == JobStates.Done);

        var stage2 = await blizzard.PlanAsync(title, null, CancellationToken.None);
        Assert.True(stage2.Complete);
        var looseHex = Convert.ToHexStringLower(looseFull16);
        Assert.Contains(stage2.Items, i => i.Path == DataPath("tpr/encgame", looseHex) && i.Size == 777);
    }

    [Fact]
    public async Task Missing_404_index_after_stage1_does_not_block_stage2()
    {
        const string buildHash = "12121212121212121212121212121212";
        const string cdnHash = "23232323232323232323232323232323";
        const string dlHash = "34343434343434343434343434343434";
        const string goodArch = "45454545454545454545454545454545";
        const string deadArch = "56565656565656565656565656565656";

        byte[] key9 = [0x91, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99];
        byte[] full16 = [.. key9, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07];

        var dlBytes = BuildDownloadManifest9((key9, 2000));
        var goodIndex = BuildArchiveIndex16((full16, 0, 2000));
        var buildCfg = Encoding.UTF8.GetBytes($"download = 00000000000000000000000000000000 {dlHash}\ndownload-size = 100 {dlBytes.Length}\n");
        var cdnCfg = Encoding.UTF8.GetBytes($"archives = {goodArch} {deadArch}\narchives-index-size = {goodIndex.Length} 100\n");

        _patch.Respond = u => u.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal)
            ? $"Region!STRING:0|BuildConfig!HEX:16|CDNConfig!HEX:16\neu|{buildHash}|{cdnHash}\n"
            : "Name!STRING:0|Path!STRING:0|Hosts!STRING:0\neu|tpr/missidx|cdn.blizzard.test\n";

        var served = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [DataPath("tpr/missidx", buildHash, "config")] = buildCfg,
            [DataPath("tpr/missidx", cdnHash, "config")] = cdnCfg,
            [DataPath("tpr/missidx", dlHash)] = dlBytes,
            [DataPath("tpr/missidx", goodArch) + ".index"] = goodIndex,
            [DataPath("tpr/missidx", goodArch)] = FakeCdn.Content(0, 2000),
        };
        _cdn.CustomHandler = async ctx =>
        {
            var path = ctx.Request.Path.Value!;
            if (!served.TryGetValue(path, out var data))
            {
                if (path.EndsWith(deadArch + ".index", StringComparison.Ordinal))
                {
                    ctx.Response.StatusCode = 404;
                    return true;
                }
                return false;
            }
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength = data.Length;
            await ctx.Response.Body.WriteAsync(data);
            return true;
        };

        var store = _app.Service<PlatformStore>();
        var title = new PlatformTitle("pro", "Overwatch 2", null, null, "1.0", [], null);
        store.Ensure("blizzard", title);

        var loader = _app.Service<PlatformLoader>();
        var (stage1Id, staged) = await loader.LoadAsync("blizzard", "pro", PrefillReason.Install, null, CancellationToken.None);
        Assert.True(staged);
        var stage1 = await _app.WaitFor(stage1Id!.Value, j => !JobStates.Open(j.State));
        Assert.Equal(1, stage1.ItemsFailed);

        // Next RoundAsync / StagesAsync must proceed to Stage 2 instead of looping infinitely on the 404 .index
        await _app.Service<PlatformWatcher>().RoundAsync(CancellationToken.None);
        var row = store.Game("blizzard", "pro")!;
        Assert.Null(row.StageJob);
        Assert.NotNull(row.LastJob);
        Assert.NotEqual(stage1Id.Value, row.LastJob!.Value);
        var stage2 = await _app.WaitFor(row.LastJob!.Value, j => j.State == JobStates.Done);
        Assert.Equal(0, stage2.ItemsFailed);
    }

    [Fact]
    public async Task Plan_and_host_pool_fail_over_across_cdn_hosts_and_respect_region()
    {
        const string buildHash = "61616161616161616161616161616161";
        const string cdnHash = "62626262626262626262626262626262";
        const string dlHash = "63636363636363636363636363636363";
        const string archHash = "64646464646464646464646464646464";

        var settings = _app.Service<Settings>();
        settings.Set("blizzard.region", "us");
        var blizzard = _app.Service<BlizzardPlatform>();
        Assert.Equal("us", blizzard.Region);

        var dlBytes = BuildDownloadManifest9(([1, 2, 3, 4, 5, 6, 7, 8, 9], 500));
        var archIndex = BuildArchiveIndex16();
        var buildCfg = Encoding.UTF8.GetBytes($"download = 00000000000000000000000000000000 {dlHash}\n");
        var cdnCfg = Encoding.UTF8.GetBytes($"archives = {archHash}\narchives-index-size = {archIndex.Length}\n");

        var requestedUrls = new List<string>();
        _patch.Respond = u =>
        {
            requestedUrls.Add(u.ToString());
            return u.AbsolutePath.EndsWith("/versions", StringComparison.Ordinal)
                ? $"Region!STRING:0|BuildConfig!HEX:16|CDNConfig!HEX:16\nus|{buildHash}|{cdnHash}\n"
                : "Name!STRING:0|Path!STRING:0|Hosts!STRING:0\nus|tpr/usgame|bad.blizzard.test good.blizzard.test\n";
        };

        var served = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [DataPath("tpr/usgame", buildHash, "config")] = buildCfg,
            [DataPath("tpr/usgame", cdnHash, "config")] = cdnCfg,
            [DataPath("tpr/usgame", dlHash)] = dlBytes,
            [DataPath("tpr/usgame", archHash) + ".index"] = archIndex,
        };
        _cdn.CustomHandler = async ctx =>
        {
            if (ctx.Request.Host.Host.Equals("bad.blizzard.test", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 502;
                return true;
            }
            if (!served.TryGetValue(ctx.Request.Path.Value!, out var data)) return false;
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength = data.Length;
            await ctx.Response.Body.WriteAsync(data);
            return true;
        };

        var plan = await blizzard.PlanAsync(new PlatformTitle("d3", "Diablo III", null, null, "1.0", [], null), null, CancellationToken.None);
        Assert.Contains(requestedUrls, u => u.StartsWith("https://us.version.battle.net/", StringComparison.Ordinal));
        Assert.Equal("good.blizzard.test", plan.Items[0].Host);

        // ICdnHostPool fails over when host is reported or in failedHosts
        var pool = (ICdnHostPool)blizzard;
        Assert.Equal("good.blizzard.test", pool.PickHost("d3", "bad.blizzard.test", new HashSet<string>()));
        Assert.Null(pool.PickHost("d3", "bad.blizzard.test", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bad.blizzard.test", "good.blizzard.test" }));
    }
}

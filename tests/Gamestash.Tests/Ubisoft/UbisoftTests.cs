using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using Gamestash.Platforms;
using Gamestash.Proxy;
using Gamestash.Ubisoft;

namespace Gamestash.Tests.Ubisoft;

public sealed class UbisoftTests
{
    [Fact]
    public void Protobuf_fields_are_written_and_read_back()
    {
        var bytes = new ProtoWriter().UInt(1, 300).String(2, "uplay_pc").Bool(4, true)
            .Message(3, new ProtoWriter().String(3, "ticket")).UInt(5, ulong.MaxValue).ToArray();
        var m = new ProtoMessage(bytes);
        Assert.Equal(300UL, m.UInt(1));
        Assert.Equal("uplay_pc", m.String(2));
        Assert.True(m.Bool(4));
        Assert.Equal("ticket", m.Message(3)!.Value.String(3));
        Assert.Equal(ulong.MaxValue, m.UInt(5));
        Assert.Null(m.String(9));
        Assert.Throws<InvalidDataException>(() => new ProtoMessage(bytes.AsMemory(0, bytes.Length - 2)).Fields().ToList());

        var framed = new ProtoWriter().UInt(1, 7).Framed();
        Assert.Equal((uint)framed.Length - 4, BinaryPrimitives.ReadUInt32BigEndian(framed));
    }

    // the folder letter of a version-3 slice, checked against addresses Ubisoft Connect uses
    [Theory]
    [InlineData("4D6E", 'd')]
    [InlineData("9201", 'i')]
    [InlineData("0000", '0')]
    [InlineData("FFFF", 'v')]
    public void Slice_folders_follow_ubisofts_scheme(string hex, char expected) => Assert.Equal(expected, UbisoftManifest.HashChar(hex));

    internal static byte[] Sha(byte first, byte second) => [first, second, .. new byte[18]];

    private static ProtoWriter Slice(byte[] sha, uint size) => new ProtoWriter().UInt(1, size * 2).UInt(2, size).Bytes(3, sha);

    private static ProtoWriter File(string name, params ProtoWriter[] slices)
    {
        var f = new ProtoWriter().String(1, name).UInt(2, 123);
        foreach (var s in slices) f.Message(7, s);
        return f;
    }

    private static ProtoWriter Chunk(uint id, string language, bool optional, uint[] uplayIds, params ProtoWriter[] files)
    {
        var c = new ProtoWriter().UInt(1, id).UInt(2, optional ? 1UL : 0UL);
        foreach (var f in files) c.Message(3, f);
        if (language.Length > 0) c.String(5, language);
        foreach (var u in uplayIds) c.UInt(8, u);
        return c;
    }

    /// <summary>A manifest file as Ubisoft serves it: 356-byte header, then the zlib-compressed protobuf.</summary>
    internal static byte[] ManifestFile(ProtoWriter body)
    {
        var raw = body.ToArray();
        using var ms = new MemoryStream();
        ms.Write(new byte[356]);
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true)) z.Write(raw);
        return ms.ToArray();
    }

    private static readonly byte[] Shared = Sha(0x4D, 0x6E), German = Sha(0x92, 0x01), French = Sha(0x10, 0x00), Hd = Sha(0x20, 0x00), Dlc = Sha(0x30, 0x00), OtherDlc = Sha(0x40, 0x00);

    internal static UbisoftManifest Sample() => UbisoftManifest.Parse(ManifestFile(new ProtoWriter()
        .Message(4, Chunk(1, "", false, [], File("game.exe", Slice(Shared, 1000)), File("data.forge", Slice(Shared, 1000))))
        .Message(4, Chunk(2, "de-DE", false, [], File("de.forge", Slice(German, 300))))
        .Message(4, Chunk(3, "fr-FR", false, [], File("fr.forge", Slice(French, 400))))
        .Message(4, Chunk(4, "", true, [], File("hd.forge", Slice(Hd, 5000))))
        .Message(4, Chunk(5, "", false, [7777], File("dlc.forge", Slice(Dlc, 50))))
        .Message(4, Chunk(6, "", false, [8888], File("other.forge", Slice(OtherDlc, 60))))
        .String(20, "1.0.4").UInt(22, 3)
        .Message(23, new ProtoWriter().String(1, "de-DE")).Message(23, new ProtoWriter().String(1, "fr-FR"))));

    [Fact]
    public void A_manifest_is_read_with_chunks_files_and_slices()
    {
        var m = Sample();
        Assert.Equal(3u, m.Version);
        Assert.Equal("1.0.4", m.GameVersion);
        Assert.Equal(["de-DE", "fr-FR"], m.Languages);
        Assert.Equal(6, m.Chunks.Count);
        Assert.True(m.Chunks[3].Optional);
        Assert.Equal([8888u], m.Chunks[5].UplayIds);
        var s = m.Chunks[0].Files[0].Slices.Single();
        Assert.Equal(1000u, s.DownloadSize);
        Assert.Equal("slices_v3/d/4D6E" + new string('0', 36), m.SlicePath(s.Sha1));
        Assert.Throws<InvalidDataException>(() => UbisoftManifest.Parse(new byte[100]));
    }

    [Fact]
    public void The_plan_has_shared_chunks_the_chosen_language_and_owned_dlc()
    {
        var title = new PlatformTitle("635", "Far Cry 6", null, null, "ABC", [], null);
        var plan = UbisoftPlatform.Plan(title, Sample(), "uplaypc-s-ubisoft.cdn.ubi.com", "/uplaypc/downloads/635/manifests/ABC.manifest", new HashSet<uint> { 635, 7777 }, null);

        // the shared slice once, German by default, the owned DLC; no French, no optional HD pack, no other DLC
        Assert.Equal(1000 + 300 + 50, plan.Size);
        Assert.Equal(3, plan.Items.Count);
        Assert.All(plan.Items, i => Assert.StartsWith("/uplaypc/downloads/635/slices_v3/", i.Path, StringComparison.Ordinal));
        Assert.Contains(plan.Items, i => i.Path == "/uplaypc/downloads/635/slices_v3/i/9201" + new string('0', 36));
        Assert.Equal(["/uplaypc/downloads/635"], plan.Groups);
        Assert.Equal(["de-DE"], plan.Options.Where(o => o.Default).Select(o => o.Id));
        Assert.Equal(["de-DE", "fr-FR", "optional"], plan.Options.Select(o => o.Id));
        Assert.Equal(5000, plan.Options.Single(o => o.Id == "optional").Size);

        var both = UbisoftPlatform.Plan(title, Sample(), "h", "/uplaypc/downloads/635/manifests/ABC.manifest", new HashSet<uint> { 635 }, ["fr-FR", "optional"]);
        Assert.Equal(1000 + 400 + 5000, both.Size);
    }

    [Fact]
    public void Ubisoft_games_are_grouped_by_their_download_folder()
    {
        Assert.Equal("/uplaypc/downloads/635", CacheGroups.Of("uplay", "uplaypc-s-ubisoft.cdn.ubi.com", "/uplaypc/downloads/635/slices_v3/d/4D6E"));
        Assert.Equal("ubisoftconnect.cdn.ubi.com", CacheGroups.Of("uplay", "ubisoftconnect.cdn.ubi.com", "/other/file"));
    }

    [Fact]
    public void A_configuration_gives_name_and_pictures()
    {
        const string yaml = """
            version: 2.0
            root:
              name: l1
              thumb_image: THUMBIMAGE
              background_image: 3f2a.jpg
              start_game:
                online:
                  executables:
                    - path:
                        relative: "FarCry6.exe"
            localizations:
              default:
                l1: "Far Cry® 6"
                THUMBIMAGE: 9c8d.jpg
              de-DE:
                l1: Far Cry 6 (DE)
            """;
        var c = UbisoftConfig.Parse(yaml);
        Assert.Equal("Far Cry® 6", c.Name);
        Assert.Equal(UbisoftConfig.AssetBase + "9c8d.jpg", c.Thumb);
        Assert.Equal(UbisoftConfig.AssetBase + "3f2a.jpg", c.Background);
        Assert.Equal(new UbisoftConfig(null, null, null), UbisoftConfig.Parse(""));
    }

    [Fact]
    public void Sign_in_answers_are_read()
    {
        using var ok = JsonDocument.Parse("""
            {"ticket":"t1","sessionId":"s1","profileId":"p1","nameOnPlatform":"Alex","expiration":"2026-12-01T18:00:00.0000000Z","rememberMeTicket":"rm1","twoFactorAuthenticationTicket":null}
            """);
        var s = UbisoftApi.Read(ok.RootElement).Session!;
        Assert.Equal(("t1", "s1", "p1", "Alex", "rm1"), (s.Ticket, s.SessionId, s.ProfileId, s.Name, s.RememberMe));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 18, 0, 0, TimeSpan.Zero), s.Expires);

        using var mfa = JsonDocument.Parse("""{"ticket":null,"twoFactorAuthenticationTicket":"2fa","maskedPhone":"***12"}""");
        var login = UbisoftApi.Read(mfa.RootElement);
        Assert.Null(login.Session);
        Assert.Equal("2fa", login.TwoFactorTicket);
    }

    [Fact]
    public void Plan_includes_optional_language_chunks_when_language_is_chosen()
    {
        var optDe = Sha(0x50, 0x00);
        var optPak = Sha(0x60, 0x00);
        var manifest = UbisoftManifest.Parse(ManifestFile(new ProtoWriter()
            .Message(4, Chunk(1, "", false, [], File("game.exe", Slice(Shared, 1000))))
            .Message(4, Chunk(2, "de-DE", true, [], File("de_opt.forge", Slice(optDe, 250))))
            .Message(4, Chunk(3, "", true, [], File("hd.forge", Slice(optPak, 5000))))
            .String(20, "1.0").UInt(22, 3)
            .Message(23, new ProtoWriter().String(1, "de-DE"))));

        var title = new PlatformTitle("635", "Game", null, null, "ABC", [], null);
        var plan = UbisoftPlatform.Plan(title, manifest, "h", "/uplaypc/downloads/635/manifests/ABC.manifest", new HashSet<uint> { 635 }, null);

        // Optional language chunk IS included when its language is chosen, while non-language optional chunk stays excluded
        Assert.Equal(1250, plan.Size);
        Assert.Equal(2, plan.Items.Count);
        Assert.Contains(plan.Items, i => i.Path.Contains("5000", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Items, i => i.Path.Contains("6000", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SignUrlsAsync_preserves_host_batches_chunks_and_retries_after_drop()
    {
        // 1. ToSignedUrls keeps both PathAndQuery and Host
        var rel = UbisoftPlatform.MapRelativeUris(635, [
            "/uplaypc/downloads/635/slices_v3/d/4D6E0000",
            "/uplaypc/downloads/635/slices_v3/i/92010000",
        ]);
        var signed = UbisoftPlatform.ToSignedUrls(rel, new Dictionary<string, string>
        {
            ["slices_v3/d/4D6E0000"] = "http://cdn-b.ubi.test/uplaypc/downloads/635/slices_v3/d/4D6E0000?sig=abc",
            ["slices_v3/i/92010000"] = "https://cdn-c.ubi.test/uplaypc/downloads/635/slices_v3/i/92010000?sig=def",
        });
        Assert.Equal("cdn-b.ubi.test", signed["/uplaypc/downloads/635/slices_v3/d/4D6E0000"].Host);
        Assert.Equal("/uplaypc/downloads/635/slices_v3/d/4D6E0000?sig=abc", signed["/uplaypc/downloads/635/slices_v3/d/4D6E0000"].PathAndQuery);
        Assert.Equal("cdn-c.ubi.test", signed["/uplaypc/downloads/635/slices_v3/i/92010000"].Host);

        // 2. SignChunkedAsync splits 90 paths into batches of <= 40 and retries once after UbiApiException / InvalidDataException / ObjectDisposedException
        var paths = Enumerable.Range(0, 90).Select(i => $"slices_v3/a/{i:D4}").ToList();
        var batchSizes = new List<int>();
        var drops = 0;
        var failedOnce = false;
        var chunked = await UbisoftPlatform.SignChunkedAsync(paths, chunk =>
        {
            batchSizes.Add(chunk.Length);
            if (!failedOnce && batchSizes.Count == 2)
            {
                failedOnce = true;
                throw new InvalidDataException("stale connection");
            }
            return Task.FromResult(chunk.Select(p => (string?)$"http://cdn.test/{p}?ok=1").ToList());
        }, _ =>
        {
            drops++;
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(90, chunked.Count);
        Assert.Equal(1, drops);
        Assert.Equal([40, 40, 40, 10], batchSizes);
    }

    [Fact]
    public void PickBestUrl_prefers_healthy_http_urls_over_bad_hosts_and_https()
    {
        var bad = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bad-http.cdn.test" };
        var picked = UbisoftPlatform.PickBestUrl([
            "https://good-https.cdn.test/a?1",
            "http://bad-http.cdn.test/a?2",
            "http://good-http.cdn.test/a?3",
        ], bad.Contains);
        Assert.Equal("http://good-http.cdn.test/a?3", picked);

        // If only HTTPS healthy host exists while HTTP host is bad, healthy HTTPS wins
        var pickedHttps = UbisoftPlatform.PickBestUrl([
            "http://bad-http.cdn.test/a?2",
            "https://good-https.cdn.test/a?1",
        ], bad.Contains);
        Assert.Equal("https://good-https.cdn.test/a?1", pickedHttps);
    }

    [Fact]
    public async Task DemuxConnection_close_fails_concurrent_requests_without_hanging()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn = new DemuxConnection(async (_, _, _) =>
        {
            started.TrySetResult();
            await allowSend.Task;
        }, 1, "download_service");

        var reqTask = conn.RequestAsync(r => r.String(1, "test"), CancellationToken.None, TimeSpan.FromSeconds(30));
        await started.Task;
        conn.Close();
        allowSend.TrySetResult();

        await Assert.ThrowsAsync<IOException>(async () => await reqTask.WaitAsync(TimeSpan.FromSeconds(2)));
    }
}

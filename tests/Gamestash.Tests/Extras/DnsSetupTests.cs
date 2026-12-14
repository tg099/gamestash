using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DnsClient;
using Gamestash.Data;
using Gamestash.Extras.Dns;
using Gamestash.Proxy;
using Gamestash.Steam;
using Gamestash.Web;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests.Extras;

public sealed class DnsSetupTests : IDisposable
{
    private static readonly IPAddress Ours = IPAddress.Parse("192.168.1.20");
    private readonly TempData _data = new();

    public void Dispose() => _data.Dispose();

    private static DnsNames Names() => new(new Dictionary<string, string[]>
    {
        ["steam"] = ["lancache.steamcontent.com"],
        ["wsus"] = ["*.dl.delivery.mp.microsoft.com", "dl.delivery.mp.microsoft.com", "*.windowsupdate.com", "download.windowsupdate.com"],
        ["blizzard"] = ["*.cdn.blizzard.com", "level3.blizzard.com"],
    });

    private CacheDomains Domains() => new(_data.Config, new FakeHttp((_, _) => FakeHttp.Ok()), NullLogger<CacheDomains>.Instance);

    // ------------------------------------------------------------------ names and exports
    [Fact]
    public void Wildcards_become_the_domain_and_names_below_a_listed_one_are_dropped()
    {
        var n = Names();
        var all = n.ByService.ToDictionary(s => s.Service, s => s.Names);
        Assert.Equal(["dl.delivery.mp.microsoft.com", "windowsupdate.com"], all["wsus"]);
        Assert.Equal(["cdn.blizzard.com", "level3.blizzard.com"], all["blizzard"]);
        Assert.Equal(5, n.Count);
        Assert.True(n.Covers("LANCACHE.steamcontent.com."));
        Assert.True(n.Covers("eu.cdn.blizzard.com"));
        Assert.True(n.Covers("cdn.blizzard.com"));
        Assert.False(n.Covers("steamcontent.com"));
        Assert.False(n.Covers("blizzard.com"));
        Assert.False(n.Covers("example.org"));
    }

    [Fact]
    public void Every_export_holds_every_name_of_the_real_list()
    {
        var names = DnsNames.From(Domains());
        Assert.True(names.Count > 100);
        var o = new DnsExports.Options(Ours, Upstream: ["1.1.1.1"]);
        foreach (var file in DnsExports.Files.Keys.Where(f => f is not ("lancache-dns.env" or "technitium.json")))
        {
            var text = DnsExports.Render(file, names, o);
            foreach (var (_, list) in names.ByService)
                foreach (var name in list)
                    Assert.Contains(name, text);
        }
    }

    [Fact]
    public void Formats_answer_ipv4_only_and_keep_aaaa_from_going_out()
    {
        var o = new DnsExports.Options(Ours);
        var dnsmasq = DnsExports.Render("dnsmasq.conf", Names(), o);
        Assert.Contains("address=/lancache.steamcontent.com/192.168.1.20\nlocal=/lancache.steamcontent.com/\n", dnsmasq);
        Assert.Equal(DnsExports.Render("pihole.conf", Names(), o), dnsmasq);

        var unbound = DnsExports.Render("unbound.conf", Names(), o);
        Assert.StartsWith("#", unbound);
        Assert.Contains("server:\n", unbound);
        Assert.Contains("  local-zone: \"cdn.blizzard.com.\" redirect\n  local-data: \"cdn.blizzard.com. 60 IN A 192.168.1.20\"\n", unbound);

        var rpz = DnsExports.Render("gamestash.rpz", Names(), o with { Serial = 1700000000 });
        Assert.Contains("@ IN SOA localhost. root.localhost. 1700000000 ", rpz);
        Assert.Contains("windowsupdate.com IN A 192.168.1.20\n*.windowsupdate.com IN A 192.168.1.20\n", rpz);

        Assert.Contains("||cdn.blizzard.com^$dnsrewrite=192.168.1.20\n", DnsExports.Render("adguard.txt", Names(), o));

        var sh = DnsExports.Render("openwrt.sh", Names(), o);
        Assert.StartsWith("#!/bin/sh\n", sh);
        Assert.Contains("add address '/windowsupdate.com/192.168.1.20'\nadd server '/windowsupdate.com/'\n", sh);
        Assert.DoesNotContain("add local ", sh);
        Assert.Contains("uci commit dhcp", sh);

        Assert.Contains("LANCACHE_IP=192.168.1.20\nUPSTREAM_DNS=9.9.9.9 1.1.1.1", DnsExports.Render("lancache-dns.env", Names(), o with { Upstream = ["9.9.9.9", "1.1.1.1"] }));

        // an IPv6 Gamestash gets AAAA records
        Assert.Contains("IN AAAA fd00::20", DnsExports.Render("unbound.conf", Names(), new DnsExports.Options(IPAddress.Parse("fd00::20"))));
    }

    [Fact]
    public void Technitium_fragment_points_at_the_failover_name_when_there_is_one()
    {
        using var plain = JsonDocument.Parse(DnsExports.Technitium(new DnsExports.Options(Ours)));
        Assert.Equal("192.168.1.20", plain.RootElement.GetProperty("globalCacheAddresses")[0].GetString());
        Assert.False(plain.RootElement.TryGetProperty("fallbackOnCnameTargetNoAnswer", out _));

        using var fo = JsonDocument.Parse(DnsExports.Technitium(new DnsExports.Options(Ours, "cache.gamestash.internal")));
        Assert.Equal("cache.gamestash.internal", fo.RootElement.GetProperty("globalCacheAddresses")[0].GetString());
        Assert.True(fo.RootElement.GetProperty("fallbackOnCnameTargetNoAnswer").GetBoolean());
    }

    [Fact]
    public void Merge_replaces_only_what_is_between_the_markers()
    {
        string[] mine = ["server=/fritz.box/192.168.1.1"];
        var first = DnsExports.Merge(mine, ["address=/a/1.2.3.4"], "#");
        Assert.Equal(["server=/fritz.box/192.168.1.1", "# gamestash begin", "address=/a/1.2.3.4", "# gamestash end"], first);

        var second = DnsExports.Merge([.. first, "log-queries"], ["address=/b/1.2.3.4"], "#");
        Assert.Equal(["server=/fritz.box/192.168.1.1", "# gamestash begin", "address=/b/1.2.3.4", "# gamestash end", "log-queries"], second);

        Assert.Equal(["server=/fritz.box/192.168.1.1", "log-queries"], DnsExports.Merge(second, null, "#"));
        Assert.Equal(first, DnsExports.Merge(first, ["address=/a/1.2.3.4"], "#"));
    }

    // ------------------------------------------------------------------ wire format and answers
    private static byte[] Query(string name, ushort type, ushort id = 0x1234, bool edns = false)
    {
        var q = new List<byte> { (byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, (byte)(edns ? 1 : 0) };
        foreach (var label in name.Split('.'))
        {
            q.Add((byte)label.Length);
            q.AddRange(Encoding.ASCII.GetBytes(label));
        }
        q.AddRange([0, (byte)(type >> 8), (byte)type, 0, 1]);
        if (edns) q.AddRange([0, 0, 41, 0x10, 0, 0, 0, 0, 0, 0, 0]);
        return [.. q];
    }

    [Fact]
    public void Queries_are_read_and_answered()
    {
        var query = Query("Lancache.SteamContent.com", DnsWire.A, edns: true);
        var q = DnsWire.Parse(query)!.Value;
        Assert.Equal("lancache.steamcontent.com", q.Name);
        Assert.Equal(DnsWire.A, q.Type);
        Assert.True(q.Recursion);

        var a = DnsWire.Answer(query, q, Ours, 60);
        Assert.Equal(0x12, a[0]);
        Assert.Equal(0x85, a[2]); // answer, authoritative, recursion desired
        Assert.Equal(0, a[3] & 0x0F);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(a.AsSpan(6)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(a.AsSpan(10)));
        Assert.Equal(Ours.GetAddressBytes(), a[^4..]);

        // AAAA: no data, no error
        var aaaa = Query("lancache.steamcontent.com", DnsWire.Aaaa);
        var none = DnsWire.Answer(aaaa, DnsWire.Parse(aaaa)!.Value, Ours, 60);
        Assert.Equal(0, none[3] & 0x0F);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(none.AsSpan(6)));

        var err = DnsWire.Error(query, DnsWire.ServFail);
        Assert.Equal(DnsWire.ServFail, err[3] & 0x0F);
        Assert.Equal(0x12, err[0]);

        Assert.Null(DnsWire.Parse([1, 2, 3]));
        Assert.Null(DnsWire.Parse(DnsWire.Error(query, 0))); // an answer is no query
    }

    private sealed class FakeForwarder : IDnsForwarder
    {
        public int Calls;
        public byte[]? Reply { get; set; } = [0x12, 0x34, 0x81, 0x80, 0, 0, 0, 0, 0, 0, 0, 0];

        public Task<byte[]?> ForwardAsync(ReadOnlyMemory<byte> query, bool tcp, IReadOnlyList<IPEndPoint> servers, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(Reply);
        }
    }

    [Fact]
    public async Task Game_names_are_answered_and_everything_else_is_forwarded()
    {
        var fwd = new FakeForwarder();
        var r = new DnsResponder(fwd);
        var upstream = new[] { new IPEndPoint(IPAddress.Parse("192.168.1.1"), 53) };
        var setup = new DnsResponder.Setup(Names(), Ours, true, upstream);
        var pc = IPAddress.Parse("192.168.1.50");

        var (_, outcome, _) = await r.HandleAsync(Query("eu.cdn.blizzard.com", DnsWire.A), pc, false, setup, default);
        Assert.Equal(DnsResponder.Outcome.Local, outcome);
        Assert.Equal(0, fwd.Calls);

        (_, outcome, _) = await r.HandleAsync(Query("example.org", DnsWire.A), pc, false, setup, default);
        Assert.Equal(DnsResponder.Outcome.Forwarded, outcome);

        // the cache folder is gone: the PCs go to the internet instead of to a Gamestash that can't cache
        (_, outcome, _) = await r.HandleAsync(Query("eu.cdn.blizzard.com", DnsWire.A), pc, false, setup with { Healthy = false }, default);
        Assert.Equal(DnsResponder.Outcome.Forwarded, outcome);

        // the router asks Gamestash while Gamestash forwards to the router: refused, no loop
        (var answer, outcome, _) = await r.HandleAsync(Query("example.org", DnsWire.A), IPAddress.Parse("::ffff:192.168.1.1"), false, setup, default);
        Assert.Equal(DnsResponder.Outcome.Refused, outcome);
        Assert.Equal(DnsWire.Refused, answer![3] & 0x0F);

        fwd.Reply = null;
        (answer, outcome, _) = await r.HandleAsync(Query("example.org", DnsWire.A), pc, false, setup, default);
        Assert.Equal(DnsResponder.Outcome.Failed, outcome);
        Assert.Equal(DnsWire.ServFail, answer![3] & 0x0F);
    }

    /// <summary>A forwarder on [::1] that answers every query with 203.0.113.9 (over UDP).</summary>
    private static (Socket Socket, int Port) FakeUpstream(CancellationToken ct)
    {
        var s = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        s.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        _ = Task.Run(async () =>
        {
            var buf = new byte[4096];
            while (!ct.IsCancellationRequested)
            {
                var r = await s.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.IPv6Any, 0), ct);
                var query = buf[..r.ReceivedBytes];
                var q = DnsWire.Parse(query)!.Value;
                await s.SendToAsync(DnsWire.Answer(query, q, IPAddress.Parse("203.0.113.9"), 30), SocketFlags.None, r.RemoteEndPoint, ct);
            }
        }, ct);
        return (s, ((IPEndPoint)s.LocalEndPoint!).Port);
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    [Fact]
    public async Task Own_dns_server_answers_over_udp_and_tcp_once_switched_on()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (upstream, upPort) = FakeUpstream(cts.Token);
        using var _ = upstream;
        var port = FreePort();
        var cache = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cache);
        using var app = new AppFactory(new Dictionary<string, string> { ["GAMESTASH_DNS_PORT"] = port.ToString(), ["GAMESTASH_CACHE_DIR"] = cache });
        var c = app.Browser();
        await (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();

        await (await c.Put("/api/admin/dns-setup", new { gamestash_ip = "192.168.1.20" })).Json();
        var on = await (await c.Put("/api/admin/dns-setup/server", new { enabled = true, forwarders = $"[::1]:{upPort}" })).Json();
        Assert.True(on.GetProperty("listening").GetBoolean(), on.ToString());
        Assert.Equal("gamestash", (await (await c.GetAsync("/api/admin/dns-setup")).Json()).GetProperty("kind").GetString());

        foreach (var tcp in new[] { false, true })
        {
            var dns = new LookupClient(new LookupClientOptions(new NameServer(IPAddress.Loopback, port)) { UseCache = false, UseTcpOnly = tcp, Timeout = TimeSpan.FromSeconds(3), Retries = 0 });
            var steam = await dns.QueryAsync("lancache.steamcontent.com", QueryType.A);
            Assert.Equal("192.168.1.20", steam.Answers.ARecords().Single().Address.ToString());
            var v6 = await dns.QueryAsync("lancache.steamcontent.com", QueryType.AAAA);
            Assert.False(v6.HasError);
            Assert.Empty(v6.Answers);
            var other = await dns.QueryAsync("example.org", QueryType.A);
            Assert.Equal("203.0.113.9", other.Answers.ARecords().Single().Address.ToString());
        }

        var status = await (await c.GetAsync("/api/admin/dns-setup")).Json();
        Assert.True(status.GetProperty("server").GetProperty("local").GetInt64() >= 4);
        Assert.Equal(1, status.GetProperty("server").GetProperty("clients").GetInt32());

        var off = await (await c.Put("/api/admin/dns-setup/server", new { enabled = false })).Json();
        Assert.False(off.GetProperty("listening").GetBoolean());
        await cts.CancelAsync();
        try { Directory.Delete(cache, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Exports_are_served_without_sign_in()
    {
        using var app = new AppFactory();
        var c = app.Browser();
        await (await c.Post("/api/auth/setup", new { username = "sam", display_name = "Sam", password = "geheim123", setup_code = TestSetup.Code })).Json();
        var setup = await (await c.Put("/api/admin/dns-setup", new { kind = "pihole", gamestash_ip = "192.168.1.20" })).Json();
        Assert.Equal("pihole.conf", setup.GetProperty("files").GetProperty("pihole").GetString());
        Assert.Contains("address=/", setup.GetProperty("previews").GetProperty("pihole").GetProperty("text").GetString());
        Assert.True(setup.GetProperty("previews").GetProperty("pihole").GetProperty("cut").GetBoolean());
        Assert.False(setup.GetProperty("access").TryGetProperty("pihole_url", out _));
        Assert.False(setup.GetProperty("access").TryGetProperty("pihole_password", out _));
        Assert.Equal("extras_dns_kind", await (await c.Put("/api/admin/dns-setup", new { kind = "bogus" })).Error(HttpStatusCode.BadRequest));
        Assert.Equal("extras_dns_kind", await (await c.Post("/api/admin/dns-setup/apply", new { kind = "pihole" })).Error(HttpStatusCode.BadRequest));
        Assert.Equal("extras_dns_kind", await (await c.Post("/api/admin/dns-setup/remove", new { kind = "pihole" })).Error(HttpStatusCode.BadRequest));

        var anon = app.CreateClient();
        var piholeRes = await anon.GetAsync("/dns/pihole.conf");
        Assert.Equal(HttpStatusCode.OK, piholeRes.StatusCode);
        var piholeText = await piholeRes.Content.ReadAsStringAsync();
        Assert.Contains("address=/lancache.steamcontent.com/192.168.1.20", piholeText);
        Assert.Contains("local=/lancache.steamcontent.com/", piholeText);

        var res = await anon.GetAsync("/dns/adguard.txt");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("||lancache.steamcontent.com^$dnsrewrite=192.168.1.20", await res.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/dns/secret.key")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/admin/dns-setup")).StatusCode);

        // the PC check: a nonce, and nobody came yet
        var pc = await (await c.Post("/api/admin/dns-check/pc")).Json();
        Assert.StartsWith("http://lancache.steamcontent.com/__gamestash/pc-check/", pc.GetProperty("url").GetString());
        var seen = await (await c.GetAsync($"/api/admin/dns-check/pc/{pc.GetProperty("nonce").GetString()}")).Json();
        Assert.False(seen.GetProperty("seen").GetBoolean());
    }

    [Fact]
    public void Pc_check_notes_who_came()
    {
        var pc = new PcCheck(TimeProvider.System);
        var n = pc.Create();
        Assert.False(pc.Hit("unknown", "192.168.1.50"));
        Assert.True(pc.Hit(n, "192.168.1.50"));
        Assert.Equal("192.168.1.50", pc.Get(n)!.Client);
    }

    // ------------------------------------------------------------------ automatic setup
    private DnsApply Apply(FakeHttp http, GamestashConfig? config = null) =>
        new(Domains(), http, _data.Settings, new TokenVault(new byte[32]), TimeProvider.System, NullLogger<DnsApply>.Instance, config ?? _data.Config);

    [Fact]
    public async Task Pihole_is_not_automatic_and_rejects_apply_and_remove()
    {
        Assert.DoesNotContain(DnsKinds.Pihole, DnsKinds.Automatic);
        Assert.Contains(DnsKinds.Technitium, DnsKinds.Automatic);
        Assert.Contains(DnsKinds.Adguard, DnsKinds.Automatic);

        var http = new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var apply = Apply(http);
        _data.Settings.Set(DnsCheckSettings.Key, new DnsCheckSettings(GamestashIp: "192.168.1.20", Kind: DnsKinds.Pihole));

        var applyErr = await Assert.ThrowsAsync<ApiException>(() => apply.ApplyAsync(DnsKinds.Pihole, false, default));
        Assert.Equal("extras_dns_kind", applyErr.Code);
        var removeErr = await Assert.ThrowsAsync<ApiException>(() => apply.RemoveAsync(DnsKinds.Pihole, default));
        Assert.Equal("extras_dns_kind", removeErr.Code);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Legacy_pihole_auto_state_is_ignored_and_cleared()
    {
        var http = new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var apply = Apply(http);
        _data.Settings.Set(DnsCheckSettings.Key, new DnsCheckSettings(GamestashIp: "192.168.1.20", Kind: DnsKinds.Pihole));
        _data.Settings.Set(DnsApplyState.Key, new DnsApplyState(DnsKinds.Pihole, Auto: true, Hash: "old", AppliedAt: 1700000000, Error: "p_lines", Detail: "HTTP 400"));

        Assert.False(apply.State.Auto);
        Assert.Null(await apply.KeepCurrentAsync(default));
        Assert.Empty(http.Requests);
        Assert.False(_data.Settings.Get<DnsApplyState>(DnsApplyState.Key)!.Auto);
    }

    [Fact]
    public void Legacy_dns_check_settings_with_pihole_fields_deserialize_cleanly()
    {
        _data.Settings.Set(DnsCheckSettings.Key, new
        {
            dnsServer = "192.168.1.3",
            gamestashIp = "192.168.1.20",
            failoverName = "",
            technitiumUrl = "",
            technitiumToken = (string?)null,
            kind = "pihole",
            piholeUrl = "http://192.168.1.3",
            piholePassword = "enc-legacy-secret",
            adguardUrl = "http://192.168.1.4:3000",
            adguardUser = "admin",
            adguardPassword = (string?)null,
        });

        var loaded = _data.Settings.Get<DnsCheckSettings>(DnsCheckSettings.Key);
        Assert.NotNull(loaded);
        Assert.Equal("192.168.1.3", loaded!.DnsServer);
        Assert.Equal("192.168.1.20", loaded.GamestashIp);
        Assert.Equal("pihole", loaded.Kind);
        Assert.Equal("http://192.168.1.4:3000", loaded.AdguardUrl);
        Assert.Equal("admin", loaded.AdguardUser);
    }

    [Fact]
    public async Task Failed_initial_apply_does_not_enable_auto_while_failed_update_keeps_it()
    {
        var rules = new List<string>();
        var allow = false;
        var http = new FakeHttp((req, body) =>
        {
            if (!allow) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            return req.RequestUri!.AbsolutePath switch
            {
                "/control/status" => FakeHttp.Ok("""{"version":"v0.107.60"}"""),
                "/control/filtering/status" => FakeHttp.Ok(JsonSerializer.Serialize(new { enabled = true, interval = 24, filters = Array.Empty<object>(), user_rules = rules })),
                "/control/filtering/set_rules" => SetRules(body),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        HttpResponseMessage SetRules(string body)
        {
            rules = JsonDocument.Parse(body).RootElement.GetProperty("rules").EnumerateArray().Select(x => x.GetString()!).ToList();
            return FakeHttp.Ok("");
        }

        var apply = Apply(http);
        _data.Settings.Set(DnsCheckSettings.Key, new DnsCheckSettings(GamestashIp: "192.168.1.20", Kind: DnsKinds.Adguard, AdguardUrl: "http://192.168.1.4:3000", AdguardUser: "admin", AdguardPassword: apply.Protect("pw")));

        // Initial apply fails: Auto must stay false so KeepCurrentAsync does not retry forever
        var initialFail = await apply.ApplyAsync(DnsKinds.Adguard, false, default);
        Assert.False(initialFail.Ok);
        Assert.False(apply.State.Auto);
        Assert.Null(apply.State.AppliedAt);
        Assert.Equal("a_login", apply.State.Error);
        Assert.Equal("password", apply.State.Detail);
        var beforeKeep = http.Requests.Count;
        Assert.Null(await apply.KeepCurrentAsync(default));
        Assert.Equal(beforeKeep, http.Requests.Count);

        // Initial apply succeeds: Auto becomes true
        allow = true;
        var ok = await apply.ApplyAsync(DnsKinds.Adguard, false, default);
        Assert.True(ok.Ok);
        Assert.True(apply.State.Auto);
        var appliedAt = apply.State.AppliedAt;
        var hash = apply.State.Hash;
        Assert.NotNull(appliedAt);
        Assert.Null(apply.State.Error);

        // Subsequent update fails while already Auto: Auto stays true and error is recorded
        allow = false;
        var updateFail = await apply.ApplyAsync(DnsKinds.Adguard, false, default);
        Assert.False(updateFail.Ok);
        Assert.True(apply.State.Auto);
        Assert.Equal(appliedAt, apply.State.AppliedAt);
        Assert.Equal(hash, apply.State.Hash);
        Assert.Equal("a_login", apply.State.Error);
        Assert.Equal("password", apply.State.Detail);

        // KeepCurrentAsync retries because Error is set on an already auto-managed server
        allow = true;
        var recovered = await apply.KeepCurrentAsync(default);
        Assert.NotNull(recovered);
        Assert.True(recovered!.Ok);
        Assert.True(apply.State.Auto);
        Assert.Null(apply.State.Error);
    }

    [Fact]
    public async Task Adguard_rules_are_merged_and_filtering_is_switched_on()
    {
        var rules = new List<string> { "||ads.example^" };
        var filtering = false;
        var postCount = 0;
        var http = new FakeHttp((req, body) =>
        {
            if (req.Headers.Authorization?.Parameter != Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:pw"))) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (req.Method == HttpMethod.Post)
            {
                postCount++;
                if (req.Content?.Headers.ContentType?.ToString() != "application/json")
                    return new HttpResponseMessage(HttpStatusCode.UnsupportedMediaType) { Content = new StringContent("only content-type application/json is allowed\n") };
                if (req.Content is not ByteArrayContent || req.Content.Headers.ContentLength is not > 0)
                    return new HttpResponseMessage(HttpStatusCode.LengthRequired);
            }
            switch (req.RequestUri!.AbsolutePath)
            {
                case "/control/status": return FakeHttp.Ok("""{"version":"v0.107.60"}""");
                case "/control/filtering/status": return FakeHttp.Ok(JsonSerializer.Serialize(new { enabled = filtering, interval = 12, filters = Array.Empty<object>(), user_rules = rules }));
                case "/control/filtering/config":
                    filtering = JsonDocument.Parse(body).RootElement.GetProperty("enabled").GetBoolean();
                    return FakeHttp.Ok("");
                case "/control/filtering/set_rules":
                    rules = JsonDocument.Parse(body).RootElement.GetProperty("rules").EnumerateArray().Select(x => x.GetString()!).ToList();
                    return FakeHttp.Ok("");
                default: return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        });
        var apply = Apply(http);
        _data.Settings.Set(DnsCheckSettings.Key, new DnsCheckSettings(GamestashIp: "192.168.1.20", Kind: "adguard", AdguardUrl: "http://192.168.1.4:3000", AdguardUser: "admin", AdguardPassword: apply.Protect("pw")));

        var r = await apply.ApplyAsync(DnsKinds.Adguard, false, default);
        Assert.True(r.Ok, string.Join(", ", r.Steps));
        Assert.Equal(2, postCount);
        Assert.True(filtering);
        Assert.Equal("||ads.example^", rules[0]);
        Assert.Equal("! gamestash begin", rules[1]);
        Assert.Contains("||lancache.steamcontent.com^$dnsrewrite=192.168.1.20", rules);

        var again = await apply.ApplyAsync(DnsKinds.Adguard, false, default);
        Assert.True(again.Ok);
        Assert.Equal("unchanged", again.Steps.Single(s => s.Id == "a_rules").Status);
        Assert.Equal(2, postCount);

        var removed = await apply.RemoveAsync(DnsKinds.Adguard, default);
        Assert.True(removed.Ok, string.Join(", ", removed.Steps));
        Assert.Equal(3, postCount);
        Assert.Equal(["||ads.example^"], rules);
        Assert.False(apply.State.Auto);
    }

    [Fact]
    public async Task Adguard_remove_clears_empty_rules_and_reports_filtering_errors()
    {
        List<string>? rules = null;
        var filtering = true;
        var failConfig = false;
        var postPaths = new List<string>();
        var http = new FakeHttp((req, body) =>
        {
            if (req.Headers.Authorization?.Parameter != Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:pw"))) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (req.Method == HttpMethod.Post)
            {
                postPaths.Add(req.RequestUri!.AbsolutePath);
                if (req.Content?.Headers.ContentType?.ToString() != "application/json")
                    return new HttpResponseMessage(HttpStatusCode.UnsupportedMediaType) { Content = new StringContent("only content-type application/json is allowed\n") };
                if (req.Content is not ByteArrayContent || req.Content.Headers.ContentLength is not > 0)
                    return new HttpResponseMessage(HttpStatusCode.LengthRequired);
            }
            switch (req.RequestUri!.AbsolutePath)
            {
                case "/control/status": return FakeHttp.Ok("""{"version":"v0.107.60"}""");
                case "/control/filtering/status": return FakeHttp.Ok(JsonSerializer.Serialize(new { enabled = filtering, interval = 24, filters = Array.Empty<object>(), user_rules = rules }));
                case "/control/filtering/config":
                    if (failConfig) return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("invalid interval\n") };
                    filtering = JsonDocument.Parse(body).RootElement.GetProperty("enabled").GetBoolean();
                    return FakeHttp.Ok("");
                case "/control/filtering/set_rules":
                    rules = JsonDocument.Parse(body).RootElement.GetProperty("rules").EnumerateArray().Select(x => x.GetString()!).ToList();
                    return FakeHttp.Ok("");
                default: return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        });
        var apply = Apply(http);
        _data.Settings.Set(DnsCheckSettings.Key, new DnsCheckSettings(GamestashIp: "192.168.1.20", Kind: "adguard", AdguardUrl: "http://192.168.1.4:3000/#filters", AdguardUser: "admin", AdguardPassword: apply.Protect("pw")));

        var applied = await apply.ApplyAsync(DnsKinds.Adguard, false, default);
        Assert.True(applied.Ok, string.Join(", ", applied.Steps));
        Assert.Equal(["/control/filtering/set_rules"], postPaths);
        Assert.NotNull(rules);
        Assert.Equal("! gamestash begin", rules![0]);
        Assert.Equal("! gamestash end", rules[^1]);

        var removed = await apply.RemoveAsync(DnsKinds.Adguard, default);
        Assert.True(removed.Ok, string.Join(", ", removed.Steps));
        Assert.Empty(rules);
        Assert.Equal(["/control/filtering/set_rules", "/control/filtering/set_rules"], postPaths);
        Assert.False(apply.State.Auto);

        var removedAgain = await apply.RemoveAsync(DnsKinds.Adguard, default);
        Assert.True(removedAgain.Ok);
        Assert.Equal("unchanged", removedAgain.Steps.Single(s => s.Id == "a_rules").Status);
        Assert.Equal(2, postPaths.Count);

        filtering = false;
        failConfig = true;
        var failed = await apply.ApplyAsync(DnsKinds.Adguard, false, default);
        Assert.False(failed.Ok);
        Assert.Equal(new ApplyStep("a_filtering", "failed", "HTTP 400: invalid interval"), failed.Steps.Last());
    }

    [Fact]
    public async Task Technitium_gets_apps_health_check_zone_record_and_lancache_config()
    {
        var installed = new List<string> { "LanCache" };
        var configs = new Dictionary<string, string>
        {
            ["LanCache"] = """{ "lanCacheEnabled": false, "globalCacheAddresses": ["192.168.1.10"], "cacheAddresses": { "steam": ["192.168.1.10"] } }""",
        };
        var zones = new List<string>();
        var added = new List<string>();
        var http = new FakeHttp((req, body) =>
        {
            if (req.Headers.Authorization?.ToString() != "Bearer tok") return FakeHttp.Ok("""{"status":"invalid-token"}""");
            var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
            string Ok(object response) => JsonSerializer.Serialize(new { status = "ok", response });
            switch (req.RequestUri.AbsolutePath)
            {
                case "/api/apps/list": return FakeHttp.Ok(Ok(new { apps = installed.Select(n => new { name = n }) }));
                case "/api/apps/listStoreApps": return FakeHttp.Ok(Ok(new { storeApps = new[] { new { name = "Failover", url = "https://download.technitium.com/dns/apps/FailoverApp.zip" } } }));
                case "/api/apps/downloadAndInstall":
                    installed.Add(q["name"]!);
                    configs[q["name"]!] = """{ "healthChecks": [ { "name": "ping", "type": "ping" } ] }""";
                    return FakeHttp.Ok(Ok(new { }));
                case "/api/apps/config/get": return FakeHttp.Ok(Ok(new { config = configs.GetValueOrDefault(q["name"]!) }));
                case "/api/apps/config/set":
                    if (req.Content?.Headers.ContentType?.MediaType != "application/x-www-form-urlencoded" || req.Content.Headers.ContentLength is not > 0)
                        return new HttpResponseMessage(HttpStatusCode.BadRequest);
                    configs[q["name"]!] = System.Web.HttpUtility.ParseQueryString(body)["config"]!;
                    return FakeHttp.Ok(Ok(new { }));
                case "/api/zones/list": return FakeHttp.Ok(Ok(new { zones = zones.Select(z => new { name = z }) }));
                case "/api/zones/create":
                    zones.Add(q["zone"]!);
                    return FakeHttp.Ok(Ok(new { }));
                case "/api/zones/records/get": return FakeHttp.Ok(Ok(new { records = Array.Empty<object>() }));
                case "/api/zones/records/add":
                    added.Add($"{q["domain"]} {q["type"]} {q["appName"]} {q["classPath"]} {q["recordData"]} {q["overwrite"]}");
                    return FakeHttp.Ok(Ok(new { }));
                default: return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        });
        var apply = Apply(http);
        _data.Settings.Set(DnsCheckSettings.Key, new DnsCheckSettings("192.168.1.2", "192.168.1.20", TechnitiumToken: "tok", Kind: "technitium"));

        var r = await apply.ApplyAsync(DnsKinds.Technitium, true, default);
        Assert.True(r.Ok, string.Join(", ", r.Steps));
        Assert.Equal(["t_connect", "t_app", "t_failover_app", "t_health", "t_zone", "t_record", "t_config"], r.Steps.Select(s => s.Id));
        Assert.Equal("unchanged", r.Steps[1].Status);
        Assert.Equal("done", r.Steps[2].Status);
        Assert.Equal(["gamestash.internal"], zones);
        Assert.Equal("""cache.gamestash.internal APP Failover Failover.Address {"primary":["192.168.1.20"],"healthCheck":"gamestash","allowTxtStatus":true} true""", added.Single());

        using var health = JsonDocument.Parse(configs["Failover"]);
        var checks = health.RootElement.GetProperty("healthChecks").EnumerateArray().ToArray();
        Assert.Equal(["ping", "gamestash"], checks.Select(c => c.GetProperty("name").GetString()));
        Assert.Equal("http://192.168.1.20/lancache-heartbeat", checks[1].GetProperty("url").GetString());

        using var lc = JsonDocument.Parse(configs["LanCache"]);
        Assert.True(lc.RootElement.GetProperty("lanCacheEnabled").GetBoolean());
        Assert.Equal("cache.gamestash.internal", lc.RootElement.GetProperty("globalCacheAddresses")[0].GetString());
        Assert.True(lc.RootElement.GetProperty("fallbackOnCnameTargetNoAnswer").GetBoolean());
        // per-platform addresses are the admin's: left alone
        Assert.Equal("192.168.1.10", lc.RootElement.GetProperty("cacheAddresses").GetProperty("steam")[0].GetString());
        Assert.Equal("cache.gamestash.internal", _data.Settings.Get<DnsCheckSettings>(DnsCheckSettings.Key)!.FailoverName);

        // a second run finds everything in place (the record lookup can't tell here, so it is written again)
        var again = await apply.ApplyAsync(DnsKinds.Technitium, true, default);
        Assert.Equal("unchanged", again.Steps.Single(s => s.Id == "t_health").Status);
        Assert.Equal("unchanged", again.Steps.Single(s => s.Id == "t_config").Status);

        _data.Settings.Set(DnsCheckSettings.Key, new DnsCheckSettings("192.168.1.2", "192.168.1.20", TechnitiumToken: "old"));
        var bad = await apply.ApplyAsync(DnsKinds.Technitium, true, default);
        Assert.Equal(new ApplyStep("request", "failed", "token"), bad.Steps.Single());

        var proxyErr = Apply(new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>502</html>", Encoding.UTF8, "text/html") }));
        _data.Settings.Set(DnsCheckSettings.Key, new DnsCheckSettings("192.168.1.2", "192.168.1.20", TechnitiumToken: "tok"));
        var err = await proxyErr.ApplyAsync(DnsKinds.Technitium, false, default);
        Assert.False(err.Ok);
        Assert.Equal(new ApplyStep("request", "failed", "HTTP 502"), err.Steps.Single());
    }

    [Fact]
    public async Task Technitium_failover_uses_configured_cache_port_and_clears_stale_failover_name()
    {
        var configs = new Dictionary<string, string>
        {
            ["LanCache"] = """{ "lanCacheEnabled": false, "globalCacheAddresses": [] }""",
            ["Failover"] = """{ "healthChecks": [] }""",
        };
        var http = new FakeHttp((req, body) =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
            string Ok(object response) => JsonSerializer.Serialize(new { status = "ok", response });
            return req.RequestUri.AbsolutePath switch
            {
                "/api/apps/list" => FakeHttp.Ok(Ok(new { apps = new[] { new { name = "LanCache" }, new { name = "Failover" } } })),
                "/api/apps/config/get" => FakeHttp.Ok(Ok(new { config = configs[q["name"]!] })),
                "/api/apps/config/set" => SetCfg(q["name"]!, body, Ok),
                "/api/zones/list" => FakeHttp.Ok(Ok(new { zones = new[] { new { name = "gamestash.internal" } } })),
                "/api/zones/records/get" => FakeHttp.Ok(Ok(new { records = Array.Empty<object>() })),
                "/api/zones/records/add" => FakeHttp.Ok(Ok(new { })),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        HttpResponseMessage SetCfg(string name, string body, Func<object, string> ok)
        {
            configs[name] = System.Web.HttpUtility.ParseQueryString(body)["config"]!;
            return FakeHttp.Ok(ok(new { }));
        }

        var cfg9080 = _data.Config with { CachePort = 9080 };
        var apply = Apply(http, cfg9080);
        _data.Settings.Set(DnsCheckSettings.Key, new DnsCheckSettings("192.168.1.2", "192.168.1.20", TechnitiumToken: "tok", Kind: DnsKinds.Technitium));

        var withFo = await apply.ApplyAsync(DnsKinds.Technitium, failover: true, default);
        Assert.True(withFo.Ok);
        Assert.True(apply.State.Failover);
        Assert.Equal("cache.gamestash.internal", _data.Settings.Get<DnsCheckSettings>(DnsCheckSettings.Key)!.FailoverName);
        using (var health = JsonDocument.Parse(configs["Failover"]))
        {
            var url = health.RootElement.GetProperty("healthChecks")[0].GetProperty("url").GetString();
            Assert.Equal("http://192.168.1.20:9080/lancache-heartbeat", url);
        }

        // Re-applying Technitium with failover=false clears DnsApply.FailoverName
        var withoutFo = await apply.ApplyAsync(DnsKinds.Technitium, failover: false, default);
        Assert.True(withoutFo.Ok);
        Assert.False(apply.State.Failover);
        Assert.Equal("", _data.Settings.Get<DnsCheckSettings>(DnsCheckSettings.Key)!.FailoverName);

        // CachePort <= 0 rejects failover healthcheck cleanly
        var applyPortZero = Apply(http, _data.Config with { CachePort = 0 });
        var rejected = await applyPortZero.ApplyAsync(DnsKinds.Technitium, failover: true, default);
        Assert.False(rejected.Ok);
        Assert.Equal("t_health", rejected.Steps.Last().Id);
        Assert.Equal("failed", rejected.Steps.Last().Status);
    }

    [Fact]
    public async Task Adguard_apply_forces_failover_false_and_preserves_custom_failover_name()
    {
        var http = new FakeHttp((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/control/status" => FakeHttp.Ok("""{"version":"v0.107.60"}"""),
            "/control/filtering/status" => FakeHttp.Ok("""{"enabled":true,"interval":24,"user_rules":[]}"""),
            "/control/filtering/set_rules" => FakeHttp.Ok(""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var apply = Apply(http);
        _data.Settings.Set(DnsCheckSettings.Key, new DnsCheckSettings(
            GamestashIp: "192.168.1.20",
            FailoverName: "custom.home.arpa",
            Kind: DnsKinds.Adguard,
            AdguardUrl: "http://192.168.1.4:3000",
            AdguardUser: "admin",
            AdguardPassword: apply.Protect("pw")));

        var r = await apply.ApplyAsync(DnsKinds.Adguard, failover: true, default);
        Assert.True(r.Ok);
        Assert.False(apply.State.Failover);
        Assert.Equal("custom.home.arpa", _data.Settings.Get<DnsCheckSettings>(DnsCheckSettings.Key)!.FailoverName);
    }

    [Fact]
    public async Task Dns_check_accepts_self_signed_technitium_https_certificates()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < 2 && !cts.IsCancellationRequested; i++)
            {
                using var tcp = await listener.AcceptTcpClientAsync(cts.Token);
                using var ssl = new SslStream(tcp.GetStream(), false);
                await ssl.AuthenticateAsServerAsync(cert, clientCertificateRequired: false, checkCertificateRevocation: false);
                var buf = new byte[4096];
                var read = await ssl.ReadAsync(buf, cts.Token);
                var head = Encoding.ASCII.GetString(buf, 0, read);
                var json = head.Contains("/api/apps/list", StringComparison.Ordinal)
                    ? """{"status":"ok","response":{"apps":[{"name":"LanCache"}]}}"""
                    : """{"status":"ok","response":{"config":"{\"lanCacheEnabled\":true}"}}""";
                var payload = Encoding.UTF8.GetBytes(json);
                var resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                await ssl.WriteAsync(Encoding.ASCII.GetBytes(resp), cts.Token);
                await ssl.WriteAsync(payload, cts.Token);
                await ssl.FlushAsync(cts.Token);
            }
        }, cts.Token);

        var probe = new FakeDns { Default = _ => FakeDns.A(Ours.ToString()) };
        using var app = new AppFactory().WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IDnsProbe>(probe)));
        var check = app.Services.GetRequiredService<DnsCheck>();
        var res = await check.RunAsync(new DnsCheckSettings("192.168.1.2", Ours.ToString(), "", $"https://127.0.0.1:{port}", "tok"), cts.Token);

        Assert.NotNull(res.Technitium);
        Assert.Null(res.Technitium!.Error);
        Assert.True(res.Technitium.LanCacheEnabled);
        await server;
    }

    [Fact]
    public void Version_texts_name_the_server()
    {
        Assert.Equal(DnsKinds.Dnsmasq, DnsDetect.KindOfVersion("dnsmasq-2.93"));
        Assert.Equal(DnsKinds.Pihole, DnsDetect.KindOfVersion("dnsmasq-pi-hole-v2.91"));
        Assert.Equal(DnsKinds.Unbound, DnsDetect.KindOfVersion("unbound 1.26.2"));
        Assert.Equal(DnsKinds.Bind, DnsDetect.KindOfVersion("9.20.31"));
        Assert.Null(DnsDetect.KindOfVersion("none of your business"));
    }

    [Fact]
    public async Task Gamestash_dns_stops_routing_to_cache_when_store_has_write_problem()
    {
        var fwd = new FakeForwarder();
        using var baseApp = new AppFactory(new Dictionary<string, string>
        {
            ["GAMESTASH_CACHE_PORT"] = "0",
            ["GAMESTASH_HTTPS_PORT"] = "0",
            ["GAMESTASH_DNS_PORT"] = "0",
        });
        using var app = baseApp.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IDnsForwarder>(fwd)));
        app.Services.GetRequiredService<Settings>().Set(DnsCheckSettings.Key, new DnsCheckSettings("192.168.1.2", "192.168.1.20"));
        var dns = app.Services.GetRequiredService<GamestashDns>();
        var store = app.Services.GetRequiredService<CacheStore>();

        Assert.True(dns.Current().Healthy);

        store.WriteFailed(new IOException("Read-only file system"));
        // Handle reacts immediately even before the 2-second setup cache expires
        var query = Query("lancache.steamcontent.com", DnsWire.A);
        var reply = await dns.Handle(query, IPAddress.Parse("192.168.1.50"), tcp: false, CancellationToken.None);
        Assert.NotNull(reply);
        Assert.Equal(0, dns.Now().Local);
        Assert.Equal(1, dns.Now().Forwarded);
        Assert.Equal(1, fwd.Calls);

        // Fresh setup computation also marks Healthy = false while WriteProblem is set
        await dns.ApplyAsync(CancellationToken.None);
        Assert.False(dns.Current().Healthy);

        store.WriteWorked();
        await dns.ApplyAsync(CancellationToken.None);
        Assert.True(dns.Current().Healthy);
    }

    [Fact]
    public async Task Detect_recognizes_pihole_from_admin_page()
    {
        var probe = new FakeDns { Version = "dnsmasq-pi-hole-v2.91" };
        var http = new FakeHttp((req, _) => req.RequestUri!.AbsoluteUri == "http://192.168.1.3/admin/"
            ? FakeHttp.Ok("<html><title>Pi-hole - pihole</title></html>")
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var own = new GamestashDns(_data.Config, _data.Settings, Domains(), null!, new DnsResponder(new FakeForwarder()), NullLogger<GamestashDns>.Instance);
        var detect = new DnsDetect(probe, http, own);

        var res = await detect.RunAsync(new IPEndPoint(IPAddress.Parse("192.168.1.3"), 53), default);
        Assert.Equal(DnsKinds.Pihole, res.Kind);
        Assert.Equal("dnsmasq-pi-hole-v2.91", res.Version);
    }
}

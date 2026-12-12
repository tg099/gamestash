using System.Net;
using Gamestash.Extras.Dns;
using Gamestash.Proxy;
using Gamestash.Web;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests.Extras;

/// <summary>A LanCache DNS in a dictionary: name → answer.</summary>
internal sealed class FakeDns : IDnsProbe
{
    public Dictionary<(string, DnsQuery), DnsAnswer> Answers { get; } = [];
    public Func<string, DnsAnswer> Default { get; set; } = _ => new DnsAnswer(true, "NXDomain", [], [], []);
    public List<string> Asked { get; } = [];

    public Task<DnsAnswer> QueryAsync(IPEndPoint server, string name, DnsQuery type, CancellationToken ct)
    {
        lock (Asked) Asked.Add(name);
        return Task.FromResult(Answers.TryGetValue((name, type), out var a) ? a : Default(name));
    }

    public string? Version { get; set; }

    public Task<string?> VersionAsync(IPEndPoint server, CancellationToken ct) => Task.FromResult(Version);

    public static DnsAnswer A(params string[] ips) => new(true, "NoError", ips, [], []);
}

public sealed class DnsCheckTests : IDisposable
{
    private const string Ours = "192.168.1.20";
    private readonly TempData _data = new();
    private readonly FakeDns _dns = new();

    public void Dispose() => _data.Dispose();

    private DnsCheck Make(FakeHttp? http = null) => new(
        new CacheDomains(_data.Config, new FakeHttp((_, _) => FakeHttp.Ok()), NullLogger<CacheDomains>.Instance),
        _dns, http ?? new FakeHttp((_, _) => FakeHttp.Ok()), _data.Settings, TimeProvider.System);

    [Fact]
    public void Answers_are_judged_against_our_address()
    {
        Assert.Equal("ok", DnsCheck.Judge(FakeDns.A("10.0.0.1", Ours), Ours));
        Assert.Equal("elsewhere", DnsCheck.Judge(FakeDns.A("23.1.2.3"), Ours));
        Assert.Equal("cname_only", DnsCheck.Judge(new DnsAnswer(true, "NoError", [], ["cache.gamestash.internal"], []), Ours));
        Assert.Equal("cname_only", DnsCheck.Judge(new DnsAnswer(true, "NoError", [], ["cache.gamestash.internal"], []), Ours, "cache.gamestash.internal"));
        Assert.Equal("elsewhere", DnsCheck.Judge(new DnsAnswer(true, "NoError", [], ["edge.cdn.example"], []), Ours, "cache.gamestash.internal"));
        Assert.Equal("missing", DnsCheck.Judge(new DnsAnswer(true, "NXDomain", [], [], []), Ours));
        Assert.Equal("no_answer", DnsCheck.Judge(DnsAnswer.Silent, Ours));

        Assert.Equal("ok", DnsCheck.Combine(["ok", "ok"]));
        Assert.Equal("partial", DnsCheck.Combine(["ok", "elsewhere"]));
        Assert.Equal("elsewhere", DnsCheck.Combine(["missing", "elsewhere"]));
    }

    [Fact]
    public void Failover_txt_status_is_read()
    {
        var (h, reason, txt) = DnsCheck.Health(
            ["app=failover; addressType=Primary; address=192.168.1.20; healthCheck=gamestash; healthCheckUrl=http://192.168.1.20/lancache-heartbeat; healthStatus=Healthy;"], Ours);
        Assert.Equal("Healthy", h);
        Assert.Null(reason);
        Assert.NotNull(txt);

        (h, reason, _) = DnsCheck.Health(["app=failover; addressType=Primary; address=192.168.1.20; healthCheck=gamestash; healthStatus=Failed; failureReason=Connection refused;"], Ours);
        Assert.Equal("Failed", h);
        Assert.Equal("Connection refused", reason);

        Assert.Null(DnsCheck.Health(["v=spf1 -all"], Ours).Health);
    }

    [Fact]
    public void Server_addresses_take_an_optional_port()
    {
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.168.1.2"), 53), DnsCheck.ParseServer("192.168.1.2"));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.168.1.2"), 5353), DnsCheck.ParseServer(" 192.168.1.2:5353 "));
        Assert.Equal(53, DnsCheck.ParseServer("fd00::2").Port);
        Assert.Equal("extras_dns_server", Assert.Throws<ApiException>(() => DnsCheck.ParseServer("dns.local")).Code);
    }

    [Fact]
    public void Every_platform_gets_sample_names_wildcards_included()
    {
        var samples = Make().Samples().ToDictionary(s => s.Service, s => s.Names);
        Assert.DoesNotContain("test", samples.Keys);
        Assert.Equal(["lancache.steamcontent.com"], samples["steam"]);
        Assert.Contains("us.cdn.blizzard.com", samples["blizzard"]);
        // Ubisoft is only a wildcard in the list
        Assert.Equal("uplaypc-s-ubisoft.cdn.ubi.com", samples["uplay"][0]);
        Assert.All(samples.Values, n => Assert.InRange(n.Length, 1, 2));
    }

    [Fact]
    public async Task Check_reports_platforms_steam_and_failover()
    {
        // the LanCache app answers everything with Gamestash, except Epic, which is switched off in the app
        _dns.Default = name => name.EndsWith("epicgames.com") ? FakeDns.A("151.101.2.1") : FakeDns.A(Ours);
        _dns.Answers[("cache.gamestash.internal", DnsQuery.Txt)] = new DnsAnswer(true, "NoError", [], [],
            ["app=failover; addressType=Primary; address=192.168.1.20; healthCheck=gamestash; healthStatus=Healthy;"]);
        var r = await Make().RunAsync(new DnsCheckSettings("192.168.1.2", Ours, "cache.gamestash.internal"), default);

        Assert.True(r.Reachable);
        Assert.Equal("ok", r.Steam.Status);
        Assert.Equal("steam", r.Platforms[0].Service);
        Assert.Equal("elsewhere", r.Platforms.Single(p => p.Service == "epicgames").Status);
        Assert.Equal("ok", r.Platforms.Single(p => p.Service == "blizzard").Status);
        Assert.Equal("ok", r.Failover!.Status);
        Assert.Equal("Healthy", r.Failover.Health);
        Assert.Null(r.Technitium);
    }

    [Fact]
    public async Task Silent_server_stops_after_the_first_question()
    {
        _dns.Default = _ => DnsAnswer.Silent;
        var r = await Make().RunAsync(new DnsCheckSettings("192.168.1.2", Ours), default);
        Assert.False(r.Reachable);
        Assert.Empty(r.Platforms);
        Assert.Single(_dns.Asked);
    }

    [Fact]
    public async Task Technitium_app_config_is_read_with_the_token()
    {
        _dns.Default = _ => FakeDns.A(Ours);
        var http = new FakeHttp((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/api/apps/list" => FakeHttp.Ok("""{"response":{"apps":[{"name":"Failover","version":"7"},{"name":"LanCache","version":"1.2"}]},"status":"ok"}"""),
            "/api/apps/config/get" => FakeHttp.Ok("""{"response":{"config":"{\n  \"lanCacheEnabled\": true,\n  \"globalCacheAddresses\": [\"cache.gamestash.internal\"],\n  \"cacheAddresses\": {},\n  \"fallbackOnCnameTargetNoAnswer\": false, // still off\n}"},"status":"ok"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var r = await Make(http).RunAsync(new DnsCheckSettings("192.168.1.2", Ours, "", "", "tok en"), default);
        var t = r.Technitium!;
        Assert.Null(t.Error);
        Assert.Equal("LanCache", t.App);
        Assert.True(t.LanCacheEnabled);
        Assert.Equal(["cache.gamestash.internal"], t.GlobalCacheAddresses);
        Assert.False(t.FallbackOnCnameTargetNoAnswer);
        Assert.Empty(t.CacheAddresses!);
        var sent = http.Requests.ToArray();
        Assert.Equal("http://192.168.1.2:5380/api/apps/list?token=tok%20en", sent[0].Uri.AbsoluteUri);
        Assert.Equal("http://192.168.1.2:5380/api/apps/config/get?token=tok%20en&name=LanCache", sent[1].Uri.AbsoluteUri);
        // Technitium 15 wants the token as a bearer header
        Assert.Equal("Bearer tok en", sent[0].Authorization);
    }

    [Fact]
    public async Task Providers_ipv6_addresses_count_as_going_past_the_cache()
    {
        // dnsmasq with address=/x/ip only: A is right, AAAA comes from the internet
        _dns.Default = _ => FakeDns.A(Ours);
        _dns.Answers[(DnsCheck.SteamName, DnsQuery.Aaaa)] = FakeDns.A("2a01:bc80:5:111::6");
        var r = await Make().RunAsync(new DnsCheckSettings("192.168.1.2", Ours), default);
        Assert.Equal("ipv6", r.Steam.Status);
        Assert.Equal(["2a01:bc80:5:111::6"], r.Steam.Ipv6);
        Assert.Equal("ipv6", r.Platforms.Single(p => p.Service == "steam").Status);
        Assert.Equal("ok", r.Platforms.Single(p => p.Service == "blizzard").Status);
        Assert.Equal("ipv6", DnsCheck.Combine(["ok", "ipv6"]));
        Assert.Equal("elsewhere", DnsCheck.Combine(["ipv6", "elsewhere"]));
    }

    [Fact]
    public async Task Technitium_wrong_token_is_explained()
    {
        _dns.Default = _ => FakeDns.A(Ours);
        var http = new FakeHttp((_, _) => FakeHttp.Ok("""{"status":"invalid-token","errorMessage":"Invalid token or session expired."}"""));
        var r = await Make(http).RunAsync(new DnsCheckSettings("192.168.1.2", Ours, "", "http://dns.local:5380/", "x"), default);
        Assert.Equal("token", r.Technitium!.Error);
        Assert.StartsWith("http://dns.local:5380/api/apps/list", http.Requests.Single().Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Technitium_base_url_normalizes_missing_scheme_and_ui_fragments()
    {
        _dns.Default = _ => FakeDns.A(Ours);
        var http = new FakeHttp((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/api/apps/list" => FakeHttp.Ok("""{"response":{"apps":[{"name":"LanCache"}]},"status":"ok"}"""),
            "/api/apps/config/get" => FakeHttp.Ok("""{"response":{"config":"{\"lanCacheEnabled\":true}"},"status":"ok"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var r = await Make(http).RunAsync(new DnsCheckSettings("192.168.1.2", Ours, "", "192.168.1.2:5380/#apps", "tok"), default);
        Assert.Null(r.Technitium!.Error);
        Assert.True(r.Technitium.LanCacheEnabled);
        Assert.StartsWith("http://192.168.1.2:5380/api/apps/list", http.Requests.First().Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Ipv6_gamestash_address_queries_aaaa_records()
    {
        const string oursV6 = "fd00::20";
        _dns.Default = _ => new DnsAnswer(true, "NoError", [], [], []);
        _dns.Answers[(DnsCheck.SteamName, DnsQuery.Aaaa)] = FakeDns.A(oursV6);
        var r = await Make().RunAsync(new DnsCheckSettings("192.168.1.2", oursV6), default);
        Assert.True(r.Reachable);
        Assert.Equal("ok", r.Steam.Status);
    }
}

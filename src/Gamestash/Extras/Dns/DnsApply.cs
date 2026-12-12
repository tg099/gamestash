using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gamestash.Data;
using Gamestash.Proxy;
using Gamestash.Steam;

namespace Gamestash.Extras.Dns;

/// <summary>Technitium's HTTP API: token as bearer header (v15+) and in the query (older versions).</summary>
public sealed class TechnitiumApi(HttpClient client, string baseUrl, string token)
{
    public sealed class Failure(string code, string? detail) : Exception(detail ?? code)
    {
        public string Code { get; } = code;
        public string? Detail { get; } = detail;
    }

    public async Task<JsonDocument> CallAsync(string path, IEnumerable<(string Key, string Value)> query, CancellationToken ct, IEnumerable<(string Key, string Value)>? form = null)
    {
        var q = string.Join('&', query.Prepend((Key: "token", Value: token)).Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));
        using var req = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/api/{path}?{q}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (form is not null) req.Content = new FormUrlEncodedContent(form.Select(f => KeyValuePair.Create(f.Key, f.Value)));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(path.Contains("downloadAndInstall") ? 60 : 8));
        using var res = await client.SendAsync(req, cts.Token);
        if (!res.IsSuccessStatusCode && !string.Equals(res.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            res.EnsureSuccessStatusCode();
        var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(cts.Token), default, cts.Token);
        var status = doc.RootElement.TryGetProperty("status", out var st) ? st.GetString() : null;
        if (status == "ok") return doc;
        var msg = doc.RootElement.TryGetProperty("errorMessage", out var em) ? em.GetString() : null;
        doc.Dispose();
        throw new Failure(status == "invalid-token" ? "token" : "api", msg ?? status);
    }
}

/// <summary>When Gamestash last wrote the entries itself, and whether it keeps them current.</summary>
public sealed record DnsApplyState(string Kind = "", bool Auto = false, string? Hash = null, long? AppliedAt = null, string? Error = null, string? Detail = null, bool Failover = false)
{
    public const string Key = "extras.dnsapply";
}

/// <summary>One thing the automatic setup did: done, unchanged (was already right) or failed.</summary>
public sealed record ApplyStep(string Id, string Status, string? Detail = null);

public sealed record ApplyResult(string Kind, bool Ok, IReadOnlyList<ApplyStep> Steps, long At);

/// <summary>
/// Writes the game download names into the admin's DNS server through its API (Technitium, Pi-hole v6,
/// AdGuard Home) and keeps them current: when the domain list or Gamestash's address changes, it writes
/// them again. Entries of its own sit between marker comments; everything else there stays untouched.
/// </summary>
public sealed class DnsApply(CacheDomains domains, IHttpClientFactory http, Settings settings, TokenVault vault, TimeProvider time, ILogger<DnsApply> log) : BackgroundService
{
    public const string ClientName = "extras.dnsapply";
    public const string FailoverZone = "gamestash.internal";
    public const string FailoverName = "cache." + FailoverZone;
    private const string HealthCheck = "gamestash";
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DnsApplyState State => settings.Get<DnsApplyState>(DnsApplyState.Key) ?? new DnsApplyState();

    private DnsCheckSettings Saved => settings.Get<DnsCheckSettings>(DnsCheckSettings.Key) ?? new DnsCheckSettings();

    public string? Reveal(string? stored) => stored is { Length: > 0 } ? vault.Unprotect(stored) : null;
    public string? Protect(string? plain) => plain is { Length: > 0 } ? vault.Protect(plain) : null;

    private static string HashOf(string kind, IPAddress ip, DnsNames names, bool failover) => $"{kind}|{ip}|{names.Hash}|{failover}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(2), time, stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), time);
        do
        {
            try
            {
                await KeepCurrentAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Keeping the DNS entries current failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Writes again what Gamestash set up, if the list or the address changed since.</summary>
    public async Task<ApplyResult?> KeepCurrentAsync(CancellationToken ct)
    {
        var state = State;
        var s = Saved;
        if (!state.Auto || state.Kind != s.Kind || !IPAddress.TryParse(s.GamestashIp.Trim(), out var ip)) return null;
        var failover = state.Kind == DnsKinds.Technitium && state.Failover;
        if (state.Hash == HashOf(state.Kind, ip, DnsNames.From(domains), failover) && state.Error is null) return null;
        var r = await ApplyAsync(state.Kind, failover, ct);
        if (!r.Ok) log.LogWarning("DNS entries in {Kind} not updated: {Step}", r.Kind, r.Steps.LastOrDefault(x => x.Status == "failed")?.Detail);
        return r;
    }

    /// <summary>Sets up the saved kind with the saved access. <paramref name="failover"/>: Technitium only.</summary>
    public async Task<ApplyResult> ApplyAsync(string kind, bool failover, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var s = Saved;
            var steps = new List<ApplyStep>();
            if (!IPAddress.TryParse(s.GamestashIp.Trim(), out var ip)) throw Web.ApiException.BadRequest("extras_dns_ip");
            var names = DnsNames.From(domains);
            try
            {
                switch (kind)
                {
                    case DnsKinds.Technitium: await TechnitiumAsync(s, ip, failover, steps, ct); break;
                    case DnsKinds.Pihole: await PiholeAsync(s, DnsExports.DnsmasqLines(names, new DnsExports.Options(ip)).ToArray(), steps, ct); break;
                    case DnsKinds.Adguard: await AdguardAsync(s, DnsExports.AdguardRules(names, new DnsExports.Options(ip)).ToArray(), steps, ct); break;
                    default: throw Web.ApiException.BadRequest("extras_dns_kind");
                }
            }
            catch (Exception e) when (e is TechnitiumApi.Failure or HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or Stop)
            {
                if (ct.IsCancellationRequested) throw;
                if (e is not Stop) steps.Add(new ApplyStep("request", "failed", Describe(e)));
            }
            var ok = steps.Count > 0 && steps.All(x => x.Status != "failed");
            var at = time.GetUtcNow().ToUnixTimeSeconds();
            var failed = steps.LastOrDefault(x => x.Status == "failed");
            settings.Set(DnsApplyState.Key, new DnsApplyState(kind, true, ok ? HashOf(kind, ip, names, failover) : State.Hash, ok ? at : State.AppliedAt,
                ok ? null : failed?.Id, ok ? null : failed?.Detail, failover));
            return new ApplyResult(kind, ok, steps, at);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Takes Gamestash's entries out again (Pi-hole, AdGuard) and stops keeping them current.</summary>
    public async Task<ApplyResult> RemoveAsync(string kind, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var s = Saved;
            var steps = new List<ApplyStep>();
            try
            {
                switch (kind)
                {
                    case DnsKinds.Pihole: await PiholeAsync(s, null, steps, ct); break;
                    case DnsKinds.Adguard: await AdguardAsync(s, null, steps, ct); break;
                    case DnsKinds.Technitium: steps.Add(new ApplyStep("t_keep", "unchanged")); break;
                    default: throw Web.ApiException.BadRequest("extras_dns_kind");
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or Stop)
            {
                if (ct.IsCancellationRequested) throw;
                if (e is not Stop) steps.Add(new ApplyStep("request", "failed", Describe(e)));
            }
            var ok = steps.All(x => x.Status != "failed");
            if (ok) settings.Set(DnsApplyState.Key, new DnsApplyState(kind, false));
            return new ApplyResult(kind, ok, steps, time.GetUtcNow().ToUnixTimeSeconds());
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Forget() => settings.Set(DnsApplyState.Key, State with { Auto = false });

    private static string Describe(Exception e) => e switch
    {
        TechnitiumApi.Failure f => f.Code == "token" ? "token" : f.Detail ?? f.Code,
        TaskCanceledException => "timeout",
        HttpRequestException h => h.StatusCode is { } code ? $"HTTP {(int)code}" : h.Message,
        _ => e.Message,
    };

    /// <summary>A step failed and said so; the run ends there.</summary>
    private sealed class Stop : Exception;

    private static Stop Fail(List<ApplyStep> steps, string id, string? detail)
    {
        steps.Add(new ApplyStep(id, "failed", detail));
        return new Stop();
    }

    internal static string? NormalizeBaseUrl(string url)
    {
        var u = url.Trim();
        if (u.IndexOfAny(['#', '?']) is >= 0 and var cut) u = u[..cut];
        u = u.TrimEnd('/');
        // what people paste: the admin page instead of the server
        foreach (var tail in new[] { "/index.html", "/login.html", "/admin", "/api", "/control" })
            if (u.EndsWith(tail, StringComparison.OrdinalIgnoreCase)) u = u[..^tail.Length];
        u = u.TrimEnd('/');
        if (u.Length == 0) return null;
        if (!u.Contains("://")) u = "http://" + u;
        return Uri.TryCreate(u, UriKind.Absolute, out var root) && root.Scheme is ("http" or "https") ? u : null;
    }

    private static string BaseUrl(string url, string id, List<ApplyStep> steps) =>
        NormalizeBaseUrl(url) ?? throw Fail(steps, id, "url");

    // ------------------------------------------------------------------ Technitium
    private async Task TechnitiumAsync(DnsCheckSettings s, IPAddress ip, bool failover, List<ApplyStep> steps, CancellationToken ct)
    {
        if (s.TechnitiumToken is not { Length: > 0 } token) throw Fail(steps, "t_connect", "token");
        var server = DnsCheck.ParseServer(s.DnsServer.Length > 0 ? s.DnsServer : "127.0.0.1");
        var api = new TechnitiumApi(http.CreateClient(ClientName), BaseUrl(DnsCheck.TechnitiumBase(s, server), "t_connect", steps), token);

        JsonElement[] apps;
        using (var list = await api.CallAsync("apps/list", [], ct))
            apps = list.RootElement.GetProperty("response").GetProperty("apps").EnumerateArray().Select(a => a.Clone()).ToArray();
        steps.Add(new ApplyStep("t_connect", "done"));
        string? Installed(string part) => apps.Select(a => a.GetProperty("name").GetString() ?? "").FirstOrDefault(n => n.Contains(part, StringComparison.OrdinalIgnoreCase));

        async Task<string> Ensure(string part, string id)
        {
            if (Installed(part) is { } name)
            {
                steps.Add(new ApplyStep(id, "unchanged", name));
                return name;
            }
            using var store = await api.CallAsync("apps/listStoreApps", [], ct);
            var entry = store.RootElement.GetProperty("response").GetProperty("storeApps").EnumerateArray()
                .FirstOrDefault(a => (a.GetProperty("name").GetString() ?? "").Contains(part, StringComparison.OrdinalIgnoreCase));
            if (entry.ValueKind != JsonValueKind.Object) throw Fail(steps, id, "store");
            var n = entry.GetProperty("name").GetString()!;
            using (await api.CallAsync("apps/downloadAndInstall", [("name", n), ("url", entry.GetProperty("url").GetString()!)], ct)) { }
            steps.Add(new ApplyStep(id, "done", n));
            return n;
        }

        var lancache = await Ensure("lancache", "t_app");
        string target = ip.ToString();
        if (failover)
        {
            var fo = await Ensure("failover", "t_failover_app");

            // the health check: Technitium asks Gamestash's heartbeat every 15 seconds
            JsonObject cfg;
            using (var got = await api.CallAsync("apps/config/get", [("name", fo)], ct))
                cfg = ParseObject(got.RootElement.GetProperty("response").GetProperty("config").GetString());
            var checks = cfg["healthChecks"] as JsonArray ?? [];
            var want = new JsonObject
            {
                ["name"] = HealthCheck,
                ["type"] = "http",
                ["interval"] = 15,
                ["retries"] = 2,
                ["timeout"] = 5,
                ["url"] = $"http://{(ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip)}/lancache-heartbeat",
            };
            var have = checks.OfType<JsonObject>().FirstOrDefault(c => (string?)c["name"] == HealthCheck);
            if (have is not null && JsonNode.DeepEquals(have, want)) steps.Add(new ApplyStep("t_health", "unchanged"));
            else
            {
                if (have is not null) checks.Remove(have);
                checks.Add(want);
                cfg["healthChecks"] = checks;
                using (await api.CallAsync("apps/config/set", [("name", fo)], ct, [("config", cfg.ToJsonString(Indented))])) { }
                steps.Add(new ApplyStep("t_health", "done"));
            }

            // its own zone with the APP record that answers only while Gamestash is healthy
            bool zoneThere;
            using (var zones = await api.CallAsync("zones/list", [], ct))
                zoneThere = zones.RootElement.GetProperty("response").GetProperty("zones").EnumerateArray()
                    .Any(z => string.Equals(z.GetProperty("name").GetString(), FailoverZone, StringComparison.OrdinalIgnoreCase));
            if (zoneThere) steps.Add(new ApplyStep("t_zone", "unchanged", FailoverZone));
            else
            {
                using (await api.CallAsync("zones/create", [("zone", FailoverZone), ("type", "Primary")], ct)) { }
                steps.Add(new ApplyStep("t_zone", "done", FailoverZone));
            }
            var data = new JsonObject { ["primary"] = new JsonArray(ip.ToString()), ["healthCheck"] = HealthCheck, ["allowTxtStatus"] = true };
            bool recordOk;
            using (var recs = await api.CallAsync("zones/records/get", [("domain", FailoverName), ("zone", FailoverZone)], ct))
                recordOk = recs.RootElement.GetProperty("response").GetProperty("records").EnumerateArray()
                    .Where(r => r.GetProperty("type").GetString() == "APP")
                    .Any(r => r.TryGetProperty("rData", out var rd) && rd.TryGetProperty("data", out var d) && d.GetString() is { } text && SameJson(text, data));
            if (recordOk) steps.Add(new ApplyStep("t_record", "unchanged", FailoverName));
            else
            {
                using (await api.CallAsync("zones/records/add", [("domain", FailoverName), ("zone", FailoverZone), ("type", "APP"), ("ttl", "30"), ("overwrite", "true"),
                    ("appName", fo), ("classPath", "Failover.Address"), ("recordData", data.ToJsonString())], ct)) { }
                steps.Add(new ApplyStep("t_record", "done", FailoverName));
            }
            target = FailoverName;
        }

        // the LanCache app: on, pointing at Gamestash (or the failover name), falling back when that has no answer
        JsonObject lc;
        using (var got = await api.CallAsync("apps/config/get", [("name", lancache)], ct))
            lc = ParseObject(got.RootElement.GetProperty("response").GetProperty("config").GetString());
        var before = lc.ToJsonString();
        lc["lanCacheEnabled"] = true;
        lc["globalCacheAddresses"] = new JsonArray(target);
        if (failover) lc["fallbackOnCnameTargetNoAnswer"] = true;
        if (lc.ToJsonString() == before) steps.Add(new ApplyStep("t_config", "unchanged", target));
        else
        {
            using (await api.CallAsync("apps/config/set", [("name", lancache)], ct, [("config", lc.ToJsonString(Indented))])) { }
            steps.Add(new ApplyStep("t_config", "done", target));
        }
        if (failover && s.FailoverName != FailoverName)
            settings.Set(DnsCheckSettings.Key, s with { FailoverName = FailoverName });
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static JsonObject ParseObject(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject ?? [];

    private static bool SameJson(string text, JsonNode want)
    {
        try
        {
            return JsonNode.DeepEquals(JsonNode.Parse(text), want);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ Pi-hole v6
    private async Task PiholeAsync(DnsCheckSettings s, string[]? lines, List<ApplyStep> steps, CancellationToken ct)
    {
        var root = BaseUrl(s.PiholeUrl, "p_login", steps);
        var client = http.CreateClient(ClientName);
        client.Timeout = TimeSpan.FromSeconds(30);
        string? sid = null;
        HttpRequestMessage Req(HttpMethod m, string path, object? body = null)
        {
            var r = new HttpRequestMessage(m, $"{root}/api/{path}");
            if (sid is not null) r.Headers.Add("X-FTL-SID", sid);
            if (body is not null) r.Content = JsonBody(body);
            return r;
        }
        using (var loginReq = Req(HttpMethod.Post, "auth", new { password = Reveal(s.PiholePassword) ?? "" }))
        using (var login = await client.SendAsync(loginReq, ct))
        {
            if (login.StatusCode == HttpStatusCode.NotFound) throw Fail(steps, "p_login", "v5");
            using var doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("error", out var err))
                throw Fail(steps, "p_login", err.TryGetProperty("key", out var k) && k.GetString() == "api_seats_exceeded" ? "seats" : "password");
            var session = doc.RootElement.GetProperty("session");
            if (!session.GetProperty("valid").GetBoolean()) throw Fail(steps, "p_login", "password");
            sid = session.TryGetProperty("sid", out var sv) ? sv.GetString() : null;
        }
        steps.Add(new ApplyStep("p_login", "done"));
        try
        {
            string[] current;
            using (var req = Req(HttpMethod.Get, "config/misc/dnsmasq_lines"))
            using (var res = await client.SendAsync(req, ct))
            {
                if (!res.IsSuccessStatusCode) throw Fail(steps, "p_lines", await HttpErrorAsync(res, ct));
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                current = doc.RootElement.GetProperty("config").GetProperty("misc").GetProperty("dnsmasq_lines").EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
            }
            var merged = DnsExports.Merge(current, lines, "#");
            if (merged.SequenceEqual(current)) steps.Add(new ApplyStep("p_lines", "unchanged"));
            else
            {
                // Pi-hole restarts its DNS with the new lines and rejects lines dnsmasq doesn't accept
                using var req = Req(HttpMethod.Patch, "config", new { config = new { misc = new { dnsmasq_lines = merged } } });
                using var res = await client.SendAsync(req, ct);
                if (!res.IsSuccessStatusCode) throw Fail(steps, "p_lines", await HttpErrorAsync(res, ct));
                steps.Add(new ApplyStep("p_lines", "done", lines is null ? null : $"{lines.Count(l => l.StartsWith("address="))}"));
            }
        }
        finally
        {
            // Pi-hole only allows a few sessions at a time
            if (sid is not null)
                try
                {
                    using var logoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    using var logoutReq = Req(HttpMethod.Delete, "auth");
                    using var _ = await client.SendAsync(logoutReq, logoutCts.Token);
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
        }
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s;

    private static ByteArrayContent JsonBody(object body)
    {
        // Exact "application/json" (no "; charset=utf-8") and explicit Content-Length rather than chunked transfer encoding:
        // AdGuard Home's ensureContentType rejects any parameter on Content-Type with HTTP 415.
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private static async Task<string> HttpErrorAsync(HttpResponseMessage res, CancellationToken ct)
    {
        var body = (await res.Content.ReadAsStringAsync(ct)).Trim();
        return body.Length > 0 ? $"HTTP {(int)res.StatusCode}: {Trim(body)}" : $"HTTP {(int)res.StatusCode}";
    }

    // ------------------------------------------------------------------ AdGuard Home
    private async Task AdguardAsync(DnsCheckSettings s, string[]? rules, List<ApplyStep> steps, CancellationToken ct)
    {
        var root = BaseUrl(s.AdguardUrl, "a_login", steps);
        var client = http.CreateClient(ClientName);
        client.Timeout = TimeSpan.FromSeconds(30);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{s.AdguardUser}:{Reveal(s.AdguardPassword) ?? ""}"));
        HttpRequestMessage Req(HttpMethod m, string path, object? body = null)
        {
            var r = new HttpRequestMessage(m, $"{root}/control/{path}");
            r.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            if (body is not null) r.Content = JsonBody(body);
            return r;
        }
        using (var req = Req(HttpMethod.Get, "status"))
        using (var res = await client.SendAsync(req, ct))
        {
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw Fail(steps, "a_login", "password");
            if (!res.IsSuccessStatusCode) throw Fail(steps, "a_login", await HttpErrorAsync(res, ct));
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            steps.Add(new ApplyStep("a_login", "done", doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null));
        }
        bool enabled;
        int interval;
        string[] current;
        using (var req = Req(HttpMethod.Get, "filtering/status"))
        using (var res = await client.SendAsync(req, ct))
        {
            if (!res.IsSuccessStatusCode) throw Fail(steps, "a_rules", await HttpErrorAsync(res, ct));
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var r = doc.RootElement;
            enabled = r.TryGetProperty("enabled", out var e) && e.GetBoolean();
            interval = r.TryGetProperty("interval", out var i) && i.TryGetInt32(out var n) ? n : 24;
            current = r.TryGetProperty("user_rules", out var u) && u.ValueKind == JsonValueKind.Array ? u.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
        }
        // the rewrites are filtering rules: they only work while filtering is on
        if (rules is not null && !enabled)
        {
            using var req = Req(HttpMethod.Post, "filtering/config", new { enabled = true, interval });
            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) throw Fail(steps, "a_filtering", await HttpErrorAsync(res, ct));
            steps.Add(new ApplyStep("a_filtering", "done"));
        }
        var merged = DnsExports.Merge(current, rules, "!");
        if (merged.SequenceEqual(current)) steps.Add(new ApplyStep("a_rules", "unchanged"));
        else
        {
            using var req = Req(HttpMethod.Post, "filtering/set_rules", new { rules = merged });
            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) throw Fail(steps, "a_rules", await HttpErrorAsync(res, ct));
            steps.Add(new ApplyStep("a_rules", "done", rules is null ? null : $"{rules.Count(l => l.StartsWith("||"))}"));
        }
    }
}

/// <summary>Which DNS server answers at an address: its version text and the web pages of the usual ones.</summary>
public sealed class DnsDetect(IDnsProbe probe, IHttpClientFactory http, GamestashDns own)
{
    public sealed record Result(string? Kind, string? Version, string? TechnitiumUrl, string? PiholeUrl, string? AdguardUrl);

    public static string? KindOfVersion(string? v)
    {
        if (v is null) return null;
        var t = v.ToLowerInvariant();
        if (t.Contains("pi-hole")) return DnsKinds.Pihole;
        if (t.Contains("dnsmasq")) return DnsKinds.Dnsmasq;
        if (t.Contains("unbound")) return DnsKinds.Unbound;
        if (t.Contains("powerdns") || t.Contains("bind") || System.Text.RegularExpressions.Regex.IsMatch(t, @"^9\.\d+")) return DnsKinds.Bind;
        if (t.Contains("technitium")) return DnsKinds.Technitium;
        return null;
    }

    public async Task<Result> RunAsync(IPEndPoint server, CancellationToken ct)
    {
        var host = server.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{server.Address}]" : server.Address.ToString();
        if (own.Now() is { Listening: true, Address: { } ours } && ours == server.Address.ToString())
            return new Result(DnsKinds.Gamestash, null, null, null, null);
        var client = http.CreateClient(DnsApply.ClientName);
        async Task<string?> Page(string url, string marker)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                using var res = await client.GetAsync(url, cts.Token);
                var body = await res.Content.ReadAsStringAsync(cts.Token);
                return body.Contains(marker, StringComparison.OrdinalIgnoreCase) ? url : null;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                if (ct.IsCancellationRequested) throw;
                return null;
            }
        }
        var version = probe.VersionAsync(server, ct);
        var technitium = Page($"http://{host}:5380/", "Technitium");
        var pihole = Page($"http://{host}/admin/", "Pi-hole");
        var adguard3000 = Page($"http://{host}:3000/", "AdGuard");
        var adguard80 = Page($"http://{host}/", "AdGuard");
        await Task.WhenAll(version, technitium, pihole, adguard3000, adguard80);
        var t = technitium.Result is null ? null : $"http://{host}:5380";
        var p = pihole.Result is null ? null : $"http://{host}";
        var a = adguard3000.Result is not null ? $"http://{host}:3000" : adguard80.Result is not null ? $"http://{host}" : null;
        var kind = t is not null ? DnsKinds.Technitium : a is not null ? DnsKinds.Adguard : p is not null ? DnsKinds.Pihole : KindOfVersion(version.Result);
        return new Result(kind, version.Result, t, p, a);
    }
}

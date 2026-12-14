using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Gamestash.Data;
using Gamestash.Epic;
using Gamestash.Platforms;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Tests.Prefill;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests.Epic;

public sealed class EpicPlatformTests : IAsyncLifetime
{
    private FakeCdn _cdn = null!;
    private PrefillApp _app = null!;
    private readonly FakeEpicHttp _epicHttp = new();

    public async Task InitializeAsync()
    {
        _cdn = await FakeCdn.StartAsync();
        _app = new PrefillApp(_cdn.Port, extra: s =>
        {
            s.AddHttpClient(PlatformHttp.Name).ConfigurePrimaryHttpMessageHandler(() => _epicHttp);
        });
        _app.Unleash();
        await _app.Admin();
    }

    public async Task DisposeAsync()
    {
        _app.Dispose();
        await _cdn.DisposeAsync();
    }

    private sealed class FakeEpicHttp : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? Handle { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Handle is not null) return Task.FromResult(Handle(request));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static HttpResponseMessage Json(object payload, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };

    private static byte[] BinaryManifest(string appName, string buildVersion, string chunkGuidHex, long fileSize)
    {
        static void U32(Stream s, uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            s.Write(b);
        }
        static void FString(Stream s, string v)
        {
            if (v.Length == 0) { U32(s, 0); return; }
            U32(s, (uint)(v.Length + 1));
            s.Write(Encoding.ASCII.GetBytes(v));
            s.WriteByte(0);
        }

        var guidParts = Enumerable.Range(0, 4).Select(i => Convert.ToUInt32(chunkGuidHex.Substring(i * 8, 8), 16)).ToArray();
        var body = new MemoryStream();

        var meta = new MemoryStream();
        meta.WriteByte(1);
        U32(meta, 18); // ChunksV4
        meta.WriteByte(1);
        U32(meta, 0);
        FString(meta, appName);
        FString(meta, buildVersion);
        FString(meta, "Game.exe");
        FString(meta, "");
        U32(meta, 0);
        FString(meta, ""); FString(meta, ""); FString(meta, ""); FString(meta, "id");
        U32(body, (uint)(meta.Length + 4));
        meta.WriteTo(body);

        var cdl = new MemoryStream();
        cdl.WriteByte(3);
        U32(cdl, 1);
        foreach (var x in guidParts) U32(cdl, x);
        cdl.Write(BitConverter.GetBytes(0x0123456789ABCDEFUL));
        cdl.Write(new byte[20]);
        cdl.WriteByte(5);
        cdl.Write(BitConverter.GetBytes(1 << 20));
        cdl.Write(BitConverter.GetBytes(fileSize));
        U32(body, (uint)(cdl.Length + 4));
        cdl.WriteTo(body);

        var fml = new MemoryStream();
        fml.WriteByte(0);
        U32(fml, 1);
        FString(fml, "Game.exe");
        FString(fml, "");
        fml.Write(new byte[20]);
        fml.WriteByte(0);
        U32(fml, 0);
        U32(fml, 1);
        U32(fml, 28);
        foreach (var x in guidParts) U32(fml, x);
        U32(fml, 0);
        U32(fml, (uint)fileSize);
        U32(body, (uint)(fml.Length + 4));
        fml.WriteTo(body);

        var raw = body.ToArray();
        var z = new MemoryStream();
        using (var zs = new ZLibStream(z, CompressionLevel.Optimal, leaveOpen: true)) zs.Write(raw);
        var file = new MemoryStream();
        U32(file, 0x44BEC00C);
        U32(file, 41);
        U32(file, (uint)raw.Length);
        U32(file, (uint)z.Length);
        file.Write(new byte[20]);
        file.WriteByte(1);
        U32(file, 18);
        z.WriteTo(file);
        return file.ToArray();
    }

    private static string SdlEmpty() => """{"game_overrides":{"sdl_config":{}}}""";

    [Fact]
    public async Task EpicApi_manifest_urls_preserve_existing_query_and_handle_null_query_params_and_empty_elements()
    {
        var api = _app.Service<EpicApi>();
        var asset = new EpicAsset("App", "1.0", "cid", "ns");

        _epicHttp.Handle = _ => Json(new { elements = Array.Empty<object>() });
        await Assert.ThrowsAsync<InvalidDataException>(() => api.ManifestUrlsAsync("tok", asset, CancellationToken.None));

        _epicHttp.Handle = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
            {"elements":[{"buildVersion":"1.0","manifests":[
              {"uri":"https://cdn1.epic.test/Builds/Org/o-1/1/default/a.manifest?base=1","queryParams":null},
              {"uri":"https://cdn2.epic.test/Builds/Org/o-1/1/default/a.manifest?base=2","queryParams":[{"name":"__token__","value":"exp=9~hmac=x"}]}
            ]}]}
            """, Encoding.UTF8, "application/json")
        };

        var (_, urls) = await api.ManifestUrlsAsync("tok", asset, CancellationToken.None);
        Assert.Equal(2, urls.Count);
        Assert.Equal("base=1", urls[0].Query);
        Assert.Equal("base=2&__token__=exp=9~hmac=x", urls[1].Query);
    }

    [Fact]
    public async Task Plan_attaches_signed_query_to_chunks_deduplicates_base_and_dlc_and_fails_over_hosts()
    {
        var accounts = _app.Service<EpicAccounts>();
        _epicHttp.Handle = req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/oauth/token", StringComparison.Ordinal))
                return Json(new { access_token = "tok1", expires_in = 3600, refresh_token = "rt1", account_id = "acc1", displayName = "Sam" });
            if (path.EndsWith("/assets/Windows", StringComparison.Ordinal))
                return Json(new[]
                {
                    new { appName = "BaseApp", buildVersion = "1.0", catalogItemId = "catBase", @namespace = "ns1" },
                    new { appName = "DlcApp", buildVersion = "1.0", catalogItemId = "catDlc", @namespace = "ns1" },
                });
            if (path.Contains("/bulk/items", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                    {
                      "catBase": {"title":"Base Game","keyImages":[]},
                      "catDlc": {"title":"Cool DLC","keyImages":[],"mainGameItem":{"id":"catBase"}}
                    }
                    """, Encoding.UTF8, "application/json")
                };
            if (path.Contains("/playtime/", StringComparison.Ordinal)) return Json(Array.Empty<object>());
            if (path.Contains("/assets/v2/", StringComparison.Ordinal))
                return Json(new
                {
                    elements = new[]
                    {
                        new
                        {
                            buildVersion = "1.0",
                            manifests = new[]
                            {
                                new { uri = "https://bad.epic.test/Builds/Org/o-x/1/default/build.manifest", queryParams = new[] { new { name = "__token__", value = "sig=badhost" } } },
                                new { uri = "https://good.epic.test/Builds/Org/o-x/1/default/build.manifest", queryParams = new[] { new { name = "__token__", value = "sig=good" } } },
                            }
                        }
                    }
                });
            if (path.EndsWith("version.json", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SdlEmpty(), Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        await accounts.LinkAsync(1, "0123456789abcdef0123456789abcdef", CancellationToken.None);
        var epic = _app.Service<EpicPlatform>();
        var titles = await epic.TitlesAsync(CancellationToken.None);
        var baseTitle = Assert.Single(titles);
        Assert.Equal("BaseApp", baseTitle.Id);

        var sharedChunkGuid = "11111111222222223333333344444444";
        var manifestBytes = BinaryManifest("BaseApp", "1.0", sharedChunkGuid, 4096);
        _cdn.CustomHandler = async ctx =>
        {
            if (ctx.Request.Host.Host.Equals("bad.epic.test", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 500;
                return true;
            }
            if (ctx.Request.Path == "/Builds/Org/o-x/1/default/build.manifest" && ctx.Request.Query["__token__"] == "sig=good")
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength = manifestBytes.Length;
                await ctx.Response.Body.WriteAsync(manifestBytes);
                return true;
            }
            return false;
        };

        var plan = await epic.PlanAsync(baseTitle, null, CancellationToken.None);
        Assert.Equal(["/Builds/Org/o-x/1/default"], plan.Groups);
        // Manifest + 1 deduplicated chunk (shared across BaseApp & DlcApp), both with signed query attached
        Assert.Equal(2, plan.Items.Count);
        Assert.All(plan.Items, i =>
        {
            Assert.Equal("good.epic.test", i.Host);
            Assert.Contains("?__token__=sig=good", i.Path, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Url_signer_and_host_pool_resign_expired_tokens_and_download_chunks()
    {
        var accounts = _app.Service<EpicAccounts>();
        var signCalls = 0;
        _epicHttp.Handle = req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/oauth/token", StringComparison.Ordinal))
                return Json(new { access_token = "tok1", expires_in = 3600, refresh_token = "rt1", account_id = "acc2", displayName = "Sam" });
            if (path.EndsWith("/assets/Windows", StringComparison.Ordinal))
                return Json(new[] { new { appName = "TokenGame", buildVersion = "1.0", catalogItemId = "cat1", @namespace = "ns1" } });
            if (path.Contains("/bulk/items", StringComparison.Ordinal))
                return Json(new Dictionary<string, object> { ["cat1"] = new { title = "Token Game", keyImages = Array.Empty<object>() } });
            if (path.Contains("/playtime/", StringComparison.Ordinal)) return Json(Array.Empty<object>());
            if (path.Contains("/assets/v2/", StringComparison.Ordinal))
            {
                signCalls++;
                var sig = signCalls <= 1 ? "expired" : "valid";
                return Json(new
                {
                    elements = new[]
                    {
                        new
                        {
                            buildVersion = "1.0",
                            manifests = new[]
                            {
                                new { uri = "https://cdn1.epic.test/Builds/Org/o-tok/1/default/m.manifest", queryParams = new[] { new { name = "__token__", value = sig } } },
                                new { uri = "https://cdn2.epic.test/Builds/Org/o-tok/1/default/m.manifest", queryParams = new[] { new { name = "__token__", value = sig } } },
                            }
                        }
                    }
                });
            }
            if (path.EndsWith("version.json", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SdlEmpty(), Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        await accounts.LinkAsync(1, "abcdef0123456789abcdef0123456789", CancellationToken.None);
        var epic = _app.Service<EpicPlatform>();
        var titles = await epic.TitlesAsync(CancellationToken.None);

        var chunkGuid = "AAAAAAAABBBBBBBBCCCCCCCCDDDDDDDD";
        var manifestBytes = BinaryManifest("TokenGame", "1.0", chunkGuid, 2048);
        var chunkData = FakeCdn.Content(0, 2048);

        _cdn.CustomHandler = async ctx =>
        {
            var p = ctx.Request.Path.Value!;
            if (p.EndsWith("m.manifest", StringComparison.Ordinal))
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength = manifestBytes.Length;
                await ctx.Response.Body.WriteAsync(manifestBytes);
                return true;
            }
            if (p.EndsWith(".chunk", StringComparison.Ordinal))
            {
                if (ctx.Request.Query["__token__"] != "valid")
                {
                    ctx.Response.StatusCode = 403;
                    return true;
                }
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength = chunkData.Length;
                await ctx.Response.Body.WriteAsync(chunkData);
                return true;
            }
            return false;
        };

        var plan = await epic.PlanAsync(titles.Single(), null, CancellationToken.None);
        // Enqueue via PrefillEngine: the planned chunk carries ?__token__=expired -> 403 -> PrefillEngine re-signs via EpicPlatform (IUrlSigner) -> ?__token__=valid -> 200!
        var jobId = await _app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("epicgames", "epicgames", "TokenGame", "Token Game", PrefillReason.Install, 0, null, epic.Headers, plan.Items),
            CancellationToken.None);
        var job = await _app.WaitFor(jobId, j => !JobStates.Open(j.State), 30);

        Assert.Equal(JobStates.Done, job.State);
        Assert.Equal(0, job.ItemsFailed);
        Assert.True(signCalls >= 2);
    }

    [Fact]
    public async Task Titles_isolates_failing_account_and_retries_once_on_401()
    {
        var accounts = _app.Service<EpicAccounts>();
        var linkStep = 0;
        var assetsAttemptsForAcc1 = 0;

        _epicHttp.Handle = req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                var body = req.Content!.ReadAsStringAsync().Result;
                if (body.Contains("grant_type=authorization_code", StringComparison.Ordinal))
                {
                    linkStep++;
                    return Json(new
                    {
                        access_token = linkStep == 1 ? "acc1_stale" : "acc2_tok",
                        expires_in = 3600,
                        refresh_token = linkStep == 1 ? "rt_1" : "rt_2",
                        account_id = $"acc_{linkStep}",
                        displayName = $"User{linkStep}"
                    });
                }
                // refresh_token
                return Json(new { access_token = "acc1_fresh", expires_in = 3600, refresh_token = "rt_1b", account_id = "acc_1", displayName = "User1" });
            }
            if (path.EndsWith("/assets/Windows", StringComparison.Ordinal))
            {
                var auth = req.Headers.Authorization?.Parameter;
                if (auth == "acc1_stale")
                {
                    assetsAttemptsForAcc1++;
                    return Json(new { errorCode = "invalid_token" }, HttpStatusCode.Unauthorized);
                }
                if (auth == "acc1_fresh")
                {
                    assetsAttemptsForAcc1++;
                    return Json(new[] { new { appName = "GameFromAcc1", buildVersion = "1.0", catalogItemId = "cat1", @namespace = "ns1" } });
                }
                // Account 2 fails with 500
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
            if (path.Contains("/bulk/items", StringComparison.Ordinal))
                return Json(new Dictionary<string, object> { ["cat1"] = new { title = "Working Game", keyImages = Array.Empty<object>() } });
            if (path.Contains("/playtime/", StringComparison.Ordinal)) return Json(Array.Empty<object>());
            if (path.EndsWith("version.json", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SdlEmpty(), Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        await accounts.LinkAsync(1, "11111111111111111111111111111111", CancellationToken.None);
        await accounts.LinkAsync(1, "22222222222222222222222222222222", CancellationToken.None);

        var epic = _app.Service<EpicPlatform>();
        var titles = await epic.TitlesAsync(CancellationToken.None);

        var game = Assert.Single(titles);
        Assert.Equal("GameFromAcc1", game.Id);
        Assert.Equal(2, assetsAttemptsForAcc1);
    }

    [Fact]
    public async Task Epic_404_failover_marks_host_bad_and_signs_for_next_mirror()
    {
        var accounts = _app.Service<EpicAccounts>();
        _epicHttp.Handle = req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/oauth/token", StringComparison.Ordinal))
                return Json(new { access_token = "tok1", expires_in = 3600, refresh_token = "rt1", account_id = "acc404", displayName = "Sam" });
            if (path.EndsWith("/assets/Windows", StringComparison.Ordinal))
                return Json(new[] { new { appName = "Game404", buildVersion = "1.0", catalogItemId = "cat404", @namespace = "ns1" } });
            if (path.Contains("/bulk/items", StringComparison.Ordinal))
                return Json(new Dictionary<string, object> { ["cat404"] = new { title = "Game 404", keyImages = Array.Empty<object>() } });
            if (path.Contains("/playtime/", StringComparison.Ordinal)) return Json(Array.Empty<object>());
            if (path.Contains("/assets/v2/", StringComparison.Ordinal))
                return Json(new
                {
                    elements = new[]
                    {
                        new
                        {
                            buildVersion = "1.0",
                            manifests = new[]
                            {
                                new { uri = "https://cdn1-404.epic.test/Builds/Org/o-404/1/default/m.manifest", queryParams = new[] { new { name = "__token__", value = "sig_cdn1" } } },
                                new { uri = "https://cdn2-ok.epic.test/Builds/Org/o-404/1/default/m.manifest", queryParams = new[] { new { name = "__token__", value = "sig_cdn2" } } },
                            }
                        }
                    }
                });
            if (path.EndsWith("version.json", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SdlEmpty(), Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        await accounts.LinkAsync(1, "abcdef0123456789abcdef0123456789", CancellationToken.None);
        var epic = _app.Service<EpicPlatform>();
        var titles = await epic.TitlesAsync(CancellationToken.None);

        var chunkGuid = "11112222333344445555666677778888";
        var manifestBytes = BinaryManifest("Game404", "1.0", chunkGuid, 2048);
        var chunkData = FakeCdn.Content(0, 2048);
        var cdn2Tokens = new System.Collections.Concurrent.ConcurrentQueue<string>();

        _cdn.CustomHandler = async ctx =>
        {
            var host = ctx.Request.Host.Host;
            var p = ctx.Request.Path.Value!;
            if (p.EndsWith("m.manifest", StringComparison.Ordinal))
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength = manifestBytes.Length;
                await ctx.Response.Body.WriteAsync(manifestBytes);
                return true;
            }
            if (p.EndsWith(".chunk", StringComparison.Ordinal))
            {
                if (string.Equals(host, "cdn1-404.epic.test", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = 404;
                    return true;
                }
                if (string.Equals(host, "cdn2-ok.epic.test", StringComparison.OrdinalIgnoreCase))
                {
                    var tok = ctx.Request.Query["__token__"].ToString();
                    cdn2Tokens.Enqueue(tok);
                    if (tok != "sig_cdn2")
                    {
                        ctx.Response.StatusCode = 400;
                        return true;
                    }
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength = chunkData.Length;
                    await ctx.Response.Body.WriteAsync(chunkData);
                    return true;
                }
            }
            return false;
        };

        var plan = await epic.PlanAsync(titles.Single(), null, CancellationToken.None);
        var jobId = await _app.Service<IPrefillQueue>().EnqueueAsync(
            new PrefillJob("epicgames", "epicgames", "Game404", "Game 404", PrefillReason.Install, 0, null, epic.Headers, plan.Items),
            CancellationToken.None);
        var job = await _app.WaitFor(jobId, j => !JobStates.Open(j.State), 30);

        Assert.Equal(JobStates.Done, job.State);
        Assert.Equal(0, job.ItemsFailed);
        Assert.NotEmpty(cdn2Tokens);
        Assert.All(cdn2Tokens, t => Assert.Equal("sig_cdn2", t));
        // ReportHostFailure(404) must have marked cdn1 bad so PickHost selects cdn2
        Assert.Equal("cdn2-ok.epic.test", epic.PickHost("Game404", "cdn1-404.epic.test", new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
    }
}

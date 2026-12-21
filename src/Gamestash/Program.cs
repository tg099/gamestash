using System.Net.Sockets;
using System.Text.Json;
using Gamestash;
using Gamestash.Auth;
using Gamestash.Data;
using Gamestash.Epic;
using Gamestash.Blizzard;
using Gamestash.Extras;
using Gamestash.Games;
using Gamestash.Health;
using Gamestash.Import;
using Gamestash.Manage;
using Gamestash.Metrics;
using Gamestash.Notify;
using Gamestash.Platforms;
using Gamestash.Prefill;
using Gamestash.Riot;
using Gamestash.Proxy;
using Gamestash.Steam;
using Gamestash.Ubisoft;
using Gamestash.Updates;
using Gamestash.Users;
using Gamestash.Web;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Data.Sqlite;

var builder = WebApplication.CreateBuilder(args);
var startup = GamestashConfig.From(builder.Configuration);

// Docker HEALTHCHECK: the runtime image has no curl, so the app checks itself ("Gamestash healthcheck")
if (args is ["healthcheck"])
{
    using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
    try
    {
        var res = await probe.GetAsync($"http://127.0.0.1:{startup.WebPort}/api/health");
        Environment.Exit(res.IsSuccessStatusCode ? 0 : 1);
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
    {
        Environment.Exit(1);
    }
}

if (args is ["repair-db", ..])
{
    Environment.ExitCode = DatabaseRepair.Run(args, startup.DataDir, Console.Out, Console.Error);
    return;
}

// account rescue from the shell, next to the running server: "docker exec gamestash dotnet Gamestash.dll reset-password <name>"
if (UserCli.Handles(args)) Environment.Exit(UserCli.Run(args, startup, Console.Out, Console.Error));

builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.ListenAnyIP(startup.WebPort);
    // the cache: what the LanCache DNS points at (port 80); 0 switches it off
    if (startup.CachePort > 0) k.ListenAnyIP(startup.CachePort);
});

builder.Services.AddSingleton(sp => GamestashConfig.From(sp.GetRequiredService<IConfiguration>()));
// a background task that fails (the update check, the DNS sync …) is logged; it never takes the cache
// down with it. .NET's default would stop the whole app.
builder.Services.Configure<HostOptions>(o => o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<Changes>();
builder.Services.AddSingleton<Settings>();
builder.Services.AddSingleton<UserStore>();
builder.Services.AddSingleton<Sessions>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<SetupCode>();
builder.Services.AddSingleton<UpdateChecker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdateChecker>());
builder.Services.AddHttpClient(nameof(UpdateChecker), (sp, c) =>
{
    c.Timeout = TimeSpan.FromSeconds(15);
    c.DefaultRequestHeaders.UserAgent.ParseAdd($"Gamestash/{sp.GetRequiredService<GamestashConfig>().Version}");
    c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
});

// ---------------------------------------------------------------- the cache
builder.Services.AddSingleton<IUpstreamResolver, DnsUpstreamResolver>();
builder.Services.AddSingleton<CacheDomains>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CacheDomains>());
builder.Services.AddSingleton<CacheStore>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CacheStore>());
builder.Services.AddSingleton<Traffic>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Traffic>());
builder.Services.AddSingleton<UnknownHosts>();
builder.Services.AddSingleton<SliceFetcher>();
builder.Services.AddSingleton<Passthrough>();
builder.Services.AddSingleton<PcCheck>();
builder.Services.AddSingleton<CacheProxy>();
builder.Services.AddSingleton<CacheFiles>();
builder.Services.AddHostedService<SniProxy>();
builder.Services.AddHttpClient(SliceFetcher.ClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(sp => UpstreamHandler(sp, followRedirects: true))
    .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
// the platforms' own APIs (sign-in, libraries, versions): through the upstream DNS like the downloads
builder.Services.AddHttpClient(PlatformHttp.Name, c => c.Timeout = TimeSpan.FromSeconds(60))
    .ConfigurePrimaryHttpMessageHandler(sp => UpstreamHandler(sp, followRedirects: true));
builder.Services.AddHttpClient(Passthrough.ClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(sp => UpstreamHandler(sp, followRedirects: false))
    .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

// ---------------------------------------------------------------- features (each in its own folder)
builder.Services.AddImport();
builder.Services.AddSteam();
builder.Services.AddPrefill();
builder.Services.AddManage();
builder.Services.AddExtras();
builder.Services.AddPlatforms();
builder.Services.AddEpic();
builder.Services.AddBlizzard();
builder.Services.AddRiot();
builder.Services.AddUbisoft();
builder.Services.AddHealth();
builder.Services.AddPrometheus();
// contracts between features: do-nothing defaults unless a feature registered the real one
builder.Services.TryAddSingleton<IGameCatalog, GameCatalog>();
builder.Services.TryAddSingleton<IPrefillQueue, NoPrefillQueue>();
builder.Services.TryAddSingleton<IGameModeSignals, NoGameModeSignals>();
builder.Services.TryAddSingleton<IPlayLog, NoPlayLog>();
builder.Services.TryAddSingleton<INotifier, NoNotifier>();
builder.Services.TryAddSingleton<ICacheGuard, NoCacheGuard>();

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    o.SerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower;
});

// behind a reverse proxy in the home network: trust its X-Forwarded-* (HTTPS → secure cookies)
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
    foreach (var net in new[] { "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "::1/128", "fc00::/7" })
        o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(net));
});

var app = builder.Build();
var config = app.Services.GetRequiredService<GamestashConfig>();
// a folder Gamestash can't write to: one clear line instead of a stack trace from SQLite or the cache
if (!HealthFeature.FoldersUsable(config, app.Logger))
{
    Environment.ExitCode = 1;
    return;
}
var database = app.Services.GetRequiredService<Db>();
FileStream lease;
try
{
    lease = DatabaseRepair.LockDirectory(config.DataDir);
}
catch (Exception e) when (DatabaseRepair.IsFailure(e))
{
    app.Logger.LogCritical(e, "Cannot lock the data folder. Check permissions and stop any other Gamestash or repair-db process.");
    Environment.ExitCode = 1;
    return;
}
using var databaseLease = lease;
try
{
    DatabaseRepair.BeforeStartup(database.Path, Console.Out);
    database.Migrate();
}
catch (Exception e) when (DatabaseRepair.IsFailure(e))
{
    app.Logger.LogCritical(e, "Database startup failed. Stop Gamestash and back up the data folder. Check free space and permissions before retrying with repair-db. See https://github.com/tg099/gamestash#database-repair");
    Environment.ExitCode = 1;
    return;
}

// requests on the cache port never touch the web UI's pipeline; disable Kestrel's slow-client and 30 MB body limits here
// so paused/throttled game launchers and large passthrough uploads aren't cut off (the web UI port keeps Kestrel's defaults)
app.MapWhen(ctx => config.CachePort > 0 && ctx.Connection.LocalPort == config.CachePort, cache =>
    cache.Run(ctx =>
    {
        if (ctx.Features.Get<IHttpMinResponseDataRateFeature>() is { } minRes) minRes.MinDataRate = null;
        if (ctx.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } minReq) minReq.MinDataRate = null;
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } maxBody && !maxBody.IsReadOnly) maxBody.MaxRequestBodySize = null;
        return ctx.RequestServices.GetRequiredService<CacheProxy>().HandleAsync(ctx);
    }));

app.UseForwardedHeaders();

// expected failures become {"error": code}; everything else is logged and answered as a plain 500
app.Use(async (ctx, next) =>
{
    try
    {
        await next();
    }
    catch (SqliteException e) when (Db.IsCorruption(e) && !ctx.Response.HasStarted)
    {
        database.ReportCorruption(e, app.Logger);
        ctx.Response.Clear();
        await ApiException.Result(StatusCodes.Status503ServiceUnavailable, "database_corrupt").ExecuteAsync(ctx);
    }
    catch (ApiException e) when (!ctx.Response.HasStarted)
    {
        ctx.Response.Clear();
        await ApiException.Result(e.Status, e.Code).ExecuteAsync(ctx);
    }
    catch (BadHttpRequestException) when (!ctx.Response.HasStarted)
    {
        ctx.Response.Clear();
        await ApiException.Result(StatusCodes.Status400BadRequest, "input_invalid").ExecuteAsync(ctx);
    }
});

app.UseAccounts();

app.MapHealth();
app.MapPrometheus();
app.MapAuth();
app.MapAdminUsers();
UpdateChecker.Map(app);
app.MapProxyApi();
UnknownHosts.Map(app);
app.MapImport();
app.MapSteam();
app.MapPrefill();
app.MapManage();
app.MapExtras();
app.MapPlatforms();
app.MapEpic();
app.MapUbisoft();
app.MapBlizzard();
app.MapFallback("/api/{**path}", () => ApiException.Result(StatusCodes.Status404NotFound, "not_found"));

// the web UI: a static SvelteKit build; unknown paths get index.html so deep links work
if (Directory.Exists(config.WebDir))
{
    var files = new PhysicalFileProvider(config.WebDir);
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = files,
        OnPrepareResponse = f =>
        {
            // hashed bundles never change; everything else is checked on every load
            f.Context.Response.Headers.CacheControl = f.Context.Request.Path.StartsWithSegments("/_app/immutable")
                ? "public, max-age=31536000, immutable"
                : "no-cache";
        },
    });
    app.MapFallbackToFile("index.html", new StaticFileOptions
    {
        FileProvider = files,
        OnPrepareResponse = f => f.Context.Response.Headers.CacheControl = "no-cache",
    });
}

try
{
    HealthFeature.LogSummary(app.Services, app.Logger);
    app.Lifetime.ApplicationStopped.Register(() =>
    {
        if (app.Lifetime.ApplicationStarted.IsCancellationRequested)
            DatabaseRepair.MarkClean(database, app.Logger);
    });
    app.Run();
}
catch (SqliteException e) when (Db.IsCorruption(e))
{
    database.ReportCorruption(e, app.Logger);
    Environment.ExitCode = 1;
}

// Connections to the real servers: resolved through the upstream DNS (never the LanCache DNS), many
// parallel connections per CDN host, no decompression (bytes are cached as the server sent them).
static SocketsHttpHandler UpstreamHandler(IServiceProvider sp, bool followRedirects)
{
    var resolver = sp.GetRequiredService<IUpstreamResolver>();
    return new SocketsHttpHandler
    {
        AllowAutoRedirect = followRedirects,
        MaxAutomaticRedirections = 5,
        AutomaticDecompression = System.Net.DecompressionMethods.None,
        UseCookies = false,
        UseProxy = false,
        MaxConnectionsPerServer = 64,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = async (context, ct) =>
        {
            var targets = await resolver.ResolveAllAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, ct);
            var perTarget = targets.Count > 1
                ? TimeSpan.FromMilliseconds(Math.Max(2000, 10_000 / targets.Count))
                : TimeSpan.FromSeconds(10);
            Exception? last = null;
            foreach (var target in targets)
            {
                var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                SniProxy.ConfigureKeepAlive(socket);
                try
                {
                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attemptCts.CancelAfter(perTarget);
                    await socket.ConnectAsync(target, attemptCts.Token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (Exception e) when (e is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
                {
                    socket.Dispose();
                    last = e;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            throw last ?? new UpstreamException($"Could not connect to {context.DnsEndPoint.Host}");
        },
    };
}

public partial class Program;

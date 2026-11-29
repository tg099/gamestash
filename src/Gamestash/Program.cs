using System.Net;
using System.Text.Json;
using Gamestash;
using Gamestash.Auth;
using Gamestash.Data;
using Gamestash.Updates;
using Gamestash.Users;
using Gamestash.Web;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.FileProviders;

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

builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.ListenAnyIP(startup.WebPort);
});

builder.Services.AddSingleton(sp => GamestashConfig.From(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<Settings>();
builder.Services.AddSingleton<UserStore>();
builder.Services.AddSingleton<Sessions>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<UpdateChecker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdateChecker>());
builder.Services.AddHttpClient(nameof(UpdateChecker), (sp, c) =>
{
    c.Timeout = TimeSpan.FromSeconds(15);
    c.DefaultRequestHeaders.UserAgent.ParseAdd($"Gamestash/{sp.GetRequiredService<GamestashConfig>().Version}");
    c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
});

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
app.Services.GetRequiredService<Db>().Migrate();

app.UseForwardedHeaders();

// expected failures become {"error": code}; everything else is logged and answered as a plain 500
app.Use(async (ctx, next) =>
{
    try
    {
        await next();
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

app.MapGet("/api/health", (GamestashConfig c) => new { Status = "ok", c.Version, c.Source });
app.MapAuth();
app.MapAdminUsers();
UpdateChecker.Map(app);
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

app.Logger.LogInformation("Gamestash {Version} · web UI on port {Port} · data in {DataDir}", config.Version, config.WebPort, config.DataDir);
app.Run();

public partial class Program;

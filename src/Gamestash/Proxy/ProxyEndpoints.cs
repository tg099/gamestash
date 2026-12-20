using System.Text.Json;
using Gamestash.Auth;
using Gamestash.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Gamestash.Proxy;

/// <summary>What the web UI shows about the cache: totals, platforms, and the live view.</summary>
public static class ProxyEndpoints
{
    private static readonly TimeSpan SessionCheckInterval = TimeSpan.FromSeconds(30);

    public sealed record Bytes(long Hit, long Miss);

    public static void MapProxyApi(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/cache").RequireAccount();

        g.MapGet("/summary", (CacheStore store, Traffic traffic, GamestashConfig config, Db db, ILogger<CacheStore> log) =>
        {
            var (diskTotal, diskFree) = store.Disk();
            var today = traffic.Totals(traffic.Day(0));
            var week = traffic.Totals(traffic.Day(6));
            var all = traffic.Totals();
            var line = traffic.LineBytesPerSecond;
            IReadOnlyList<(string Service, long Bytes, long Objects)> services;
            try
            {
                services = store.PerService();
            }
            catch (SqliteException e) when (Db.IsCorruption(e))
            {
                // Keep disk usage and traffic visible even if the platform index is unreadable.
                db.ReportCorruption(e, log);
                services = [];
            }
            return new
            {
                CacheDir = config.CacheDir,
                UsedBytes = store.UsedBytes,
                LimitBytes = store.LimitBytes,
                DiskTotal = diskTotal,
                DiskFree = diskFree,
                DatabaseCorrupt = db.Corrupt,
                Services = services.Select(s => new { s.Service, s.Bytes, s.Objects }),
                Today = new Bytes(today.Hit, today.Miss),
                Week = new Bytes(week.Hit, week.Miss),
                All = new Bytes(all.Hit, all.Miss),
                LineSpeed = line,
                // what the bytes from the cache would have cost over the internet line
                SavedSeconds = line > 0 ? new { Today = today.Hit / line, Week = week.Hit / line, All = all.Hit / line } : null,
                TrafficSeen = all.Hit + all.Miss > 0 || traffic.Current.Sessions.Count > 0,
                CachePort = config.CachePort,
                HttpsPort = config.HttpsPort,
            };
        });

        // live view: one snapshot per second as server-sent events, and an event "changes" whenever games,
        // storage or the download queue changed (pages reload what they show)
        g.MapGet("/live", async (HttpContext ctx, Traffic traffic, Web.Changes changes, Sessions sessions, TimeProvider time, IHostApplicationLifetime lifetime, IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json) =>
        {
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, lifetime.ApplicationStopping);
            var ct = linked.Token;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            var token = ctx.SessionToken();
            var lastChecked = time.GetUtcNow();
            Web.Revisions? sent = null;
            try
            {
                do
                {
                    if (token is { Length: > 0 } && time.GetUtcNow() - lastChecked >= SessionCheckInterval)
                    {
                        lastChecked = time.GetUtcNow();
                        var user = sessions.Resolve(token);
                        if (user is null || user.MustChangePassword) break;
                    }
                    var now = changes.Current;
                    if (now != sent)
                    {
                        await ctx.Response.WriteAsync($"event: changes\ndata: {JsonSerializer.Serialize(now, json.Value.SerializerOptions)}\n\n", ct);
                        sent = now;
                    }
                    await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(traffic.Current, json.Value.SerializerOptions)}\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                } while (await timer.WaitForNextTickAsync(ct));
            }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
                // the page was closed or the server is stopping
            }
        });
    }
}

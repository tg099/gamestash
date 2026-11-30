using Gamestash.Auth;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Web;
using Microsoft.AspNetCore.Mvc;

namespace Gamestash.Manage;

/// <summary>
/// /api/manage: what is stored and what to do with it. Admins only, except the device names (shown to
/// everyone in the live view).
///
/// Reusable from other features' screens (e.g. a game sheet):
///   GET    /api/manage/preview?service=steam&amp;game=730          what deleting would free, and the time to load it again
///   GET    /api/manage/preview?service=steam&amp;group=731&amp;group=732
///   DELETE /api/manage/storage?service=steam&amp;game=730           starts the delete, answers 202 with the job
///   GET    /api/manage/jobs/{id}                                progress of that job
/// Without game and group, preview and delete mean the whole platform.
/// </summary>
public static class ManageEndpoints
{
    public sealed record LimitRequest(long LimitBytes);
    public sealed record SpeedRequest(string? Service, string[]? Groups);
    public sealed record IntegrityRequest(bool Clean);
    public sealed record NameRequest(string? Name);

    private const long MinLimit = 1_000_000_000;

    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/manage").RequireAccount(admin: true);

        // ------------------------------------------------------------ browsing
        g.MapGet("/storage", (StorageIndex index, CacheStore store, Traffic traffic) =>
        {
            var platforms = index.Groups()
                .GroupBy(x => x.Service)
                .Select(s => new
                {
                    Service = s.Key,
                    Bytes = s.Sum(x => x.Bytes),
                    Files = s.Sum(x => x.Files),
                    Groups = s.Count(),
                    LastUsed = s.Max(x => x.LastUsed),
                    FirstStored = s.Min(x => x.FirstStored),
                })
                .OrderByDescending(s => s.Bytes)
                .ToList();
            // speed check results of groups that are still there
            var speeds = index.Speeds();
            var measured = index.Groups().Select(x => speeds.GetValueOrDefault((x.Service, x.Group))).OfType<SpeedResult>().ToList();
            var speed = new
            {
                Measured = measured.Count,
                Slow = measured.Count(x => !x.MaybeCached && x.BytesPerSecond < SpeedCheck.LanBytesPerSecond),
                Slowest = measured.Count > 0 ? measured.Min(x => x.BytesPerSecond) : (double?)null,
                LastAt = measured.Count > 0 ? measured.Max(x => x.MeasuredAt) : (long?)null,
            };
            return new { Platforms = platforms, UsedBytes = store.UsedBytes, LimitBytes = store.LimitBytes, LineSpeed = traffic.LineBytesPerSecond, LanSpeed = SpeedCheck.LanBytesPerSecond, Speed = speed };
        });

        g.MapGet("/storage/{service}", (string service, StorageIndex index, Traffic traffic) =>
            new { Service = service, Items = index.Items(service), LineSpeed = traffic.LineBytesPerSecond, LanSpeed = SpeedCheck.LanBytesPerSecond });

        // ------------------------------------------------------------ deleting
        g.MapGet("/preview", (string? service, [FromQuery] string[]? group, string? game, StorageIndex index) =>
        {
            var s = Service(service);
            return index.Preview(s, index.Resolve(s, group, game));
        });

        g.MapDelete("/storage", (HttpContext ctx, string? service, [FromQuery] string[]? group, string? game, StorageIndex index, StorageJobs jobs, IPrefillQueue queue, IServiceProvider services) =>
        {
            var s = Service(service);
            var groups = index.Resolve(s, group, game);
            // index rows without bytes (every slice lost) count too: they are worth deleting
            if (index.CountObjects(s, groups) == 0) throw ApiException.BadRequest("manage_nothing_selected");
            // a download still on its way would bring the game right back: a game's (or the platform's) jobs stop
            if (!string.IsNullOrEmpty(game)) queue.Cancel(s, game);
            else if (group is not { Length: > 0 }) queue.Cancel(s, null);
            // so would what PCs sent that is still waiting to be packed
            if (s == "steam" && services.GetService<Steam.ReverseImport>() is { } reverse)
            {
                if (!string.IsNullOrEmpty(game)) { if (uint.TryParse(game, out var app)) reverse.Drop(app); }
                else if (group is not { Length: > 0 }) reverse.Drop(null);
            }
            var job = jobs.Delete(s, groups, string.IsNullOrEmpty(game) ? null : game, ctx.Account()!.Id);
            return Results.Json(job.View(), statusCode: StatusCodes.Status202Accepted);
        });

        // the whole cache: every platform, and every download still queued
        g.MapGet("/preview/all", (CacheStore store, Traffic traffic) =>
        {
            var line = traffic.LineBytesPerSecond;
            var used = store.UsedBytes;
            return new { Bytes = used, RedownloadSeconds = line > 0 ? used / line : (double?)null, LineSpeed = line };
        });
        g.MapDelete("/storage/all", (HttpContext ctx, StorageJobs jobs, IPrefillQueue queue, IServiceProvider services) =>
        {
            queue.Cancel(null, null);
            // a LanCache import still adding rows would refill the index while it is being emptied
            services.GetService<Import.LanCacheImporter>()?.Cancel();
            // and what PCs sent that is still waiting to be packed
            services.GetService<Steam.ReverseImport>()?.Drop(null);
            var job = jobs.Delete(null, null, null, ctx.Account()!.Id);
            return Results.Json(job.View(), statusCode: StatusCodes.Status202Accepted);
        });

        // ------------------------------------------------------------ jobs and checks
        g.MapGet("/jobs", (StorageJobs jobs) => jobs.List().Select(j => j.View()));
        g.MapGet("/jobs/{id:long}", (long id, StorageJobs jobs) => jobs.Get(id)?.View() ?? throw ApiException.NotFound());
        g.MapDelete("/jobs/{id:long}", (long id, StorageJobs jobs) => jobs.CancelJob(id) ? Results.NoContent() : throw ApiException.NotFound());

        g.MapPost("/speed-check", (SpeedRequest req, StorageJobs jobs) =>
            Results.Json(jobs.Speed(string.IsNullOrEmpty(req.Service) ? null : req.Service, req.Groups is { Length: > 0 } x ? x : null).View(), statusCode: StatusCodes.Status202Accepted));

        g.MapPost("/integrity-check", (IntegrityRequest req, StorageJobs jobs) =>
            Results.Json(jobs.Integrity(req.Clean).View(), statusCode: StatusCodes.Status202Accepted));

        g.MapGet("/integrity", (IntegrityCheck check) => Results.Json(check.Last));

        g.MapGet("/suggestions", (StorageIndex index, IntegrityCheck check, Traffic traffic, TimeProvider time) =>
            new { Suggestions = Suggestions.For(index, check.Last, time.GetUtcNow().ToUnixTimeSeconds()), LineSpeed = traffic.LineBytesPerSecond });

        // ------------------------------------------------------------ tidying up old versions
        g.MapGet("/tidy", (Tidy tidy) => TidyView(tidy));
        g.MapPut("/tidy", (TidySettings req, Tidy tidy) =>
        {
            tidy.Set(req);
            return TidyView(tidy);
        });
        g.MapPost("/tidy", (HttpContext ctx, Tidy tidy) =>
            Results.Json(tidy.Start(ctx.Account()!.Id).View(), statusCode: StatusCodes.Status202Accepted));

        // ------------------------------------------------------------ settings and history
        g.MapGet("/settings", (CacheStore store, GamestashConfig config, RemovalLog removals, Tidy tidy) => Settings(store, config, removals, tidy));

        g.MapPut("/settings", (LimitRequest req, CacheStore store, GamestashConfig config, RemovalLog removals, Tidy tidy) =>
        {
            if (req.LimitBytes < 0 || (req.LimitBytes > 0 && req.LimitBytes < MinLimit)) throw ApiException.BadRequest("manage_limit_invalid");
            store.LimitOverride = req.LimitBytes;
            return Settings(store, config, removals, tidy);
        });

        g.MapGet("/removals", (int? limit, RemovalLog removals) => removals.Recent(Math.Clamp(limit ?? 50, 1, 500)));

        // ------------------------------------------------------------ devices
        g.MapGet("/devices", (DeviceBook devices) => devices.List());
        g.MapPut("/devices/{ip}", (string ip, NameRequest req, DeviceBook devices) =>
        {
            if (req.Name is { Length: > 60 }) throw ApiException.BadRequest("manage_name_invalid");
            return devices.Rename(ip, req.Name) ? Results.NoContent() : throw ApiException.NotFound();
        });
        g.MapDelete("/devices/{ip}", (string ip, DeviceBook devices) =>
        {
            devices.Forget(ip);
            return Results.NoContent();
        });

        // names for the live view: every signed-in user sees downloads, so everyone gets the names
        app.MapGet("/api/manage/device-names", (DeviceBook devices) => devices.Names()).RequireAccount();
    }

    private static string Service(string? service) =>
        string.IsNullOrWhiteSpace(service) ? throw ApiException.BadRequest("manage_service_missing") : service;

    private static object TidyView(Tidy tidy) => new { tidy.Current.Auto, tidy.Last, Tidy.GraceDays };

    private static object Settings(CacheStore store, GamestashConfig config, RemovalLog removals, Tidy tidy)
    {
        var (total, free) = store.Disk();
        return new
        {
            CacheDir = config.CacheDir,
            DiskTotal = total,
            DiskFree = free,
            UsedBytes = store.UsedBytes,
            LimitBytes = store.LimitBytes,
            LimitOverride = store.LimitOverride,
            EnvLimit = config.CacheMaxBytes,
            // what the disk alone would allow (5 % kept free)
            DiskLimit = Math.Max(0, store.UsedBytes + free - total / 20),
            Removals = removals.Recent(20),
            Tidy = TidyView(tidy),
        };
    }
}

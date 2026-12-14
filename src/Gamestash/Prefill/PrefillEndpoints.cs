using Gamestash.Auth;
using Gamestash.Proxy;
using Gamestash.Users;
using Gamestash.Web;

namespace Gamestash.Prefill;

/// <summary>The queue, its settings, game mode and the keys Home Assistant uses.</summary>
public static class PrefillEndpoints
{
    private const int MaxManualUrls = 5000;

    public sealed record ManualRequest(string? Title, string? Urls);
    public sealed record GameModeRequest(bool Active, string? Reason, int? Minutes, bool All = false);
    public sealed record KeyRequest(string? Name);
    public sealed record OrderRequest(long[]? Ids, long? Moved = null);

    public static void MapPrefillApi(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/prefill").RequireAccount();

        g.MapGet("", (HttpContext ctx, PrefillStore store, PrefillEngine engine, GameMode gameMode, UserStore users,
            QueueOrder order, PrefillSettingsStore settings) =>
        {
            var me = ctx.Account()!;
            var open = store.Open();
            var finishes = engine.Finishes(open);
            var smart = settings.Current.SmartOrder;
            var chances = smart ? order.Chances(open) : [];
            var names = new Dictionary<long, string?>();
            string? NameOf(long? id) => id is { } i ? names.TryGetValue(i, out var n) ? n : names[i] = users.Get(i)?.DisplayName : null;
            object View(JobRow j, DateTimeOffset? eta) => new
            {
                j.Id,
                j.Title,
                j.Service,
                j.GameId,
                j.Reason,
                j.State,
                j.Priority,
                j.ItemsTotal,
                j.ItemsDone,
                j.ItemsFailed,
                j.BytesTotal,
                BytesDone = Math.Min(j.BytesTotal, j.BytesDone + (JobStates.Open(j.State) ? engine.Partial(j.Id) : 0)),
                BytesNeeded = JobStates.Open(j.State) ? engine.Needed(j) : 0,
                j.BytesFetched,
                j.CreatedAt,
                j.StartedAt,
                j.FinishedAt,
                Eta = eta?.ToUnixTimeSeconds(),
                RequestedBy = NameOf(j.RequestedBy),
                CanManage = me.IsAdmin || j.RequestedBy == me.Id,
                Placed = JobStates.Open(j.State) && j.Placed,
                Hint = chances.GetValueOrDefault(j.Id)?.Hint,
            };
            return new
            {
                Status = Status(engine),
                GameMode = GameModeView(gameMode),
                SmartOrder = smart,
                Jobs = open.Select(j => View(j, finishes.GetValueOrDefault(j.Id))),
                Finished = store.Finished(20).Select(j => View(j, null)),
                Total = new
                {
                    BytesNeeded = open.Where(j => j.State != JobStates.Paused).Sum(engine.Needed),
                    Eta = finishes.Values.Where(v => v is not null).Max()?.ToUnixTimeSeconds(),
                },
            };
        });

        g.MapPost("/jobs/{id:long}/pause", (long id, HttpContext ctx, PrefillStore store, PrefillEngine engine) =>
            Act(id, ctx, store, engine, () => store.Pause(id), "prefill_job_closed"));
        g.MapPost("/jobs/{id:long}/resume", (long id, HttpContext ctx, PrefillStore store, PrefillEngine engine) =>
            Act(id, ctx, store, engine, () => store.Resume(id), "prefill_job_closed"));
        g.MapPost("/jobs/{id:long}/top", (long id, HttpContext ctx, PrefillStore store, PrefillEngine engine) =>
            Act(id, ctx, store, engine, () =>
                store.Top(id) || store.Get(id) is { State: JobStates.Waiting or JobStates.Running or JobStates.Paused }, "prefill_job_closed"));
        // an open job is cancelled, a finished one leaves the list
        g.MapDelete("/jobs/{id:long}", (long id, HttpContext ctx, PrefillStore store, PrefillEngine engine) =>
            Act(id, ctx, store, engine, () =>
            {
                if (store.Cancel(id))
                {
                    engine.Forget(id);
                    return true;
                }
                return store.Remove(id);
            }, "not_found"));

        var admin = app.MapGroup("/api/prefill").RequireAccount(admin: true);
        admin.MapPost("/clear", (PrefillStore store) => new { Removed = store.ClearFinished() });

        // the queue in a new order (dragged in the Downloads tab): top first
        admin.MapPut("/order", (OrderRequest req, PrefillStore store, PrefillEngine engine) =>
        {
            if (req.Ids is not { Length: > 0 }) throw ApiException.BadRequest("prefill_order_empty");
            store.Reorder(req.Ids, req.Moved);
            engine.Wake();
            return Results.NoContent();
        });

        // downloads moved by hand go back to being sorted by play habits
        admin.MapPost("/order/auto", (PrefillStore store, QueueOrder order, PrefillEngine engine) =>
        {
            store.Unplace();
            order.Apply();
            engine.Wake();
            return Results.NoContent();
        });

        // admins can queue any files on a cached domain, e.g. to try the engine or to load something ahead
        admin.MapPost("/manual", async (ManualRequest req, HttpContext ctx, IPrefillQueue queue, CacheDomains domains, UnknownHosts unknown) =>
        {
            var job = Manual(req, ctx.Account()!.Id, domains, unknown);
            var id = await queue.EnqueueAsync(job, ctx.RequestAborted);
            return new { Id = id };
        });

        admin.MapGet("/settings", (PrefillSettingsStore settings) => settings.Current);
        admin.MapPut("/settings", (PrefillSettings req, PrefillSettingsStore settings) =>
        {
            settings.Save(req);
            return settings.Current;
        });

        admin.MapGet("/keys", (ApiKeys keys) => keys.List());
        admin.MapPost("/keys", (KeyRequest req, HttpContext ctx, ApiKeys keys) =>
        {
            var name = req.Name?.Trim() ?? "";
            if (name.Length is 0 or > 60) throw ApiException.BadRequest("prefill_key_name");
            var (key, plain) = keys.Create(name, ctx.Account()!.Id);
            return new { key.Id, key.Name, key.CreatedAt, key.LastUsedAt, Key = plain };
        });
        admin.MapDelete("/keys/{id:long}", (long id, ApiKeys keys) =>
            keys.Revoke(id) ? Results.NoContent() : throw ApiException.NotFound());

        // game mode: everyone signed in, and Home Assistant with an API key (X-Api-Key)
        app.MapGet("/api/gamemode", (HttpContext ctx, ApiKeys keys, GameMode gameMode) =>
        {
            Caller(ctx, keys);
            return GameModeView(gameMode);
        });
        app.MapPost("/api/gamemode", (GameModeRequest req, HttpContext ctx, ApiKeys keys, GameMode gameMode) =>
        {
            var (id, label) = Caller(ctx, keys);
            if (req.Minutes is < 1 or > 24 * 60) throw ApiException.BadRequest("input_invalid");
            if (!req.Active && req.All)
            {
                if (ctx.Request.Headers.ContainsKey(ApiKeys.Header) || ctx.Account()?.IsAdmin != true)
                    throw ApiException.Forbidden();
                gameMode.Clear();
            }
            else gameMode.Set(id, label, req.Active, req.Reason, req.Minutes is { } m ? TimeSpan.FromMinutes(m) : null);
            return GameModeView(gameMode);
        });
    }

    /// <summary>Who switches game mode: a signed-in person, or the API key's name.</summary>
    private static (string Id, string Label) Caller(HttpContext ctx, ApiKeys keys)
    {
        if (ctx.Request.Headers.TryGetValue(ApiKeys.Header, out var header))
        {
            var key = keys.Verify(header.ToString()) ?? throw new ApiException(StatusCodes.Status401Unauthorized, "prefill_api_key");
            return ($"key:{key.Id}", key.Name);
        }
        var user = ctx.Account();
        if (user is null) throw new ApiException(StatusCodes.Status401Unauthorized, "unauthenticated");
        if (user.MustChangePassword) throw ApiException.Forbidden("password_change_required");
        return ($"user:{user.Id}", user.DisplayName);
    }

    private static object GameModeView(GameMode gameMode)
    {
        var sources = gameMode.Sources;
        return new
        {
            Active = sources.Count > 0,
            Sources = sources.Select(s => new { s.Id, s.Label, s.Reason, s.Since, s.Until, s.GameId }),
        };
    }

    private static object Status(PrefillEngine engine)
    {
        var gate = engine.Current;
        var lat = engine.Latency;
        return new
        {
            State = gate.Open ? (engine.Connections > 0 ? "running" : "starting") : gate.Reason == "idle" ? "idle" : "paused",
            gate.Reason,
            Until = gate.Until?.ToUnixTimeSeconds(),
            Mode = gate.Rule?.Mode,
            Mbit = gate.Rule?.Mbit,
            Limit = double.IsPositiveInfinity(gate.Rate) || !gate.Open ? (double?)null : gate.Rate,
            Speed = engine.Speed,
            engine.Connections,
            Zone = engine.ZoneName,
            // the daily limit: what came from the internet today
            Today = engine.BytesToday,
            Latency = new
            {
                Phase = lat.State.ToString().ToLowerInvariant(),
                lat.BaseMs,
                lat.CurrentMs,
                Target = LatencyController.TargetMs,
            },
        };
    }

    private static IResult Act(long id, HttpContext ctx, PrefillStore store, PrefillEngine engine, Func<bool> act, string failCode)
    {
        var job = store.Get(id) ?? throw ApiException.NotFound();
        var me = ctx.Account()!;
        if (!me.IsAdmin && job.RequestedBy != me.Id) throw ApiException.Forbidden();
        if (!act()) throw ApiException.Conflict(failCode);
        engine.Wake();
        return Results.NoContent();
    }

    /// <summary>A list of URLs, one per line, as a job. Each host has to be one the cache serves.</summary>
    internal static PrefillJob Manual(ManualRequest req, long userId, CacheDomains domains, UnknownHosts unknown)
    {
        var lines = (req.Urls ?? "").Split(['\n', '\r', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) throw ApiException.BadRequest("prefill_urls_empty");
        if (lines.Length > MaxManualUrls) throw ApiException.BadRequest("prefill_urls_many");
        var items = new List<PrefillItem>();
        string? service = null, ident = null;
        foreach (var line in lines)
        {
            if (!Uri.TryCreate(line, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttp)
                throw ApiException.BadRequest("prefill_url_invalid");
            var host = url.Host.ToLowerInvariant();
            var s = domains.ServiceOf(host) ?? (unknown.ShouldCache(host) ? "other" : null)
                ?? throw ApiException.BadRequest("prefill_host_unknown");
            // the cache key as LanCache builds it: the platform name for listed hosts (all of a platform's
            // hosts share it), the host itself only for hosts on no list; a job is one platform
            var i = s == "other" ? host : s;
            if (service is not null && (s != service || i != ident)) throw ApiException.BadRequest("prefill_url_mixed");
            service = s;
            ident = i;
            items.Add(new PrefillItem(host, url.PathAndQuery, 0));
        }
        var title = string.IsNullOrWhiteSpace(req.Title) ? Path.GetFileName(new Uri(lines[0]).AbsolutePath) : req.Title.Trim();
        if (title.Length is 0) title = new Uri(lines[0]).Host;
        if (title.Length > 100) title = title[..100];
        var headers = service == "steam"
            ? new List<KeyValuePair<string, string>> { new("User-Agent", "Valve/Steam HTTP Client 1.0") }
            : [];
        return new PrefillJob(service!, ident!, "", title, PrefillReason.Manual, 0, userId, headers, items);
    }
}

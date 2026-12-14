using Gamestash.Auth;
using Gamestash.Data;
using Gamestash.Games;
using Gamestash.Prefill;
using Gamestash.Steam;
using Gamestash.Web;

namespace Gamestash.Platforms;

/// <summary>Epic, Battle.net & co.: the shared parts (library, game sheet, loading, settings).</summary>
public static class PlatformFeature
{
    /// <summary>Schema changes of the shared platform part; ids start with "platform-".</summary>
    public static readonly Migration[] Migrations =
    [
        new("platform-001", """
        CREATE TABLE platform_games (
            service     TEXT    NOT NULL,
            game_id     TEXT    NOT NULL,
            name        TEXT    NOT NULL,
            image       TEXT,
            image_wide  TEXT,
            version     TEXT,
            owners      TEXT,
            follow      INTEGER NOT NULL DEFAULT 0,
            settings    TEXT,
            mark        TEXT    NOT NULL DEFAULT '',
            loaded      TEXT,
            pending     TEXT,
            checked     TEXT,
            groups      TEXT,
            stage_job   INTEGER,
            last_job    INTEGER,
            last_job_at INTEGER,
            last_played INTEGER,
            seen_at     INTEGER NOT NULL,
            gone        INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (service, game_id)
        ) WITHOUT ROWID;
        """),
        // the options and parts of a game's last plan: the sheet keeps showing them when a choice changes or after a restart
        new("platform-002", "ALTER TABLE platform_games ADD COLUMN plan_info TEXT;"),
    ];

    public static IServiceCollection AddPlatforms(this IServiceCollection services)
    {
        services.AddSingleton<PlatformStore>();
        services.AddSingleton<PlanHistory>();
        services.AddSingleton<PlatformLoader>();
        services.AddSingleton<PlatformOldVersions>();
        services.AddSingleton<Games.IOldVersions>(sp => sp.GetRequiredService<PlatformOldVersions>());
        services.AddSingleton<PlatformWatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<PlatformWatcher>());
        return services;
    }

    /// <summary>Registers a platform: its questions, and its part of the game catalog.</summary>
    public static IServiceCollection AddPlatform<T>(this IServiceCollection services, string service) where T : class, IGamePlatform
    {
        services.AddSingleton<T>();
        services.AddSingleton<IGamePlatform>(sp => sp.GetRequiredService<T>());
        services.AddSingleton<IGameCatalogSource>(sp => new PlatformCatalog(service, sp.GetRequiredService<PlatformStore>()));
        return services;
    }

    public sealed record FollowInput(bool Follow);
    public sealed record LoadInput(bool Follow);

    public static IEndpointRouteBuilder MapPlatforms(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/platforms/{service}").RequireAccount();
        var admin = app.MapGroup("/api/platforms/{service}").RequireAccount(admin: true);

        g.MapGet("/games", (string service, PlatformLoader loader, PlatformStore store, PlatformWatcher watcher) =>
        {
            loader.Platform(service);
            var games = store.Games(service).Select(r => View(r, loader)).Where(v => !v.Gone || v.Cached > 0)
                .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var st = watcher.StatusOf(service);
            return new { st.SyncedAt, st.Error, Games = games };
        });

        g.MapGet("/games/{id}", (string service, string id, PlatformLoader loader, PlatformStore store) =>
        {
            var row = loader.Row(service, id);
            var plan = loader.KnownPlan(row);
            var info = plan is null ? PlatformStore.PlanInfoOf(row) is { } i && i.Version == row.Version ? i : null : null;
            var settings = loader.SettingsOf(service, row);
            // not worked out yet: the languages known without the file list, to choose from already
            List<PlanOption>? guessed = null;
            if (plan is null && info is null && loader.Platform(service).LanguagesOf(PlatformStore.TitleOf(row)) is { } langs)
            {
                // German, else English, as the platforms do without a choice
                string? First(string prefix) => langs.FirstOrDefault(l => LanguageCodes.Normalize(l).StartsWith(prefix, StringComparison.Ordinal));
                var preset = First("de") ?? First("en");
                guessed = langs.Select(l => new PlanOption(l, l, 0, l == preset)).ToList();
            }
            return new
            {
                Game = View(row, loader),
                Settings = settings,
                Override = PlatformStore.OverrideOf(row),
                // true: the list is a first guess, the game's own comes with the size
                OptionsGuessed = guessed is not null,
                Options = Selection(plan?.Options ?? info?.Options ?? guessed, settings.Choices),
                Parts = plan?.Parts ?? info?.Parts,
                row.Version,
                Checked = PlatformStore.CheckedOf(row),
            };
        });

        g.MapPost("/games/{id}/check", async (string service, string id, PlatformLoader loader, CancellationToken ct) =>
            (await loader.CheckAsync(service, id, ct)).State);
        g.MapGet("/games/{id}/preview", (string service, string id, PlatformLoader loader, CancellationToken ct) => loader.PreviewAsync(service, id, ct));

        admin.MapPost("/games/{id}/load", async (string service, string id, LoadInput req, HttpContext ctx, PlatformLoader loader, PlatformStore store, CancellationToken ct) =>
        {
            loader.Row(service, id);
            if (req.Follow) store.SetFollow(service, id, true);
            var (job, staged) = await loader.LoadAsync(service, id, PrefillReason.Manual, ctx.Account()!.Id, ct);
            return new { Job = job, Staged = staged };
        });

        admin.MapPut("/games/{id}/follow", (string service, string id, FollowInput req, PlatformLoader loader, PlatformStore store, PlatformWatcher watcher, IPrefillQueue queue) =>
        {
            loader.Row(service, id);
            if (req.Follow)
            {
                store.SetFollow(service, id, true);
                watcher.Poke(service);
                return new { Cancelled = 0 };
            }
            // no longer kept: what is still queued for it stops, and following it again loads it anew
            store.Unfollowed(service, id);
            return new { Cancelled = queue.Cancel(service, id) };
        });

        admin.MapPost("/games/{id}/dismiss", (string service, string id, PlatformLoader loader, PlatformStore store) =>
        {
            loader.Row(service, id);
            store.SetMark(service, id, "dismissed");
            return Results.NoContent();
        });

        admin.MapPost("/games/{id}/pending", async (string service, string id, PlatformLoader loader, CancellationToken ct) =>
        {
            var (job, staged) = await loader.LoadAsync(service, id, PrefillReason.Update, null, ct);
            return new { Job = job, Staged = staged };
        });

        // "leave this version out": it counts as handled, the next one is asked about again
        admin.MapDelete("/games/{id}/pending", (string service, string id, PlatformLoader loader, PlatformStore store) =>
        {
            var row = loader.Row(service, id);
            if (PlatformStore.PendingOf(row) is { } p) store.SetLoaded(service, id, p.Version);
            return Results.NoContent();
        });

        admin.MapPut("/games/{id}/settings", async (string service, string id, PlatformOverride body, PlatformLoader loader, PlatformStore store, IPrefillQueue queue,
            ILogger<PlatformWatcher> log, CancellationToken ct) =>
        {
            loader.Row(service, id);
            if (body.UpdateMode is { } m && !UpdateModes.Valid(m)) throw ApiException.BadRequest("input_invalid");
            if (body.PlayedDays is < 1 or > 365) throw ApiException.BadRequest("input_invalid");
            if (body.Choices?.Any(c => c is null) == true) throw ApiException.BadRequest("input_invalid");
            var empty = body.UpdateMode is null && body.PlayedDays is null && body.Choices is null;
            store.SetOverride(service, id, empty ? null : body);
            // loading right now: it goes on with the new choice (a language taken out stops loading)
            if (queue.Cancel(service, id) > 0)
            {
                store.SetStage(service, id, null);
                try
                {
                    await loader.LoadAsync(service, id, store.Game(service, id) is { Follow: true } ? PrefillReason.Update : PrefillReason.Manual, null, ct);
                }
                catch (ApiException e)
                {
                    log.LogInformation("{Service} {Game}: loading with the new choice postponed: {Code}", service, id, e.Code);
                }
            }
            return Results.NoContent();
        });

        admin.MapGet("/settings", (string service, PlatformLoader loader, PlatformStore store) =>
        {
            loader.Platform(service);
            return store.Defaults(service);
        });

        admin.MapPut("/settings", (string service, PlatformDefaults body, PlatformLoader loader, PlatformStore store, PlatformWatcher watcher) =>
        {
            loader.Platform(service);
            if (!UpdateModes.Valid(body.UpdateMode) || body.PlayedDays is < 1 or > 365) throw ApiException.BadRequest("input_invalid");
            if (body.Choices?.Any(c => c is null) == true) throw ApiException.BadRequest("input_invalid");
            store.SetDefaults(service, body);
            watcher.Poke(service);
            return Results.NoContent();
        });

        admin.MapPost("/sync", async (string service, PlatformLoader loader, PlatformWatcher watcher, CancellationToken ct) =>
        {
            await watcher.SyncAsync(loader.Platform(service), ct);
            return watcher.StatusOf(service);
        });
        return app;
    }

    /// <summary>
    /// Which options a plan with these choices loads, as the platforms decide: nothing chosen, or nothing
    /// the game has (only default languages of other games), means its defaults; an empty choice means none.
    /// </summary>
    internal static IEnumerable<object>? Selection(IReadOnlyList<PlanOption>? options, IReadOnlyList<string>? choices)
    {
        if (options is null) return null;
        bool Chosen(PlanOption o) => choices!.Any(c => c is not null && (c == o.Id || LanguageCodes.Same(c, o.Id)));
        var any = choices is { Count: > 0 } && options.Any(Chosen);
        return options.Select(o => new
        {
            o.Id, o.Label, o.Size,
            Selected = choices is null ? o.Default : choices.Count == 0 ? false : any ? Chosen(o) : o.Default,
        });
    }

    public sealed record GameView(
        string Id, string Name, string? Image, string? ImageWide, IReadOnlyList<string> Owners, bool Follow, string? Mark,
        long Size, long Cached, bool Exact, bool Complete, PlatformPending? Pending, long? LastPlayed, bool Staged, bool Gone, long? CheckedAt);

    private static GameView View(PlatformGameRow r, PlatformLoader loader)
    {
        var st = loader.StateOf(r);
        return new GameView(r.GameId, r.Name, r.Image, r.ImageWide, PlatformStore.OwnersOf(r), r.Follow, r.Mark.Length == 0 ? null : r.Mark,
            st.Total, st.Cached, st.Exact, st.Complete, PlatformStore.PendingOf(r) is { } p && p.Version == r.Version ? p : null,
            r.LastPlayed, r.StageJob is not null, r.Gone, st.CheckedAt == 0 ? null : st.CheckedAt);
    }
}

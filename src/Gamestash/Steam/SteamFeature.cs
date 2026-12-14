using Gamestash.Data;
using Gamestash.Auth;
using Gamestash.Games;

namespace Gamestash.Steam;

/// <summary>Step 4: Steam accounts, library, per-game settings and update detection; builds prefill jobs.</summary>
public static class SteamFeature
{
    /// <summary>This feature's schema changes, applied in order; ids start with "steam-".</summary>
    public static readonly Migration[] Migrations =
    [
        new("steam-001", """
        CREATE TABLE steam_accounts (
            id            INTEGER PRIMARY KEY,
            user_id       INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            steam_id      INTEGER NOT NULL UNIQUE,
            account_name  TEXT    NOT NULL,
            persona_name  TEXT,
            token         TEXT    NOT NULL,
            token_invalid INTEGER NOT NULL DEFAULT 0,
            created_at    INTEGER NOT NULL,
            synced_at     INTEGER
        );
        CREATE INDEX steam_accounts_user ON steam_accounts(user_id);
        CREATE TABLE steam_licenses (
            account_id       INTEGER NOT NULL REFERENCES steam_accounts(id) ON DELETE CASCADE,
            package_id       INTEGER NOT NULL,
            access_token     INTEGER NOT NULL DEFAULT 0,
            owner_account_id INTEGER NOT NULL DEFAULT 0,
            created_at       INTEGER NOT NULL,
            PRIMARY KEY (account_id, package_id)
        ) WITHOUT ROWID;
        CREATE TABLE steam_packages (
            package_id    INTEGER PRIMARY KEY,
            change_number INTEGER NOT NULL,
            app_ids       TEXT    NOT NULL,
            depot_ids     TEXT    NOT NULL,
            fetched_at    INTEGER NOT NULL
        );
        CREATE TABLE steam_apps (
            app_id        INTEGER PRIMARY KEY,
            change_number INTEGER NOT NULL,
            name          TEXT    NOT NULL,
            type          TEXT    NOT NULL,
            info          TEXT    NOT NULL,
            fetched_at    INTEGER NOT NULL
        );
        CREATE TABLE steam_played (
            account_id  INTEGER NOT NULL REFERENCES steam_accounts(id) ON DELETE CASCADE,
            app_id      INTEGER NOT NULL,
            last_played INTEGER,
            minutes     INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (account_id, app_id)
        ) WITHOUT ROWID;
        CREATE TABLE steam_games (
            app_id      INTEGER PRIMARY KEY,
            follow      INTEGER NOT NULL DEFAULT 0,
            settings    TEXT,
            mark        TEXT    NOT NULL DEFAULT '',
            marked_at   INTEGER,
            loaded      TEXT,
            pending     TEXT,
            checked     TEXT,
            last_job    INTEGER,
            last_job_at INTEGER
        );
        CREATE TABLE steam_manifests (
            depot_id    INTEGER NOT NULL,
            manifest_id INTEGER NOT NULL,
            chunks      INTEGER NOT NULL,
            download    INTEGER NOT NULL,
            size        INTEGER NOT NULL,
            fetched_at  INTEGER NOT NULL,
            PRIMARY KEY (depot_id, manifest_id)
        ) WITHOUT ROWID;
        CREATE TABLE steam_requests (
            id         INTEGER PRIMARY KEY,
            user_id    INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            app_id     INTEGER NOT NULL,
            status     TEXT    NOT NULL,
            bytes      INTEGER NOT NULL DEFAULT 0,
            created_at INTEGER NOT NULL,
            decided_at INTEGER,
            decided_by INTEGER,
            UNIQUE (user_id, app_id)
        );
        CREATE TABLE steam_quotas (
            user_id   INTEGER PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
            max_bytes INTEGER NOT NULL
        );
        """),
        // reverse import: chunks rebuilt from a PC's game files, and whether PCs accepted them
        new("steam-002", """
        CREATE TABLE steam_reverse (
            uri         TEXT    PRIMARY KEY,
            app_id      INTEGER NOT NULL,
            depot_id    INTEGER NOT NULL,
            state       TEXT    NOT NULL,
            imported_at INTEGER NOT NULL,
            served_to   TEXT,
            served_at   INTEGER
        );
        CREATE INDEX steam_reverse_app ON steam_reverse(app_id, state);
        """),
        // reverse import: what PCs sent and Gamestash still has to pack (files in the cache's .reverse folder),
        // and how each depot is packed, so building goes on after a restart without the PC
        new("steam-003", """
        CREATE TABLE steam_reverse_spool (
            sha          TEXT    PRIMARY KEY,
            app_id       INTEGER NOT NULL,
            depot_id     INTEGER NOT NULL,
            compressed   INTEGER NOT NULL,
            uncompressed INTEGER NOT NULL,
            checksum     INTEGER NOT NULL,
            received_at  INTEGER NOT NULL
        );
        CREATE INDEX steam_reverse_spool_app ON steam_reverse_spool(app_id);
        CREATE TABLE steam_reverse_depots (
            depot_id     INTEGER PRIMARY KEY,
            key          TEXT    NOT NULL,
            format       TEXT    NOT NULL,
            zstd_extra   BLOB,
            content_type TEXT
        );
        """),
        // game mode: accounts whose play status shouldn't pause downloads (e.g. ArchiSteamFarm)
        new("steam-004", """
        ALTER TABLE steam_accounts ADD COLUMN ignore_game_mode INTEGER NOT NULL DEFAULT 0;
        """),
        // reverse spool: key on (depot_id, sha) so identical chunks across two depots are not dropped
        new("steam-005", """
        CREATE TABLE steam_reverse_spool_new (
            depot_id     INTEGER NOT NULL,
            sha          TEXT    NOT NULL,
            app_id       INTEGER NOT NULL,
            compressed   INTEGER NOT NULL,
            uncompressed INTEGER NOT NULL,
            checksum     INTEGER NOT NULL,
            received_at  INTEGER NOT NULL,
            PRIMARY KEY (depot_id, sha)
        );
        INSERT OR IGNORE INTO steam_reverse_spool_new (depot_id, sha, app_id, compressed, uncompressed, checksum, received_at)
        SELECT depot_id, sha, app_id, compressed, uncompressed, checksum, received_at FROM steam_reverse_spool;
        DROP TABLE steam_reverse_spool;
        ALTER TABLE steam_reverse_spool_new RENAME TO steam_reverse_spool;
        CREATE INDEX steam_reverse_spool_app ON steam_reverse_spool(app_id);
        """),
    ];

    public static IServiceCollection AddSteam(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton<TokenVault>();
        services.AddSingleton<SteamKitNet>();
        services.AddSingleton<ISteamConnector>(sp => sp.GetRequiredService<SteamKitNet>());
        services.AddSingleton<ISteamAuth>(sp => sp.GetRequiredService<SteamKitNet>());
        services.AddSingleton<ICdnProbe>(sp => sp.GetRequiredService<SteamKitNet>());
        services.AddSingleton<SteamStore>();
        services.AddSingleton<SteamLibrary>();
        services.AddSingleton<IGameCatalogSource>(sp => sp.GetRequiredService<SteamLibrary>());
        services.AddSingleton<ManifestStore>();
        services.AddSingleton<CacheCheck>();
        services.AddSingleton<CdnRanking>();
        services.AddSingleton<SteamAccounts>();
        services.AddSingleton<SteamCdnPool>();
        services.AddSingleton<Prefill.ICdnHostPool>(sp => sp.GetRequiredService<SteamCdnPool>());
        services.AddSingleton<Prefill.IUrlSigner>(sp => sp.GetRequiredService<SteamCdnPool>());
        services.AddSingleton<Users.IUserCleanup, SteamUserCleanup>();
        services.AddHostedService(sp => sp.GetRequiredService<SteamAccounts>());
        services.AddSingleton<SteamLogins>();
        services.AddSingleton<LibrarySync>();
        services.AddSingleton<GameLoader>();
        services.AddSingleton<SteamOldVersions>();
        services.AddSingleton<IOldVersions>(sp => sp.GetRequiredService<SteamOldVersions>());
        services.AddSingleton<SteamWatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<SteamWatcher>());
        services.AddSingleton<SteamRequests>();
        services.AddSingleton<ReverseGuard>();
        services.AddSingleton<Gamestash.Proxy.ICacheGuard>(sp => sp.GetRequiredService<ReverseGuard>());
        services.AddHostedService(sp => sp.GetRequiredService<ReverseGuard>());
        services.AddSingleton<ReverseImport>();
        services.AddHostedService(sp => sp.GetRequiredService<ReverseImport>());
        return services;
    }

    public static IEndpointRouteBuilder MapSteam(this IEndpointRouteBuilder app)
    {
        SteamEndpoints.Map(app);
        MapReverse(app);
        return app;
    }

    internal static IReadOnlyList<SurveyResult> Survey(SurveyRequest req, SteamLibrary library, SteamStore store, GameLoader loader)
    {
        if (req.Apps is not { Length: > 0 }) throw Web.ApiException.BadRequest("steam_survey_empty");
        if (req.Apps.Any(a => a is null)) throw Web.ApiException.BadRequest("input_invalid");
        var snap = library.Current;
        var rows = store.Games().ToDictionary(r => (uint)r.AppId);
        var result = new List<SurveyResult>();
        foreach (var a in req.Apps.DistinctBy(a => a.AppId))
        {
            // only games of the linked accounts: Gamestash needs their keys and file lists
            if (snap.App(a.AppId) is not { IsGame: true } app || !snap.Owners.ContainsKey(a.AppId))
            {
                result.Add(new SurveyResult(a.AppId, null, false, 0, 0, null));
                continue;
            }
            var sel = loader.Selection(app);
            var state = loader.StateOf(app, rows.GetValueOrDefault(a.AppId), sel);
            bool? same = null;
            foreach (var d in sel.Where(d => !d.Shared))
            {
                if (a.Depots?.GetValueOrDefault(d.DepotId.ToString()) is not { } installed || !ulong.TryParse(installed, out var gid)) continue;
                same = (same ?? true) && gid == d.Manifest.Gid;
            }
            result.Add(new SurveyResult(a.AppId, app.Name, true, state.Total, state.Missing, same));
        }
        return result;
    }

    private static void MapReverse(IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/steam").RequireAccount(admin: true);

        admin.MapPost("/games/{id:long}/reverse", (long id, HttpContext ctx, ReverseImport ri, CancellationToken ct) =>
            ri.StartAsync(SteamEndpoints.AppId(id), ctx.Account()!.Id, ct));
        admin.MapGet("/games/{id:long}/reverse", (long id, ReverseGuard guard) => guard.Stats(SteamEndpoints.AppId(id)));
        // takes the rebuilt chunks out again (what PCs turned down is gone already)
        admin.MapDelete("/games/{id:long}/reverse", (long id, ReverseGuard guard, ReverseImport ri, Gamestash.Proxy.CacheStore cache) =>
        {
            var appId = SteamEndpoints.AppId(id);
            ri.Drop(appId);
            var ids = guard.Forget(appId).Select(u => cache.Find("steam", u)?.Id).OfType<long>().ToList();
            return new { Removed = ids.Count, Bytes = cache.Delete(ids) };
        });
        // a whole Steam library on a PC: which of its installed games are worth taking over
        admin.MapPost("/reverse/survey", (SurveyRequest req, SteamLibrary library, SteamStore store, GameLoader loader) =>
            Survey(req, library, store, loader));
        // what PCs sent and Gamestash is still packing, per game
        admin.MapGet("/reverse/building", (ReverseImport ri) => ri.Building());
        admin.MapDelete("/reverse/building", (ReverseImport ri) =>
        {
            ri.ClearFinished();
            return Results.NoContent();
        });
        admin.MapGet("/reverse/{sid}", (string sid, HttpContext ctx, ReverseImport ri) => ri.Status(sid, ctx.Account()!.Id));
        admin.MapPost("/reverse/{sid}/chunks/{sha}", async (string sid, string sha, HttpContext ctx, ReverseImport ri, CancellationToken ct) =>
            new { Ok = await ri.ReceiveAsync(sid, ctx.Account()!.Id, sha, ctx.Request.Body, ct) });
        admin.MapDelete("/reverse/{sid}", (string sid, HttpContext ctx, ReverseImport ri) =>
        {
            ri.End(sid, ctx.Account()!.Id);
            return Results.NoContent();
        });
    }
}

/// <summary>One game a PC has installed, as its appmanifest_*.acf says: depot → installed manifest.</summary>
public sealed record SurveyApp(uint AppId, Dictionary<string, string>? Depots);

public sealed record SurveyRequest(SurveyApp[]? Apps);

/// <summary>
/// What taking a PC's game over would bring. <paramref name="SameVersion"/>: the PC has the version the
/// cache wants (null: nothing to compare); with another version only unchanged files fit.
/// </summary>
public sealed record SurveyResult(uint AppId, string? Name, bool Known, long Size, long Missing, bool? SameVersion);

/// <summary>A deleted user's Steam accounts and pending sign-in flows stop and leave the library.</summary>
internal sealed class SteamUserCleanup(SteamAccounts accounts, SteamLibrary library, SteamLogins logins) : Users.IUserCleanup
{
    public async Task UserDeletedAsync(long userId)
    {
        await logins.CancelAsync(userId);
        await accounts.StopUser(userId);
        library.Rebuild();
    }
}

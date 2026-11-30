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
    ];

    public static IServiceCollection AddSteam(this IServiceCollection services)
    {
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

    private static void MapReverse(IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/steam").RequireAccount(admin: true);

        admin.MapPost("/games/{id:long}/reverse", (long id, HttpContext ctx, ReverseImport ri, CancellationToken ct) =>
            ri.StartAsync((uint)id, ctx.Account()!.Id, ct));
        admin.MapGet("/games/{id:long}/reverse", (long id, ReverseGuard guard) => guard.Stats((uint)id));
        // takes the rebuilt chunks out again (what PCs turned down is gone already)
        admin.MapDelete("/games/{id:long}/reverse", (long id, ReverseGuard guard, Gamestash.Proxy.CacheStore cache) =>
        {
            var ids = guard.Forget((uint)id).Select(u => cache.Find("steam", u)?.Id).OfType<long>().ToList();
            return new { Removed = ids.Count, Bytes = cache.Delete(ids) };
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

/// <summary>A deleted user's Steam accounts (deleted with them by the database) stop and leave the library.</summary>
internal sealed class SteamUserCleanup(SteamAccounts accounts, SteamLibrary library) : Users.IUserCleanup
{
    public async Task UserDeletedAsync(long userId)
    {
        await accounts.StopUser(userId);
        library.Rebuild();
    }
}

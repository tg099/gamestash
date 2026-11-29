using Gamestash.Data;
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
        services.AddSingleton<IGameCatalog>(sp => sp.GetRequiredService<SteamLibrary>());
        services.AddSingleton<ManifestStore>();
        services.AddSingleton<CacheCheck>();
        services.AddSingleton<CdnRanking>();
        services.AddSingleton<SteamAccounts>();
        services.AddHostedService(sp => sp.GetRequiredService<SteamAccounts>());
        services.AddSingleton<SteamLogins>();
        services.AddSingleton<LibrarySync>();
        services.AddSingleton<GameLoader>();
        services.AddSingleton<SteamWatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<SteamWatcher>());
        services.AddSingleton<SteamRequests>();
        return services;
    }

    public static IEndpointRouteBuilder MapSteam(this IEndpointRouteBuilder app)
    {
        SteamEndpoints.Map(app);
        return app;
    }
}

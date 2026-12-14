using Gamestash.Data;

namespace Gamestash.Prefill;

/// <summary>Step 4: the engine that loads queued downloads into the cache (time windows, throttling, game mode, ETA).</summary>
public static class PrefillFeature
{
    /// <summary>This feature's schema changes, applied in order; ids start with "prefill-".</summary>
    public static readonly Migration[] Migrations =
    [
        new("prefill-001", """
        CREATE TABLE prefill_jobs (
            id            INTEGER PRIMARY KEY,
            service       TEXT    NOT NULL,
            ident         TEXT    NOT NULL,
            game_id       TEXT    NOT NULL,
            title         TEXT    NOT NULL,
            reason        TEXT    NOT NULL,
            priority      INTEGER NOT NULL,
            requested_by  INTEGER,
            headers       TEXT    NOT NULL,
            state         TEXT    NOT NULL,
            created_at    INTEGER NOT NULL,
            started_at    INTEGER,
            finished_at   INTEGER,
            items_total   INTEGER NOT NULL,
            items_done    INTEGER NOT NULL DEFAULT 0,
            items_failed  INTEGER NOT NULL DEFAULT 0,
            bytes_total   INTEGER NOT NULL,
            bytes_done    INTEGER NOT NULL DEFAULT 0,
            bytes_needed  INTEGER NOT NULL DEFAULT 0,
            bytes_fetched INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX prefill_jobs_queue ON prefill_jobs(state, priority DESC, id);
        CREATE TABLE prefill_items (
            id       INTEGER PRIMARY KEY,
            job_id   INTEGER NOT NULL REFERENCES prefill_jobs(id) ON DELETE CASCADE,
            host     TEXT    NOT NULL,
            path     TEXT    NOT NULL,
            uri      TEXT    NOT NULL,
            size     INTEGER NOT NULL,
            cached   INTEGER NOT NULL DEFAULT 0,
            state    INTEGER NOT NULL DEFAULT 0,
            attempts INTEGER NOT NULL DEFAULT 0,
            status   INTEGER,
            UNIQUE (job_id, uri)
        );
        CREATE INDEX prefill_items_todo ON prefill_items(job_id, state, id);
        CREATE TABLE prefill_api_keys (
            id           INTEGER PRIMARY KEY,
            name         TEXT    NOT NULL,
            key_hash     TEXT    NOT NULL UNIQUE,
            created_by   INTEGER,
            created_at   INTEGER NOT NULL,
            last_used_at INTEGER
        );
        """),
        // parts of a file only (Battle.net archives): the slice numbers to load, NULL for the whole file
        new("prefill-002", "ALTER TABLE prefill_items ADD COLUMN slices TEXT;"),
        // sorting by play habits: downloads moved by hand stay put, and the days each game was played
        new("prefill-003", """
        ALTER TABLE prefill_jobs ADD COLUMN placed INTEGER NOT NULL DEFAULT 0;
        CREATE TABLE play_days (
            service TEXT    NOT NULL,
            game_id TEXT    NOT NULL,
            day     INTEGER NOT NULL,
            PRIMARY KEY (service, game_id, day)
        ) WITHOUT ROWID;
        """),
    ];

    public static IServiceCollection AddPrefill(this IServiceCollection services)
    {
        services.AddSingleton<PrefillStore>();
        services.AddSingleton<PrefillSettingsStore>();
        services.AddSingleton<PlayLog>();
        services.AddSingleton<IPlayLog>(sp => sp.GetRequiredService<PlayLog>());
        services.AddSingleton<QueueOrder>();
        services.AddSingleton<GameMode>();
        services.AddSingleton<IGameModeSignals>(sp => sp.GetRequiredService<GameMode>());
        services.AddSingleton<IGameModeState>(sp => sp.GetRequiredService<GameMode>());
        services.AddSingleton<Users.IUserCleanup, PrefillUserCleanup>();
        services.AddSingleton<ApiKeys>();
        services.AddSingleton<LatencyController>();
        services.AddSingleton<IRttProbe, DnsRttProbe>();
        services.AddSingleton<PrefillThrottle>();
        services.AddSingleton<PrefillEngine>();
        services.AddSingleton<IPrefillQueue>(sp => sp.GetRequiredService<PrefillEngine>());
        services.AddHostedService(sp => sp.GetRequiredService<PrefillEngine>());
        return services;
    }

    public static IEndpointRouteBuilder MapPrefill(this IEndpointRouteBuilder app)
    {
        app.MapPrefillApi();
        return app;
    }
}

/// <summary>Clears any active game mode held by a deleted user.</summary>
internal sealed class PrefillUserCleanup(GameMode gameMode) : Users.IUserCleanup
{
    public Task UserDeletedAsync(long userId)
    {
        gameMode.Set($"user:{userId}", "", false, null, null);
        return Task.CompletedTask;
    }
}

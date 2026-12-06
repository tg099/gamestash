using Gamestash.Data;

namespace Gamestash.Manage;

/// <summary>Step 5: managing what is stored (browsing, deleting, clean-up suggestions, speed and health checks, devices).</summary>
public static class ManageFeature
{
    /// <summary>This feature's schema changes, applied in order; ids start with "manage-".</summary>
    public static readonly Migration[] Migrations =
    [
        new("manage-001", """
        CREATE TABLE manage_speed (
            service      TEXT    NOT NULL,
            grp          TEXT    NOT NULL,
            bytes        INTEGER NOT NULL,
            seconds      REAL    NOT NULL,
            maybe_cached INTEGER NOT NULL DEFAULT 0,
            measured_at  INTEGER NOT NULL,
            PRIMARY KEY (service, grp)
        ) WITHOUT ROWID;
        CREATE TABLE manage_devices (
            ip         TEXT    PRIMARY KEY,
            name       TEXT,
            hit_bytes  INTEGER NOT NULL DEFAULT 0,
            miss_bytes INTEGER NOT NULL DEFAULT 0,
            first_seen INTEGER NOT NULL,
            last_seen  INTEGER NOT NULL
        );
        CREATE TABLE manage_removals (
            id      INTEGER PRIMARY KEY,
            at      INTEGER NOT NULL,
            service TEXT    NOT NULL,
            grp     TEXT    NOT NULL,
            bytes   INTEGER NOT NULL,
            objects INTEGER NOT NULL,
            reason  TEXT    NOT NULL,
            user_id INTEGER
        );
        CREATE INDEX manage_removals_at ON manage_removals(at);
        """),
        // tiny groups were measured too, and read a few KB "slower than the LAN"; that was noise
        new("manage-002", "DELETE FROM manage_speed WHERE bytes < 64000000 AND seconds < 20;"),
    ];

    public static IServiceCollection AddManage(this IServiceCollection services)
    {
        services.AddSingleton<StorageIndex>();
        services.AddSingleton<RemovalLog>();
        services.AddSingleton<DiskGate>();
        services.AddSingleton<SpeedCheck>();
        services.AddSingleton<IntegrityCheck>();
        services.AddSingleton<StorageJobs>();
        services.AddHostedService(sp => sp.GetRequiredService<StorageJobs>());
        services.AddSingleton<Tidy>();
        services.AddHostedService(sp => sp.GetRequiredService<Tidy>());
        services.AddSingleton<DeviceBook>();
        services.AddHostedService(sp => sp.GetRequiredService<DeviceBook>());
        return services;
    }

    public static IEndpointRouteBuilder MapManage(this IEndpointRouteBuilder app)
    {
        // created now, not on first use: it records evictions from the first minute on
        app.ServiceProvider.GetRequiredService<RemovalLog>();
        ManageEndpoints.Map(app);
        return app;
    }
}

using Gamestash.Import;
using Gamestash.Metrics;
using Gamestash.Proxy;

namespace Gamestash.Health;

/// <summary>/api/health, the folder check before anything starts, and the summary in the log at start.</summary>
public static class HealthFeature
{
    public static IServiceCollection AddHealth(this IServiceCollection services)
    {
        services.AddSingleton<HealthProbe>();
        return services;
    }

    public static IEndpointRouteBuilder MapHealth(this IEndpointRouteBuilder app)
    {
        // version and source for the UI, checks for Docker's HEALTHCHECK (503 turns the container unhealthy)
        app.MapGet("/api/health", (GamestashConfig c, HealthProbe probe) =>
        {
            var r = probe.Check();
            var body = new
            {
                Status = r.Ok ? "ok" : "error",
                c.Version,
                c.Source,
                Checks = new { r.Database, r.DataDir, r.CacheDir },
            };
            return r.Ok ? Results.Json(body) : Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable);
        });
        return app;
    }

    /// <summary>
    /// Data and cache folder have to be writable before anything opens them. Without this the first sign
    /// is a stack trace from deep inside SQLite or the cache; this says which folder and what to do.
    /// </summary>
    public static bool FoldersUsable(GamestashConfig config, ILogger log)
    {
        var ok = true;
        foreach (var (dir, env) in new[] { (config.DataDir, "GAMESTASH_DATA_DIR"), (config.CacheDir, "GAMESTASH_CACHE_DIR") })
        {
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // reported below as missing
            }
            var state = HealthProbe.Folder(dir);
            if (state == "ok") continue;
            ok = false;
            log.LogCritical(
                "Folder {Dir} ({Env}) is {State}. Gamestash runs as {User} and needs to create files there: check the volume mapping and the folder's owner (Unraid: nobody:users, 99:100).",
                dir, env, state == "missing" ? "missing and cannot be created" : "not writable", User());
        }
        return ok;
    }

    /// <summary>The settings in effect, without secrets, so a support question starts with the facts.</summary>
    public static void LogSummary(IServiceProvider services, ILogger log)
    {
        var c = services.GetRequiredService<GamestashConfig>();
        var env = services.GetRequiredService<IConfiguration>();
        var store = services.GetRequiredService<CacheStore>();
        var metrics = services.GetRequiredService<MetricsOptions>();
        var import = services.GetService<ImportOptions>();
        log.LogInformation("Gamestash {Version} · web UI on port {Port} · cache on port {CachePort} in {CacheDir} · data in {DataDir}",
            c.Version, c.WebPort, c.CachePort, c.CacheDir, c.DataDir);
        var limit = store.LimitOverride > 0 ? $"{Gb(store.LimitOverride)} (set in the UI)"
            : c.CacheMaxBytes > 0 ? $"{Gb(c.CacheMaxBytes)} (GAMESTASH_CACHE_MAX_GB)"
            : "disk minus 5 %";
        log.LogInformation(
            "Cache limit {Limit}, now {Used} used · HTTPS passthrough {Https} · upstream DNS {Dns} · update check {Update} · LanCache import {Import} · metrics {Metrics} · secret key from {Key} · server language {Lang} · running as {User}",
            limit, Gb(store.UsedBytes),
            c.HttpsPort > 0 ? $"on port {c.HttpsPort}" : "off",
            string.Join(", ", c.UpstreamDns),
            // off for dev builds too: there is no version to compare
            services.GetRequiredService<Updates.UpdateChecker>().Enabled ? "on" : "off",
            import?.Dir ?? "off",
            !metrics.Enabled ? "off" : metrics.Token is null ? "on /metrics, no token" : "on /metrics with token",
            env["GAMESTASH_SECRET_KEY"] is { Length: > 0 } ? "GAMESTASH_SECRET_KEY" : "secret.key in the data folder",
            services.GetService<Texts.ServerLanguage>()?.Current ?? "de",
            User());

        // entries of GAMESTASH_UPSTREAM_DNS that aren't an address were left out (see GamestashConfig)
        var dropped = (env["GAMESTASH_UPSTREAM_DNS"] ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !c.UpstreamDns.Contains(s)).ToArray();
        if (dropped.Length > 0)
            log.LogWarning("GAMESTASH_UPSTREAM_DNS: {Entries} is not an IP address and is ignored; using {Dns}", string.Join(", ", dropped), string.Join(", ", c.UpstreamDns));

        // no account yet: the first one needs the setup code, and the log is where the owner finds it
        if (!services.GetRequiredService<Users.UserStore>().Any())
        {
            var setup = services.GetRequiredService<Auth.SetupCode>();
            if (setup.Preset)
                log.LogWarning("No account yet. Open the web UI on port {Port} and create the first account with the setup code from GAMESTASH_SETUP_CODE.", c.WebPort);
            else
                log.LogWarning("No account yet. Open the web UI on port {Port} and create the first account with this setup code: {Code}", c.WebPort, setup.Code);
        }
    }

    private static string Gb(long bytes) => $"{bytes / 1e9:0.#} GB";

    /// <summary>"uid 99, gid 100" in a Linux container; the user name elsewhere.</summary>
    private static string User()
    {
        try
        {
            if (OperatingSystem.IsLinux() && File.Exists("/proc/self/status"))
            {
                string? uid = null, gid = null;
                foreach (var line in File.ReadLines("/proc/self/status"))
                {
                    if (line.StartsWith("Uid:", StringComparison.Ordinal)) uid = line.Split('\t', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
                    else if (line.StartsWith("Gid:", StringComparison.Ordinal)) gid = line.Split('\t', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
                }
                if (uid is not null) return $"uid {uid}, gid {gid}";
            }
        }
        catch (IOException)
        {
            // fall back to the name
        }
        return Environment.UserName;
    }
}

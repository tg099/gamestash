using System.Collections.Concurrent;
using System.Diagnostics;
using Dapper;
using Gamestash.Data;
using Gamestash.Epic;
using Gamestash.Extras.HomeAssistant;
using Gamestash.Manage;
using Gamestash.Prefill;
using Gamestash.Proxy;
using Gamestash.Steam;
using Gamestash.Updates;

namespace Gamestash.Metrics;

/// <summary>
/// Gathers the numbers for /metrics from the same services the UI and Home Assistant read. Live values
/// (speeds, queue, game mode) are read on every scrape; what needs a pass over the cache index (stored
/// bytes per platform, speed check results) is kept for a minute, so a scrape every 15 s costs nothing.
/// </summary>
public sealed class MetricsCollector(
    GamestashConfig config,
    Db db,
    CacheStore store,
    Traffic traffic,
    UpdateChecker updates,
    IServiceProvider services,
    TimeProvider time,
    ILogger<MetricsCollector> log)
{
    internal static TimeSpan IndexFresh = TimeSpan.FromSeconds(60);

    private static readonly long StartedAt = new DateTimeOffset(Process.GetCurrentProcess().StartTime).ToUnixTimeSeconds();

    private readonly Lock _lock = new();
    private (DateTimeOffset At, IndexNumbers Numbers)? _index;
    // counters never go back: the traffic totals briefly dip while the minute's counts are written to the
    // database, which Prometheus would take for a restart
    private readonly ConcurrentDictionary<(string Service, string Source), long> _served = new();

    private sealed record ServiceRow(string Service, long Bytes, long Objects, long Slices);

    private sealed record IndexNumbers(IReadOnlyList<ServiceRow> Services, int Measured, int Slow, double? Slowest, long? LastMeasured);

    public string Collect()
    {
        var m = new Exposition();
        Build(m);
        Cache(m);
        Served(m);
        Live(m);
        Prefill(m);
        Accounts(m);
        Checks(m);
        return m.ToString();
    }

    private void Build(Exposition m)
    {
        m.Gauge("gamestash_build_info", "Gamestash version; always 1.").Sample(1, ("version", config.Version));
        m.Gauge("gamestash_start_time_seconds", "When Gamestash started, unix seconds.").Sample(StartedAt);
        var u = updates.Current();
        m.Gauge("gamestash_update_available", "1 if a newer release is out (only with the update check on).").Sample(u.Available);
    }

    private void Cache(Exposition m)
    {
        var (diskTotal, diskFree) = store.Disk();
        m.Gauge("gamestash_cache_used_bytes", "Bytes stored in the cache.").Sample(store.UsedBytes);
        m.Gauge("gamestash_cache_limit_bytes", "How much the cache may hold (setting, environment or disk).").Sample(store.LimitBytes);
        m.Gauge("gamestash_disk_size_bytes", "Size of the file system the cache is on.").Sample(diskTotal);
        m.Gauge("gamestash_disk_free_bytes", "Free space on the file system the cache is on.").Sample(diskFree);

        var index = Index();
        m.Gauge("gamestash_cache_service_bytes", "Bytes stored per platform (refreshed every minute).");
        foreach (var s in index.Services) m.Sample(s.Bytes, ("service", s.Service));
        m.Gauge("gamestash_cache_objects", "Files stored per platform (refreshed every minute).");
        foreach (var s in index.Services) m.Sample(s.Objects, ("service", s.Service));
        m.Gauge("gamestash_cache_slices", "1 MiB slices stored per platform (refreshed every minute).");
        foreach (var s in index.Services) m.Sample(s.Slices, ("service", s.Service));
    }

    private void Served(Exposition m)
    {
        m.Counter("gamestash_served_bytes_total", "Bytes sent to PCs, by platform and where they came from (cache or internet). Prefill is not counted.");
        foreach (var (service, (hit, miss)) in traffic.TotalsByService().OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            m.Sample(Monotonic(service, "cache", hit), ("service", service), ("source", "cache"));
            m.Sample(Monotonic(service, "internet", miss), ("service", service), ("source", "internet"));
        }
    }

    private long Monotonic(string service, string source, long value) =>
        _served.AddOrUpdate((service, source), value, (_, old) => Math.Max(old, value));

    private void Live(Exposition m)
    {
        var now = traffic.Current;
        var clients = now.Sessions.Where(s => !string.Equals(s.Client, PrefillEngine.Client, StringComparison.OrdinalIgnoreCase)).ToList();
        m.Gauge("gamestash_client_bytes_per_second", "What PCs are receiving right now, by source.")
            .Sample(clients.Sum(s => s.HitSpeed), ("source", "cache"))
            .Sample(clients.Sum(s => s.MissSpeed), ("source", "internet"));
        m.Gauge("gamestash_internet_bytes_per_second", "Download from the internet right now, prefill included.").Sample(now.InternetSpeed);
        m.Gauge("gamestash_internet_line_bytes_per_second", "Learned speed of the internet line (0 until measured).").Sample(traffic.LineBytesPerSecond);
        m.Gauge("gamestash_active_downloads", "Downloads by PCs running right now (one per PC, platform and depot).").Sample(clients.Count(s => s.Active));
    }

    private void Prefill(Exposition m)
    {
        if (services.GetService<GameMode>() is { } gameMode)
        {
            var sources = gameMode.Sources;
            m.Gauge("gamestash_game_mode", "1 while game mode pauses downloads from the internet.").Sample(sources.Count > 0);
            m.Gauge("gamestash_game_mode_sources", "How many sources hold game mode on (people, Steam, Home Assistant).").Sample(sources.Count);
        }
        if (services.GetService<PrefillStore>() is not { } queue || services.GetService<PrefillEngine>() is not { } engine) return;

        var open = queue.Open();
        m.Gauge("gamestash_prefill_jobs", "Open download jobs by state.");
        foreach (var state in new[] { JobStates.Waiting, JobStates.Running, JobStates.Paused })
            m.Sample(open.Count(j => j.State == state), ("state", state));
        m.Gauge("gamestash_prefill_remaining_bytes", "Bytes the open jobs (not paused) still need from the internet.")
            .Sample(open.Where(j => j.State != JobStates.Paused).Sum(engine.Needed));

        // the same states the Downloads page shows
        var gate = engine.Current;
        var status = gate.Open ? (engine.Connections > 0 ? "running" : "starting") : gate.Reason == "idle" ? "idle" : "paused";
        m.Gauge("gamestash_prefill_status", "Download engine state; the current one is 1.");
        foreach (var s in new[] { "running", "starting", "idle", "paused" }) m.Sample(s == status, ("status", s));
        m.Gauge("gamestash_prefill_paused", "Why the engine waits; the current reason is 1.");
        foreach (var r in new[] { "game_mode", "window", "daily", "live", "offline", "storage" }) m.Sample(!gate.Open && gate.Reason == r, ("reason", r));
        m.Gauge("gamestash_prefill_bytes_per_second", "Download speed of the engine right now.").Sample(engine.Speed);
        m.Gauge("gamestash_prefill_connections", "Parallel connections of the engine right now.").Sample(engine.Connections);
    }

    private void Accounts(Exposition m)
    {
        if (services.GetService<SteamStore>() is { } steam && services.GetService<SteamAccounts>() is { } connections)
        {
            var states = steam.Accounts()
                .Select(a => a.TokenInvalid ? Connection.SignInAgain : connections.StateOf(a.Id).State)
                .ToList();
            m.Gauge("gamestash_steam_accounts", "Linked Steam accounts by connection state.");
            foreach (var (state, label) in new[] { (Connection.Connected, "connected"), (Connection.Connecting, "connecting"), (Connection.Offline, "offline"), (Connection.SignInAgain, "sign_in_again") })
                m.Sample(states.Count(s => s == state), ("state", label));
        }
        if (services.GetService<EpicAccounts>() is { } epic)
        {
            var all = epic.All();
            m.Gauge("gamestash_epic_accounts", "Linked Epic accounts by state.")
                .Sample(all.Count(a => !a.TokenInvalid), ("state", "ok"))
                .Sample(all.Count(a => a.TokenInvalid), ("state", "sign_in_again"));
        }
        if (services.GetService<HaBridge>() is { } ha)
            m.Gauge("gamestash_homeassistant_connected", "1 while connected to the MQTT broker for Home Assistant.").Sample(ha.Status.Status == "connected");
    }

    private void Checks(Exposition m)
    {
        if (services.GetService<IntegrityCheck>()?.Last is { } r)
        {
            m.Gauge("gamestash_integrity_last_run_timestamp_seconds", "When the last integrity check finished, unix seconds.").Sample(r.FinishedAt);
            m.Gauge("gamestash_integrity_checked_slices", "Slices the last integrity check looked at.").Sample(r.CheckedSlices);
            m.Gauge("gamestash_integrity_problems", "What the last integrity check found, by kind (files for orphan/temp, slices otherwise).")
                .Sample(r.Missing, ("kind", "missing"))
                .Sample(r.WrongSize, ("kind", "wrong_size"))
                .Sample(r.Orphans, ("kind", "orphan"))
                .Sample(r.TempFiles, ("kind", "temp"));
        }
        var index = Index();
        if (index.LastMeasured is null) return;
        m.Gauge("gamestash_speedcheck_last_run_timestamp_seconds", "When a disk speed check last measured a group, unix seconds.").Sample(index.LastMeasured.Value);
        m.Gauge("gamestash_speedcheck_groups", "Cached groups (depots, hosts) with a speed check result.").Sample(index.Measured);
        m.Gauge("gamestash_speedcheck_slow_groups", "Groups that came off the disk slower than the LAN needs (2.5 Gbit/s).").Sample(index.Slow);
        m.Gauge("gamestash_speedcheck_slowest_bytes_per_second", "Read speed of the slowest measured group.").Sample(index.Slowest ?? 0);
    }

    /// <summary>The numbers that need a pass over the cache index, kept for <see cref="IndexFresh"/>.</summary>
    private IndexNumbers Index()
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            if (_index is { } c && now - c.At < IndexFresh) return c.Numbers;
            try
            {
                var numbers = LoadIndex();
                _index = (now, numbers);
                return numbers;
            }
            catch (Microsoft.Data.Sqlite.SqliteException e)
            {
                // a busy database: the last numbers are better than a failed scrape
                log.LogWarning(e, "Metrics: cache index not readable");
                if (_index is { } old) return old.Numbers;
                return new IndexNumbers([], 0, 0, null, null);
            }
        }
    }

    private IndexNumbers LoadIndex()
    {
        List<ServiceRow> rows;
        using (var c = db.Open())
            rows = c.Query<(string Service, long Bytes, long Objects, long Slices)>(
                    "SELECT service, SUM(stored_bytes), COUNT(*), SUM(slice_count) FROM cache_objects WHERE stored_bytes > 0 GROUP BY service ORDER BY service")
                .Select(r => new ServiceRow(r.Service, r.Bytes, r.Objects, r.Slices)).ToList();

        // speed check results of groups that are still there, counted as the Storage page does
        if (services.GetService<StorageIndex>() is not { } index) return new IndexNumbers(rows, 0, 0, null, null);
        var speeds = index.Speeds();
        var measured = index.Groups().Select(g => speeds.GetValueOrDefault((g.Service, g.Group))).OfType<SpeedResult>().ToList();
        return new IndexNumbers(
            rows,
            measured.Count,
            measured.Count(x => !x.MaybeCached && x.BytesPerSecond < SpeedCheck.LanBytesPerSecond),
            measured.Count > 0 ? measured.Min(x => x.BytesPerSecond) : null,
            measured.Count > 0 ? measured.Max(x => x.MeasuredAt) : null);
    }
}

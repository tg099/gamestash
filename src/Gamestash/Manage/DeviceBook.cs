using System.Collections.Frozen;
using Dapper;
using Gamestash.Data;
using Gamestash.Proxy;

namespace Gamestash.Manage;

/// <summary>A PC the cache has seen, with what it got from the cache and from the internet.</summary>
public sealed record DeviceView(string Ip, string? Name, long HitBytes, long MissBytes, long FirstSeen, long LastSeen);

/// <summary>
/// Remembers every PC that downloaded through the cache (by IP address) with running totals, and the
/// names admins give them ("Sams PC"). The counting itself happens in <see cref="Traffic"/>; this
/// collects it every half minute.
/// </summary>
public sealed class DeviceBook(Db db, Traffic traffic, TimeProvider time, ILogger<DeviceBook> log) : BackgroundService
{
    private readonly Lock _flush = new();
    private volatile FrozenDictionary<string, string>? _names;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                Flush();
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Device totals not saved");
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Flush();
    }

    /// <summary>Writes what was counted since last time.</summary>
    public void Flush()
    {
        lock (_flush)
        {
            try
            {
                // only PCs that got bytes: a heartbeat alone is no download, and a forgotten PC stays forgotten
                var counts = traffic.TakeDevices().Where(d => d.Hit + d.Miss > 0).ToList();
                if (counts.Count == 0) return;
                using var c = db.Open();
                using var tx = c.BeginTransaction();
                foreach (var d in counts)
                    c.Execute(
                        """
                        INSERT INTO manage_devices (ip, hit_bytes, miss_bytes, first_seen, last_seen) VALUES (@Client, @Hit, @Miss, @LastSeen, @LastSeen)
                        ON CONFLICT(ip) DO UPDATE SET hit_bytes = hit_bytes + @Hit, miss_bytes = miss_bytes + @Miss, last_seen = MAX(last_seen, @LastSeen)
                        """, d, tx);
                tx.Commit();
            }
            catch (Microsoft.Data.Sqlite.SqliteException e)
            {
                log.LogWarning(e, "Device totals not saved");
            }
        }
    }

    public IReadOnlyList<DeviceView> List()
    {
        Flush();
        using var c = db.Open();
        return c.Query<DeviceView>(
            "SELECT ip AS Ip, name AS Name, hit_bytes AS HitBytes, miss_bytes AS MissBytes, first_seen AS FirstSeen, last_seen AS LastSeen FROM manage_devices ORDER BY last_seen DESC").AsList();
    }

    /// <summary>IP → name, for showing names instead of addresses (live view, downloads).</summary>
    public FrozenDictionary<string, string> Names()
    {
        if (_names is { } n) return n;
        using var c = db.Open();
        return _names = c.Query<(string, string)>("SELECT ip, name FROM manage_devices WHERE name IS NOT NULL")
            .ToFrozenDictionary(r => r.Item1, r => r.Item2);
    }

    /// <summary>Names a PC (null or empty removes the name). False if the address was never seen.</summary>
    public bool Rename(string ip, string? name)
    {
        Flush();
        using var c = db.Open();
        var ok = c.Execute("UPDATE manage_devices SET name = @name WHERE ip = @ip", new { ip, name = string.IsNullOrWhiteSpace(name) ? null : name.Trim() }) > 0;
        _names = null;
        return ok;
    }

    public void Forget(string ip)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM manage_devices WHERE ip = @ip", new { ip });
        _names = null;
    }
}

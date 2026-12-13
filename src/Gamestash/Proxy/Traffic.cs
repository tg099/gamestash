using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dapper;
using Gamestash.Data;

namespace Gamestash.Proxy;

/// <summary>
/// What is being downloaded right now and what came from where. A Steam download is thousands of small
/// requests; they are grouped into one session per PC, platform and depot, which is what the UI shows.
/// Also learns how fast the internet line is, to tell how much waiting the cache saved.
/// </summary>
public sealed partial class Traffic(Db db, Settings settings, TimeProvider time, ILogger<Traffic> log) : BackgroundService
{
    private const string LineKey = "traffic.line_bytes_per_second";
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<(string Day, string Service), Counter> _daily = new();
    private readonly ConcurrentDictionary<string, Counter> _unknown = new();
    private readonly ConcurrentDictionary<string, Device> _devices = new();
    private readonly ConcurrentQueue<SessionView> _recent = new();
    private long _upstreamBytes;
    private int _upstreamActive;
    private double _line = settings.Get<double>(LineKey);
    private volatile Snapshot _snapshot = Snapshot.Empty;

    /// <summary>Learned speed of the internet line in bytes per second (0 until measured).</summary>
    public double LineBytesPerSecond => Volatile.Read(ref _line);

    public Snapshot Current => _snapshot;

    public sealed class Counter
    {
        public long Hit;
        public long Miss;
        public long Requests;
    }

    /// <summary>Bytes per PC since the last <see cref="TakeDevices"/>, for whoever keeps per-device totals.</summary>
    public sealed class Device
    {
        public long Hit;
        public long Miss;
        public long LastSeen;
    }

    public sealed record DeviceBytes(string Client, long Hit, long Miss, long LastSeen);

    public sealed class Session(string client, string service, string group, string host, long started)
    {
        public string Client { get; } = client;
        public string Service { get; } = service;
        public string Group { get; } = group;
        public string Host { get; } = host;
        public long Started { get; } = started;
        public long Hit;
        public long Miss;
        public int Active;
        public long LastSeen = started;
        // for speeds: bytes at the previous sample, and the smoothed rates
        public long PrevHit;
        public long PrevMiss;
        public double HitRate;
        public double MissRate;
    }

    public sealed record SessionView(string Client, string Service, string Group, string Host, long Started, long LastSeen,
        long BytesHit, long BytesMiss, double HitSpeed, double MissSpeed, bool Active);

    public sealed record Snapshot(IReadOnlyList<SessionView> Sessions, IReadOnlyList<SessionView> Recent, double ServedSpeed, double InternetSpeed, double LineSpeed, double ClientServedSpeed = 0)
    {
        public static readonly Snapshot Empty = new([], [], 0, 0, 0, 0);
    }

    private string Today => time.GetLocalNow().ToString("yyyy-MM-dd");
    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>
    /// A client request starts; bytes it sends are counted on the returned scope. <paramref name="daily"/>
    /// false: shown live, but not part of the daily hit/miss statistics (Gamestash's own prefill).
    /// </summary>
    public Scope Begin(string client, string service, string host, string uri, bool daily = true)
    {
        var group = CacheGroups.Of(service, host, uri);
        var key = $"{client}|{service}|{group}";
        Session s;
        while (true)
        {
            s = _sessions.GetOrAdd(key, _ => new Session(client, service, group, host, Now));
            var cur = Volatile.Read(ref s.Active);
            if (cur < 0)
            {
                _sessions.TryRemove(new KeyValuePair<string, Session>(key, s));
                continue;
            }
            if (Interlocked.CompareExchange(ref s.Active, cur + 1, cur) == cur) break;
        }
        Volatile.Write(ref s.LastSeen, Now);
        var day = daily ? _daily.GetOrAdd((Today, service), _ => new Counter()) : new Counter();
        Interlocked.Increment(ref day.Requests);
        var device = _devices.GetOrAdd(client, _ => new Device());
        Volatile.Write(ref device.LastSeen, Now);
        return new Scope(this, s, day, device);
    }

    public sealed class Scope(Traffic owner, Session session, Counter day, Device device) : IDisposable
    {
        public void Hit(long bytes)
        {
            Interlocked.Add(ref session.Hit, bytes);
            Interlocked.Add(ref day.Hit, bytes);
            Interlocked.Add(ref device.Hit, bytes);
        }

        public void Miss(long bytes)
        {
            Interlocked.Add(ref session.Miss, bytes);
            Interlocked.Add(ref day.Miss, bytes);
            Interlocked.Add(ref device.Miss, bytes);
        }

        public void Dispose()
        {
            Volatile.Write(ref session.LastSeen, owner.Now);
            Interlocked.Decrement(ref session.Active);
        }
    }

    /// <summary>What each PC got since the last call (cache and internet), resetting the counters.</summary>
    public IReadOnlyList<DeviceBytes> TakeDevices()
    {
        var list = new List<DeviceBytes>();
        foreach (var (client, d) in _devices)
        {
            var hit = Interlocked.Exchange(ref d.Hit, 0);
            var miss = Interlocked.Exchange(ref d.Miss, 0);
            var seen = Volatile.Read(ref d.LastSeen);
            // quiet for a day: drop the entry so the dictionary doesn't grow with every address ever seen
            if (hit == 0 && miss == 0 && Now - seen > 86400) _devices.TryRemove(client, out _);
            list.Add(new DeviceBytes(client, hit, miss, seen));
        }
        return list;
    }

    /// <summary>Bytes arriving from the internet (counted for the line speed).</summary>
    public void Upstream(long bytes) => Interlocked.Add(ref _upstreamBytes, bytes);

    public void UpstreamStarted() => Interlocked.Increment(ref _upstreamActive);

    public void UpstreamEnded() => Interlocked.Decrement(ref _upstreamActive);

    /// <summary>Traffic for a host that isn't on the cache list: passed through, and shown to admins.</summary>
    public void Unknown(string host, long bytes)
    {
        var c = _unknown.GetOrAdd(host.ToLowerInvariant(), _ => new Counter());
        Interlocked.Add(ref c.Miss, bytes);
        Interlocked.Increment(ref c.Requests);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        long lastUpstream = 0;
        var tick = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var up = Interlocked.Read(ref _upstreamBytes);
                var internet = up - lastUpstream;
                lastUpstream = up;
                Learn(internet);
                Sample(internet);
                if (++tick % 30 == 0) Flush();
            }
            catch (Exception e)
            {
                // the live view and the statistics carry on with the next second
                log.LogWarning(e, "Traffic sample failed");
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Flush();
    }

    /// <summary>
    /// The line speed is learned from seconds in which several downloads ran from the internet at once
    /// (then the line, not one slow server, is the limit). A slow moving average keeps it steady.
    /// </summary>
    private void Learn(long bytesThisSecond)
    {
        if (Volatile.Read(ref _upstreamActive) < 4 || bytesThisSecond <= 0) return;
        var cur = Volatile.Read(ref _line);
        Volatile.Write(ref _line, cur <= 0 ? bytesThisSecond : cur * 0.97 + bytesThisSecond * 0.03);
    }

    private void Sample(long internet)
    {
        var now = Now;
        var live = new List<SessionView>();
        double served = 0;
        double clientServed = 0;
        foreach (var (key, s) in _sessions)
        {
            var hit = Interlocked.Read(ref s.Hit);
            var miss = Interlocked.Read(ref s.Miss);
            s.HitRate = s.HitRate * 0.5 + (hit - s.PrevHit) * 0.5;
            s.MissRate = s.MissRate * 0.5 + (miss - s.PrevMiss) * 0.5;
            s.PrevHit = hit;
            s.PrevMiss = miss;
            var lastSeen = Volatile.Read(ref s.LastSeen);
            var active = Volatile.Read(ref s.Active);
            var view = new SessionView(s.Client, s.Service, s.Group, s.Host, s.Started, lastSeen, hit, miss, s.HitRate, s.MissRate, active > 0);
            if (active == 0 && now - lastSeen > Idle.TotalSeconds && Interlocked.CompareExchange(ref s.Active, -1, 0) == 0)
            {
                if (_sessions.TryRemove(new KeyValuePair<string, Session>(key, s)) && hit + miss > 0)
                {
                    _recent.Enqueue(view with { HitSpeed = 0, MissSpeed = 0, Active = false });
                    while (_recent.Count > 20) _recent.TryDequeue(out _);
                }
                continue;
            }
            var rate = s.HitRate + s.MissRate;
            served += rate;
            if (!string.Equals(s.Client, "prefill", StringComparison.OrdinalIgnoreCase)) clientServed += rate;
            live.Add(view);
        }
        live.Sort((a, b) => (b.HitSpeed + b.MissSpeed).CompareTo(a.HitSpeed + a.MissSpeed));
        _snapshot = new Snapshot(live, _recent.Reverse().ToArray(), served, internet, Volatile.Read(ref _line), clientServed);
    }

    private void Flush()
    {
        // taken out of the counters first; if the write fails they go back, so nothing is lost
        var days = new List<(string Day, string Service, Counter N, long Hit, long Miss)>();
        foreach (var ((day, service), n) in _daily)
            days.Add((day, service, n, Interlocked.Exchange(ref n.Hit, 0), Interlocked.Exchange(ref n.Miss, 0)));
        var hosts = new List<(string Host, Counter N, long Bytes, long Requests)>();
        foreach (var (host, n) in _unknown)
            hosts.Add((host, n, Interlocked.Exchange(ref n.Miss, 0), Interlocked.Exchange(ref n.Requests, 0)));
        try
        {
            using var c = db.Open();
            using var tx = c.BeginTransaction();
            foreach (var (day, service, _, hit, miss) in days)
            {
                if (hit == 0 && miss == 0) continue;
                c.Execute(
                    """
                    INSERT INTO traffic_daily (day, service, hit_bytes, miss_bytes) VALUES (@day, @service, @hit, @miss)
                    ON CONFLICT(day, service) DO UPDATE SET hit_bytes = hit_bytes + @hit, miss_bytes = miss_bytes + @miss
                    """,
                    new { day, service, hit, miss }, tx);
            }
            var now = Now;
            foreach (var (host, _, bytes, requests) in hosts)
            {
                if (requests == 0) continue;
                c.Execute(
                    """
                    INSERT INTO unknown_hosts (host, bytes, requests, first_seen, last_seen) VALUES (@host, @bytes, @requests, @now, @now)
                    ON CONFLICT(host) DO UPDATE SET bytes = bytes + @bytes, requests = requests + @requests, last_seen = @now
                    """,
                    new { host, bytes, requests, now }, tx);
            }
            tx.Commit();
            // past days are written: their counters go
            var today = Today;
            foreach (var (day, service, n, _, _) in days)
                if (day != today && Interlocked.Read(ref n.Hit) == 0 && Interlocked.Read(ref n.Miss) == 0)
                    _daily.TryRemove(new KeyValuePair<(string, string), Counter>((day, service), n));
            // hosts quiet since the last write too, so the dictionary doesn't keep every host ever seen
            foreach (var (host, n, _, requests) in hosts)
                if (requests == 0 && Interlocked.Read(ref n.Requests) == 0 && Interlocked.Read(ref n.Miss) == 0)
                    _unknown.TryRemove(new KeyValuePair<string, Counter>(host, n));
            var line = Volatile.Read(ref _line);
            if (line > 0) settings.Set(LineKey, line);
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            log.LogWarning(e, "Traffic statistics not saved");
            foreach (var (_, _, n, hit, miss) in days)
            {
                Interlocked.Add(ref n.Hit, hit);
                Interlocked.Add(ref n.Miss, miss);
            }
            foreach (var (_, n, bytes, requests) in hosts)
            {
                Interlocked.Add(ref n.Miss, bytes);
                Interlocked.Add(ref n.Requests, requests);
            }
        }
    }

    /// <summary>Totals from the database plus what hasn't been written yet.</summary>
    public (long Hit, long Miss) Totals(string? since = null)
    {
        using var c = db.Open();
        var (hit, miss) = c.QuerySingle<(long, long)>(
            "SELECT COALESCE(SUM(hit_bytes), 0), COALESCE(SUM(miss_bytes), 0) FROM traffic_daily WHERE @since IS NULL OR day >= @since",
            new { since });
        foreach (var ((day, _), n) in _daily)
            if (since is null || string.CompareOrdinal(day, since) >= 0)
            {
                hit += Interlocked.Read(ref n.Hit);
                miss += Interlocked.Read(ref n.Miss);
            }
        return (hit, miss);
    }

    /// <summary>All-time totals per platform, the database plus what hasn't been written yet (metrics).</summary>
    public Dictionary<string, (long Hit, long Miss)> TotalsByService()
    {
        using var c = db.Open();
        var totals = c.Query<(string Service, long Hit, long Miss)>(
                "SELECT service, COALESCE(SUM(hit_bytes), 0), COALESCE(SUM(miss_bytes), 0) FROM traffic_daily GROUP BY service")
            .ToDictionary(r => r.Service, r => (r.Hit, r.Miss));
        foreach (var ((_, service), n) in _daily)
        {
            var (hit, miss) = totals.GetValueOrDefault(service);
            totals[service] = (hit + Interlocked.Read(ref n.Hit), miss + Interlocked.Read(ref n.Miss));
        }
        return totals;
    }

    public string Day(int daysAgo) =>time.GetLocalNow().AddDays(-daysAgo).ToString("yyyy-MM-dd");
}

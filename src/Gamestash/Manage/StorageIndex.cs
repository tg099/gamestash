using Dapper;
using Gamestash.Data;
using Gamestash.Games;
using Gamestash.Proxy;

namespace Gamestash.Manage;

/// <summary>One cache group (Steam depot, else host) with what it takes up.</summary>
public sealed record GroupStat(string Service, string Group, long Bytes, long Files, long LastUsed, long FirstStored)
{
    // for Dapper: with an empty cache SQLite reports no column types, so matching the positional
    // constructor fails; with this one Dapper sets the properties instead
    public GroupStat() : this("", "", 0, 0, 0, 0) { }
}

/// <summary>Speed check result of a group: how fast its files came off the disk.</summary>
public sealed record SpeedResult(long Bytes, double Seconds, bool MaybeCached, long MeasuredAt)
{
    public double BytesPerSecond => Seconds > 0 ? Bytes / Seconds : 0;
}

/// <summary>A group as the UI lists it: its numbers and the last speed check.</summary>
public sealed record GroupView(string Group, long Bytes, long Files, long LastUsed, long FirstStored, SpeedResult? Speed);

/// <summary>
/// One line in the storage browser: a game with all its groups if the catalog knows it, else one group.
/// Key is "game:{id}" or "group:{group}".
/// </summary>
public sealed record StorageItem(string Key, string? GameId, string? Name, string? ImageUrl, long Bytes, long Files, long LastUsed, long FirstStored, IReadOnlyList<GroupView> Groups);

/// <summary>What would go: the selected groups, their size and how long the internet line would need to bring them back.</summary>
public sealed record Preview(string Service, IReadOnlyList<string> Groups, long Bytes, long Files, double? RedownloadSeconds, double LineSpeed);

/// <summary>
/// What is stored, by platform and group. Adding up millions of index rows takes a moment, so the totals
/// are kept for a minute (and dropped after every delete or eviction).
/// </summary>
public sealed class StorageIndex(Db db, IGameCatalog catalog, Traffic traffic, TimeProvider time)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);
    private (DateTimeOffset At, IReadOnlyList<GroupStat> Groups)? _snapshot;
    private readonly Lock _lock = new();

    public IReadOnlyList<GroupStat> Groups()
    {
        lock (_lock)
        {
            if (_snapshot is { } s && time.GetUtcNow() - s.At < Fresh) return s.Groups;
        }
        using var c = db.Open();
        var groups = c.Query<GroupStat>(
            """
            SELECT service AS Service, grp AS "Group", SUM(stored_bytes) AS Bytes, COUNT(*) AS Files,
                   MAX(last_access) AS LastUsed, MIN(created_at) AS FirstStored
            FROM cache_objects WHERE stored_bytes > 0 GROUP BY service, grp
            """).AsList();
        lock (_lock) _snapshot = (time.GetUtcNow(), groups);
        return groups;
    }

    public void Invalidate()
    {
        lock (_lock) _snapshot = null;
    }

    public Dictionary<(string, string), SpeedResult> Speeds(string? service = null)
    {
        using var c = db.Open();
        return c.Query<(string Service, string Group, long Bytes, double Seconds, long MaybeCached, long MeasuredAt)>(
                "SELECT service, grp, bytes, seconds, maybe_cached, measured_at FROM manage_speed WHERE @service IS NULL OR service = @service",
                new { service })
            .ToDictionary(r => (r.Service, r.Group), r => new SpeedResult(r.Bytes, r.Seconds, r.MaybeCached != 0, r.MeasuredAt));
    }

    /// <summary>Groups of one platform, the ones of the same game put together under the game.</summary>
    public IReadOnlyList<StorageItem> Items(string service) =>
        ItemsOf(service, Groups().Where(g => g.Service == service), Speeds(service));

    public IReadOnlyList<StorageItem> ItemsOf(string service, IEnumerable<GroupStat> groups, Dictionary<(string, string), SpeedResult>? speeds = null)
    {
        var items = new List<StorageItem>();
        foreach (var byGame in groups.GroupBy(g => catalog.ForGroup(service, g.Group)?.Id ?? "\0" + g.Group))
        {
            var list = byGame.OrderByDescending(g => g.Bytes).ToList();
            var views = list.Select(g => new GroupView(g.Group, g.Bytes, g.Files, g.LastUsed, g.FirstStored, speeds?.GetValueOrDefault((service, g.Group)))).ToList();
            var game = catalog.ForGroup(service, list[0].Group);
            items.Add(new StorageItem(
                game is null ? $"group:{list[0].Group}" : $"game:{game.Id}",
                game?.Id, game?.Name, game?.ImageUrl,
                list.Sum(g => g.Bytes), list.Sum(g => g.Files), list.Max(g => g.LastUsed), list.Min(g => g.FirstStored), views));
        }
        return items.OrderByDescending(i => i.Bytes).ToList();
    }

    /// <summary>
    /// The groups a selection means: a game (all its groups, also cached ones the catalog maps to it), the
    /// listed groups, or with neither the whole platform (null).
    /// </summary>
    public IReadOnlyList<string>? Resolve(string service, string[]? groups, string? gameId)
    {
        if (!string.IsNullOrEmpty(gameId))
        {
            var set = new HashSet<string>(catalog.GroupsOf(service, gameId));
            foreach (var g in Groups())
                if (g.Service == service && catalog.ForGroup(service, g.Group)?.Id == gameId) set.Add(g.Group);
            if (groups is { Length: > 0 }) set.UnionWith(groups);
            return set.ToList();
        }
        return groups is { Length: > 0 } ? groups.Distinct().ToList() : null;
    }

    /// <summary>Index entries of the selection, with or without bytes.</summary>
    public long CountObjects(string service, IReadOnlyList<string>? groups)
    {
        using var c = db.Open();
        if (groups is null) return c.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_objects WHERE service = @service", new { service });
        return groups.Chunk(500).Sum(chunk => c.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_objects WHERE service = @service AND grp IN @chunk", new { service, chunk }));
    }

    /// <summary>Exactly what deleting the selection would free, straight from the index.</summary>
    public Preview Preview(string service, IReadOnlyList<string>? groups)
    {
        using var c = db.Open();
        long bytes = 0, files = 0;
        List<string> names;
        if (groups is null)
        {
            (bytes, files) = c.QuerySingle<(long, long)>(
                "SELECT COALESCE(SUM(stored_bytes), 0), COUNT(*) FROM cache_objects WHERE service = @service AND stored_bytes > 0", new { service });
            names = c.Query<string>("SELECT DISTINCT grp FROM cache_objects WHERE service = @service", new { service }).AsList();
        }
        else
        {
            foreach (var chunk in groups.Chunk(500))
            {
                var (b, f) = c.QuerySingle<(long, long)>(
                    "SELECT COALESCE(SUM(stored_bytes), 0), COUNT(*) FROM cache_objects WHERE service = @service AND grp IN @chunk AND stored_bytes > 0",
                    new { service, chunk });
                bytes += b;
                files += f;
            }
            names = groups.ToList();
        }
        var line = traffic.LineBytesPerSecond;
        return new Preview(service, names, bytes, files, line > 0 ? bytes / line : null, line);
    }
}

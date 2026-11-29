using Dapper;
using Gamestash.Data;
using Gamestash.Games;
using Gamestash.Proxy;

namespace Gamestash.Manage;

/// <summary>One entry of "what was removed": by the cache making room ("limit") or by an admin ("manual").</summary>
public sealed record Removal(long At, string Service, string Group, long Bytes, long Objects, string Reason, long? UserId, string? UserName)
{
    /// <summary>The game the group belonged to, if the catalog knows it.</summary>
    public string? GameName { get; init; }
}

/// <summary>
/// Keeps a short history of what left the cache and why, so an admin can tell why a game had to be
/// downloaded again. Listens to the cache's evictions.
/// </summary>
public sealed class RemovalLog
{
    private const int Keep = 500;
    private readonly Db _db;
    private readonly TimeProvider _time;
    private readonly StorageIndex _index;
    private readonly IGameCatalog _catalog;

    public RemovalLog(Db db, TimeProvider time, StorageIndex index, CacheStore store, IGameCatalog catalog)
    {
        _catalog = catalog;
        _db = db;
        _time = time;
        _index = index;
        store.MadeRoom += evicted =>
        {
            _index.Invalidate();
            Add(evicted.Select(e => (e.Service, e.Group, e.Bytes, e.Objects)), "limit", null);
        };
    }

    public void Add(IEnumerable<(string Service, string Group, long Bytes, long Objects)> rows, string reason, long? userId)
    {
        var at = _time.GetUtcNow().ToUnixTimeSeconds();
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        foreach (var r in rows)
        {
            if (r.Objects == 0) continue;
            c.Execute(
                "INSERT INTO manage_removals (at, service, grp, bytes, objects, reason, user_id) VALUES (@at, @Service, @Group, @Bytes, @Objects, @reason, @userId)",
                new { at, r.Service, r.Group, r.Bytes, r.Objects, reason, userId }, tx);
        }
        c.Execute($"DELETE FROM manage_removals WHERE id <= (SELECT MAX(id) FROM manage_removals) - {Keep}", transaction: tx);
        tx.Commit();
    }

    public IReadOnlyList<Removal> Recent(int limit)
    {
        using var c = _db.Open();
        return c.Query<Removal>(
            """
            SELECT r.at AS At, r.service AS Service, r.grp AS "Group", r.bytes AS Bytes, r.objects AS Objects, r.reason AS Reason,
                   r.user_id AS UserId, u.display_name AS UserName
            FROM manage_removals r LEFT JOIN users u ON u.id = r.user_id
            ORDER BY r.id DESC LIMIT @limit
            """, new { limit }).Select(r => r with { GameName = _catalog.ForGroup(r.Service, r.Group)?.Name }).ToList();
    }
}

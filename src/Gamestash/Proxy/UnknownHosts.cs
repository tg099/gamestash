using System.Collections.Frozen;
using Dapper;
using Gamestash.Auth;
using Gamestash.Data;

namespace Gamestash.Proxy;

/// <summary>
/// Hosts that reach Gamestash but aren't on the cache list. They are passed through uncached and shown
/// to admins with how much came through; an admin can switch caching on per host.
/// </summary>
public sealed class UnknownHosts
{
    private readonly Db _db;
    private volatile FrozenSet<string> _cached;

    public UnknownHosts(Db db)
    {
        _db = db;
        _cached = Load();
    }

    public bool ShouldCache(string host) => _cached.Contains(host);

    private FrozenSet<string> Load()
    {
        using var c = _db.Open();
        return c.Query<string>("SELECT host FROM unknown_hosts WHERE cache = 1").ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class Row
    {
        public string Host { get; set; } = "";
        public long Bytes { get; set; }
        public long Requests { get; set; }
        public long FirstSeen { get; set; }
        public long LastSeen { get; set; }
        public bool Cache { get; set; }
    }

    public sealed record CacheRequest(bool Cache);

    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/unknown-hosts").RequireAccount(admin: true);

        g.MapGet("", (Db db) =>
        {
            using var c = db.Open();
            return c.Query<Row>(
                "SELECT host AS Host, bytes AS Bytes, requests AS Requests, first_seen AS FirstSeen, last_seen AS LastSeen, cache AS Cache FROM unknown_hosts ORDER BY bytes DESC LIMIT 200").AsList();
        });

        g.MapPut("/{host}", (string host, CacheRequest req, Db db, UnknownHosts hosts) =>
        {
            using (var c = db.Open())
                if (c.Execute("UPDATE unknown_hosts SET cache = @cache WHERE host = @host", new { host = host.ToLowerInvariant(), cache = req.Cache }) == 0)
                    return Web.ApiException.Result(StatusCodes.Status404NotFound, "not_found");
            hosts._cached = hosts.Load();
            return Results.NoContent();
        });

        g.MapDelete("/{host}", (string host, Db db, UnknownHosts hosts) =>
        {
            using (var c = db.Open())
                c.Execute("DELETE FROM unknown_hosts WHERE host = @host", new { host = host.ToLowerInvariant() });
            hosts._cached = hosts.Load();
            return Results.NoContent();
        });
    }
}

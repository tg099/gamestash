using Dapper;
using Gamestash.Data;
using Gamestash.Games;
using Gamestash.Proxy;

namespace Gamestash.Steam;

/// <summary>
/// Steam's part of tidying up. Chunks are named by their content, so a new version only adds the chunks
/// that changed; the ones only earlier versions had stay behind until something removes them. A game kept
/// up to date for a year collects its old versions this way.
///
/// Kept: every chunk of a manifest that is current in a branch Steam lists for the depot (public, and the
/// betas PCs here actually loaded). Everything else in the depot is old: a Steam client installs or
/// updates to the current manifest and never asks for those chunks again.
/// </summary>
public sealed class SteamOldVersions(
    SteamWatcher watcher,
    SteamLibrary library,
    SteamStore store,
    SteamAccounts accounts,
    ManifestStore manifests,
    CdnRanking cdn,
    GameLoader loader,
    CacheStore cache,
    Db db,
    TimeProvider time,
    ILogger<SteamOldVersions> log) : IOldVersions
{
    /// <summary>Depots holding less than this aren't worth fetching a manifest for just to tidy them.</summary>
    internal const long FetchFrom = 512L << 20;

    /// <summary>Manifest files of versions that are gone are kept this long, then deleted.</summary>
    internal const int ManifestDays = 7;

    /// <summary>Manifests Steam refused recently: retried after TTL expires.</summary>
    internal static readonly TimeSpan RefusedTtl = TimeSpan.FromHours(1);
    private readonly Dictionary<(uint, ulong), DateTimeOffset> _refused = [];

    private sealed record CachedObject(long Id, string Uri, long Stored, long LastAccess);

    /// <summary>The product info counts as current this long after Steam was last asked for changes.</summary>
    internal static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(10);

    public async Task<IReadOnlyList<OldObjects>> FindAsync(long unusedSince, CancellationToken ct)
    {
        // without current product info, the newest version could look old: nothing is touched then
        if (watcher.FreshAt is not { } fresh || time.GetUtcNow() - fresh > FreshFor)
        {
            log.LogInformation("Steam not tidied: no current product info (no connection to Steam)");
            return [];
        }
        var snap = library.Current;
        var depots = DepotsOf(snap);
        List<(string Group, long Bytes)> groups;
        using (var c = db.Open())
            groups = c.Query<(string, long)>("SELECT grp, COALESCE(SUM(stored_bytes), 0) FROM cache_objects WHERE service = 'steam' GROUP BY grp").AsList();

        var result = new List<OldObjects>();
        foreach (var (group, bytes) in groups)
        {
            ct.ThrowIfCancellationRequested();
            if (!uint.TryParse(group, out var depot) || !depots.TryGetValue(depot, out var info)) continue;
            var objects = Objects(group);
            var keep = await KeepAsync(info.AppId, info.Depot, bytes, Requested(depot, objects), ct);
            if (keep is null) continue;
            var old = Old(depot, objects, keep, unusedSince);
            if (old.Count > 0) result.Add(new OldObjects("steam", group, old.Select(o => o.Id).ToList(), old.Sum(o => o.Stored)));
        }
        return result;
    }

    /// <summary>Depots whose source app can account for all current versions.</summary>
    internal static Dictionary<uint, (uint AppId, DepotInfo Depot)> DepotsOf(SteamLibrary.Snapshot snap)
    {
        var map = new Dictionary<uint, (uint AppId, DepotInfo Depot)>();
        foreach (var app in snap.Apps.Values.OrderBy(a => a.IsGame ? 0 : 1).ThenBy(a => a.AppId))
            foreach (var d in app.Depots)
                if ((d.FromApp is null || d.FromApp == app.AppId) && d.Manifests.Values.Any(m => m.Gid != 0))
                    map.TryAdd(d.DepotId, (app.AppId, d));

        // A game may still need a different build of the same depot. In that case the
        // source app's manifests alone cannot tell us which chunks are safe to remove.
        foreach (var app in snap.Apps.Values)
            foreach (var d in app.Depots)
                if (d.FromApp is not null && map.TryGetValue(d.DepotId, out var source)
                    && d.Manifests.Any(m => m.Value.Gid != 0 && source.Depot.Manifests.GetValueOrDefault(m.Key)?.Gid != m.Value.Gid))
                    map.Remove(d.DepotId);
        return map;
    }

    private List<CachedObject> Objects(string group)
    {
        using var c = db.Open();
        return c.Query<CachedObject>(
            "SELECT id AS Id, uri AS Uri, stored_bytes AS Stored, last_access AS LastAccess FROM cache_objects WHERE service = 'steam' AND grp = @group",
            new { group }).AsList();
    }

    /// <summary>The manifests PCs fetched through the cache: tells which betas are in use here.</summary>
    private static HashSet<ulong> Requested(uint depot, List<CachedObject> objects)
    {
        var prefix = $"/depot/{depot}/manifest/";
        var set = new HashSet<ulong>();
        foreach (var o in objects)
            if (o.Uri.StartsWith(prefix, StringComparison.Ordinal) && ManifestGid(o.Uri.AsSpan(prefix.Length)) is { } gid)
                set.Add(gid);
        return set;
    }

    private static ulong? ManifestGid(ReadOnlySpan<char> rest)
    {
        var slash = rest.IndexOf('/');
        return ulong.TryParse(slash < 0 ? rest : rest[..slash], out var gid) ? gid : null;
    }

    /// <summary>
    /// The chunks to keep, or null if that can't be told (no public version known, a manifest that isn't
    /// at hand and can't be fetched): then the depot is left alone.
    /// </summary>
    private async Task<HashSet<string>?> KeepAsync(uint appId, DepotInfo d, long bytes, HashSet<ulong> requested, CancellationToken ct)
    {
        if (!d.Manifests.TryGetValue("public", out var pub) || pub.Gid == 0) return null;
        var keep = new HashSet<string>(StringComparer.Ordinal);
        // a beta on the same version as public is fetched as public (no beta access needed)
        foreach (var (branch, m) in d.Manifests.Where(m => m.Value.Gid != 0).OrderBy(m => m.Key == "public" ? 0 : 1).DistinctBy(m => m.Value.Gid))
        {
            var chunks = manifests.Load(d.DepotId, m.Gid);
            if (chunks is null)
            {
                // a beta nobody here loaded doesn't matter; the public version and the betas PCs use do
                if (m.Gid != pub.Gid && !requested.Contains(m.Gid)) continue;
                if (m.Gid == pub.Gid && bytes < FetchFrom) return null;
                chunks = await FetchAsync(appId, d.DepotId, m.Gid, branch, ct);
                if (chunks is null) return null;
            }
            foreach (var c in chunks.Chunks) keep.Add(c.Sha);
        }
        AddManifests(keep, d);
        return keep;
    }

    private async Task<ManifestChunks?> FetchAsync(uint appId, uint depot, ulong gid, string branch, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        lock (_refused)
        {
            if (_refused.TryGetValue((depot, gid), out var until))
            {
                if (until > now) return null;
                _refused.Remove((depot, gid));
            }
        }
        var sessions = accounts.SessionsFor(appId);
        if (sessions.Count == 0) return null;
        try
        {
            return await manifests.GetAsync(depot, gid, async inner =>
            {
                Exception? lastError = null;
                var ranked = cdn.Current.Hosts.Select(h => h.Host).ToList();
                foreach (var session in sessions)
                {
                    var hosts = new List<string>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var h in ranked)
                        if (seen.Add(h)) hosts.Add(h);
                    try
                    {
                        foreach (var h in await session.CdnHostsAsync(inner))
                            if (seen.Add(h.Host)) hosts.Add(h.Host);
                    }
                    catch (Exception e) when (e is not OperationCanceledException || !inner.IsCancellationRequested)
                    {
                        lastError = e;
                        continue;
                    }
                    foreach (var host in hosts.Take(3))
                    {
                        try
                        {
                            log.LogInformation("Fetching manifest {Manifest} of depot {Depot} to tidy it", gid, depot);
                            return await session.ManifestAsync(appId, depot, gid, branch, host, inner);
                        }
                        catch (Exception e) when (e is not OperationCanceledException || !inner.IsCancellationRequested)
                        {
                            lastError = e;
                        }
                    }
                }
                throw lastError ?? new InvalidOperationException("no CDN host");
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            lock (_refused) _refused[(depot, gid)] = time.GetUtcNow() + RefusedTtl;
            log.LogInformation("Depot {Depot} not tidied: manifest {Manifest} not available ({Message})", depot, gid, e.Message);
            return null;
        }
    }

    /// <summary>
    /// What of a depot is old: chunks of no current manifest, answers to manifest requests of versions that
    /// are gone, index entries without data. Whatever a PC read since <paramref name="unusedSince"/> stays.
    /// </summary>
    private static List<CachedObject> Old(uint depot, List<CachedObject> objects, HashSet<string> keep, long unusedSince)
    {
        var chunk = $"/depot/{depot}/chunk/";
        var manifest = $"/depot/{depot}/manifest/";
        var old = new List<CachedObject>();
        foreach (var o in objects)
        {
            if (o.LastAccess >= unusedSince) continue;
            if (o.Stored <= 0) old.Add(o);
            else if (o.Uri.StartsWith(chunk, StringComparison.Ordinal))
            {
                if (!keep.Contains(o.Uri[chunk.Length..].ToLowerInvariant())) old.Add(o);
            }
            else if (o.Uri.StartsWith(manifest, StringComparison.Ordinal))
            {
                // the manifest itself: only worth keeping while it is a current one
                if (ManifestGid(o.Uri.AsSpan(manifest.Length)) is not { } gid || !keep.Contains(ManifestKey(gid))) old.Add(o);
            }
            // anything else (patches and the like): left alone
        }
        return old;
    }

    // current manifest ids go into the keep set too, under a name no chunk can have
    private static string ManifestKey(ulong gid) => $"manifest:{gid}";

    public async Task<long> AfterAsync(CancellationToken ct)
    {
        var freed = ForgetOldManifests();
        // the delete made every earlier count stale: exact numbers again for the followed games whose
        // manifests are at hand (nothing goes over the line for this)
        await PastRemovalAsync(cache, time, ct);
        foreach (var g in store.Games().Where(g => g.Follow))
        {
            if (!loader.ManifestsAtHand((uint)g.AppId)) continue;
            try
            {
                await loader.CheckAsync((uint)g.AppId, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogDebug(e, "App {App} not counted again after tidying", g.AppId);
            }
        }
        return freed;
    }

    /// <summary>Manifest files of versions no branch lists any more, a week after they were fetched.</summary>
    internal long ForgetOldManifests()
    {
        if (!Directory.Exists(manifests.Dir)) return 0;
        var snap = library.Current;
        var current = new HashSet<(uint, ulong)>();
        var known = new HashSet<uint>();
        foreach (var app in snap.Apps.Values)
            foreach (var d in app.Depots)
            {
                known.Add(d.DepotId);
                foreach (var m in d.Manifests.Values)
                    if (m.Gid != 0) current.Add((d.DepotId, m.Gid));
            }
        foreach (var g in store.Games())
            foreach (var (depot, gid) in SteamStore.LoadedOf(g) ?? [])
                current.Add((depot, gid));

        var before = time.GetUtcNow().AddDays(-ManifestDays).UtcDateTime;
        long freed = 0;
        var gone = new HashSet<(uint, ulong)>();
        foreach (var dir in Directory.EnumerateDirectories(manifests.Dir))
        {
            // a depot Steam no longer tells us about: maybe just not synced yet, so it stays
            if (!uint.TryParse(Path.GetFileName(dir), out var depot) || !known.Contains(depot)) continue;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (!ulong.TryParse(Path.GetFileNameWithoutExtension(file), out var gid) || current.Contains((depot, gid))) continue;
                var info = new FileInfo(file);
                if (info.LastWriteTimeUtc > before) continue;
                try
                {
                    var length = info.Length;
                    info.Delete();
                    freed += length;
                    gone.Add((depot, gid));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    log.LogDebug(e, "Manifest file {File} not deleted", file);
                }
            }
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // stays for next time
            }
        }
        if (gone.Count > 0)
        {
            store.ForgetManifests(gone);
            log.LogInformation("Deleted {Count} manifests of old versions ({Mb:F0} MB)", gone.Count, freed / 1e6);
        }
        return freed;
    }

    /// <summary>
    /// Counts made in the same second as the last removal don't count as after it: waits for the next
    /// second (a few at most, in case the clock was set back).
    /// </summary>
    internal static async Task PastRemovalAsync(CacheStore cache, TimeProvider time, CancellationToken ct)
    {
        for (var i = 0; i < 15 && time.GetUtcNow().ToUnixTimeSeconds() <= cache.RemovedAt; i++) await Task.Delay(200, ct);
    }

    /// <summary>For the keep set: a depot's current manifest ids, so their cached answers stay.</summary>
    internal static void AddManifests(HashSet<string> keep, DepotInfo d)
    {
        foreach (var m in d.Manifests.Values)
            if (m.Gid != 0) keep.Add(ManifestKey(m.Gid));
    }
}

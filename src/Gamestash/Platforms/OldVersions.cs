using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Gamestash.Data;
using Gamestash.Games;
using Gamestash.Proxy;

namespace Gamestash.Platforms;

/// <summary>
/// The files each version of a game was made of, as Gamestash planned it. Needed where several games
/// share a cache group (Battle.net: WoW and WoW Classic both live in /tpr/wow): there, "not part of the
/// current version" doesn't make a file old – it may be another game's. Only files an earlier version of
/// the same game had, and no current version has, are. One gzip file per game and version.
/// </summary>
public sealed class PlanHistory(GamestashConfig config, ILogger<PlanHistory> log)
{
    private readonly Lock _lock = new();

    private string Dir(string service, string game) => Path.Combine(config.DataDir, "platforms", "plans", Safe(service), Hash(game));

    private static string Safe(string s) => string.Concat(s.Where(char.IsAsciiLetterOrDigit));

    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..20];

    /// <summary>Adds the plan's files to what its version is known to be made of.</summary>
    public void Record(string service, string game, PlatformPlan plan)
    {
        var uris = plan.Items.Select(i => CacheFiles.UriOf(i.Path)).ToHashSet(StringComparer.Ordinal);
        lock (_lock)
        {
            try
            {
                var dir = Dir(service, game);
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, Hash(plan.Version) + ".gz");
                var known = File.Exists(path) ? Read(path).Uris : new HashSet<string>(StringComparer.Ordinal);
                if (known.IsSupersetOf(uris)) return;
                known.UnionWith(uris);
                var tmp = path + ".tmp";
                using (var gz = new GZipStream(File.Create(tmp), CompressionLevel.Fastest))
                using (var w = new StreamWriter(gz, new UTF8Encoding(false)))
                {
                    w.WriteLine(plan.Version);
                    foreach (var u in known) w.WriteLine(u);
                }
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                log.LogWarning(e, "Could not note the files of {Service} {Game}", service, game);
            }
        }
    }

    /// <summary>The versions on record for a game, with their files.</summary>
    public IReadOnlyList<(string Version, string Path)> Versions(string service, string game)
    {
        var dir = Dir(service, game);
        if (!Directory.Exists(dir)) return [];
        var list = new List<(string, string)>();
        lock (_lock)
            foreach (var path in Directory.EnumerateFiles(dir, "*.gz"))
            {
                try
                {
                    using var r = new StreamReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress));
                    if (r.ReadLine() is { } version) list.Add((version, path));
                }
                catch (Exception e) when (e is IOException or InvalidDataException)
                {
                    log.LogDebug(e, "Unreadable plan file {Path}", path);
                }
            }
        return list;
    }

    public (string Version, HashSet<string> Uris) Read(string path)
    {
        var uris = new HashSet<string>(StringComparer.Ordinal);
        using var r = new StreamReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress));
        var version = r.ReadLine() ?? "";
        while (r.ReadLine() is { } line)
            if (line.Length > 0) uris.Add(line);
        return (version, uris);
    }

    public void Forget(string path)
    {
        lock (_lock)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.LogDebug(e, "Plan file {Path} not deleted", path);
            }
        }
    }
}

/// <summary>
/// Epic's and Battle.net's part of tidying up. Kept: every file of each game's current version with all
/// of its options (every install tag, every language), so what a PC with other choices loads stays too.
/// Epic keeps each build in its own folder: whatever else is in there is old. Battle.net folders are
/// shared between games: only files an earlier version of the same game had are old (<see cref="PlanHistory"/>).
/// </summary>
public sealed class PlatformOldVersions(PlatformLoader loader, PlatformStore store, PlatformWatcher watcher, PlanHistory history, CacheStore cache, Db db,
    TimeProvider time, ILogger<PlatformOldVersions> log) : IOldVersions
{
    private sealed record CachedObject(long Id, string Uri, long Stored, long LastAccess);

    /// <summary>Plan files whose old files are all gone after this run: deleted in <see cref="AfterAsync"/>.</summary>
    private readonly List<string> _finished = [];

    public async Task<IReadOnlyList<OldObjects>> FindAsync(long unusedSince, CancellationToken ct)
    {
        lock (_finished) _finished.Clear();
        var result = new List<OldObjects>();
        foreach (var p in loader.All)
        {
            // the platform's list couldn't be read lately: its current versions aren't known for sure
            if (watcher.StatusOf(p.Service) is { SyncedAt: null } or { Error: not null })
            {
                log.LogInformation("{Service} not tidied: the list of games couldn't be read lately", p.Service);
                continue;
            }
            var groupBytes = GroupsWithData(p.Service);
            if (groupBytes.Count == 0) continue;

            var allGames = store.Games(p.Service);
            var byGroup = new Dictionary<string, List<PlatformGameRow>>(StringComparer.Ordinal);
            foreach (var row in allGames)
                foreach (var g in PlatformStore.GroupsOf(row))
                    if (groupBytes.Contains(g))
                    {
                        if (!byGroup.TryGetValue(g, out var list)) byGroup[g] = list = [];
                        list.Add(row);
                    }
            var orphanedGroups = !p.SharedGroups
                ? groupBytes.Where(g => !byGroup.ContainsKey(g)).ToList()
                : [];
            if (byGroup.Count == 0 && orphanedGroups.Count == 0) continue;

            // the current versions: what to keep, and the groups where that can't be told
            var keep = new HashSet<string>(StringComparer.Ordinal);
            var unknown = new HashSet<string>(StringComparer.Ordinal);
            var planned = new HashSet<string>(StringComparer.Ordinal);
            var activePlanFailed = false;
            foreach (var row in byGroup.Values.SelectMany(x => x).DistinctBy(r => r.GameId))
            {
                ct.ThrowIfCancellationRequested();
                planned.Add(row.GameId);
                var plan = await KeepPlanAsync(p, row, ct);
                if (plan is null)
                {
                    unknown.UnionWith(PlatformStore.GroupsOf(row));
                    if (!row.Gone && !string.IsNullOrEmpty(row.Version)) activePlanFailed = true;
                }
                else keep.UnionWith(plan.Items.Select(i => CacheFiles.UriOf(i.Path)));
            }

            if (p.SharedGroups || orphanedGroups.Count > 0)
            {
                var checkGroups = p.SharedGroups ? (ICollection<string>)byGroup.Keys : groupBytes;
                // Sibling or unplanned active games (no stored Groups yet, or whose current Groups aren't in groupBytes)
                // may own cached folders (e.g. WoW Classic in /tpr/wow, TFT in lol.dyn.riotcdn.net, or PC-installed
                // Epic builds): plan them or stay conservative before tidying orphaned folders.
                foreach (var row in allGames)
                {
                    if (planned.Contains(row.GameId) || row.Gone || string.IsNullOrEmpty(row.Version)) continue;
                    var rowGroups = PlatformStore.GroupsOf(row);
                    if (p.SharedGroups && rowGroups.Count > 0) continue;
                    ct.ThrowIfCancellationRequested();
                    if (rowGroups.Count == 0)
                    {
                        IReadOnlyList<string>? guessed = null;
                        var guessFailed = false;
                        try
                        {
                            guessed = await p.GroupsOfAsync(PlatformStore.TitleOf(row), ct);
                        }
                        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                        {
                            guessFailed = true;
                            log.LogInformation("{Service} {Game} groups not read ({Message})", row.Service, row.GameId, e.Message);
                        }
                        if (guessFailed)
                        {
                            unknown.UnionWith(p.SharedGroups ? byGroup.Keys : orphanedGroups);
                            continue;
                        }
                        if (guessed is { Count: > 0 })
                        {
                            store.SetGroups(p.Service, row.GameId, guessed);
                            if (!guessed.Any(checkGroups.Contains)) continue;
                        }
                    }
                    var plan = await KeepPlanAsync(p, row, ct);
                    if (plan is null)
                    {
                        unknown.UnionWith(p.SharedGroups ? byGroup.Keys : orphanedGroups);
                        continue;
                    }
                    keep.UnionWith(plan.Items.Select(i => CacheFiles.UriOf(i.Path)));
                    if (plan.Groups.Count > 0)
                    {
                        store.SetGroups(p.Service, row.GameId, plan.Groups);
                        foreach (var g in plan.Groups)
                        {
                            if (byGroup.TryGetValue(g, out var list)) list.Add(row);
                            else if (!p.SharedGroups && groupBytes.Contains(g)) byGroup[g] = [row];
                        }
                    }
                }
            }

            if (activePlanFailed && orphanedGroups.Count > 0)
                unknown.UnionWith(orphanedGroups);

            foreach (var (group, games) in byGroup)
            {
                if (unknown.Contains(group)) continue;
                var objects = Objects(p.Service, group);
                var old = p.SharedGroups ? FromHistory(p.Service, games, objects, keep, unusedSince) : Unkept(objects, keep, unusedSince);
                if (old.Count > 0) result.Add(new OldObjects(p.Service, group, old.Select(o => o.Id).ToList(), old.Sum(o => o.Stored)));
            }
            if (!p.SharedGroups)
            {
                foreach (var group in orphanedGroups)
                {
                    if (byGroup.ContainsKey(group) || unknown.Contains(group)) continue;
                    var objects = Objects(p.Service, group);
                    var old = Unkept(objects, keep, unusedSince);
                    if (old.Count > 0) result.Add(new OldObjects(p.Service, group, old.Select(o => o.Id).ToList(), old.Sum(o => o.Stored)));
                }
            }
        }
        return result;
    }

    private HashSet<string> GroupsWithData(string service)
    {
        using var c = db.Open();
        return c.Query<string>("SELECT DISTINCT grp FROM cache_objects WHERE service = @service", new { service }).ToHashSet(StringComparer.Ordinal);
    }

    private List<CachedObject> Objects(string service, string group)
    {
        using var c = db.Open();
        return c.Query<CachedObject>(
            "SELECT id AS Id, uri AS Uri, stored_bytes AS Stored, last_access AS LastAccess FROM cache_objects WHERE service = @service AND grp = @group",
            new { service, group }).AsList();
    }

    /// <summary>The current version with every option, or null if it can't be told right now.</summary>
    private async Task<PlatformPlan?> KeepPlanAsync(IGamePlatform p, PlatformGameRow row, CancellationToken ct)
    {
        if (row.Gone || string.IsNullOrEmpty(row.Version)) return null;
        try
        {
            var title = PlatformStore.TitleOf(row);
            var plan = await p.PlanAsync(title, null, ct);
            if (plan.Options.Any(o => !o.Default)) plan = await p.PlanAsync(title, plan.Options.Select(o => o.Id).ToList(), ct);
            if (!plan.Complete) return null;
            // the files of this version, for when it is an earlier one
            if (p.SharedGroups) history.Record(row.Service, row.GameId, plan);
            return plan;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogInformation("{Service} {Game} not tidied: current version not read ({Message})", row.Service, row.GameId, e.Message);
            return null;
        }
    }

    /// <summary>A folder of one game's builds: whatever no current version has is old.</summary>
    private static List<CachedObject> Unkept(List<CachedObject> objects, HashSet<string> keep, long unusedSince) =>
        objects.Where(o => o.LastAccess < unusedSince && (o.Stored <= 0 || !keep.Contains(o.Uri))).ToList();

    /// <summary>A folder several games share: only what earlier versions of these games had is old.</summary>
    private List<CachedObject> FromHistory(string service, List<PlatformGameRow> games, List<CachedObject> objects, HashSet<string> keep, long unusedSince)
    {
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<string>();
        foreach (var g in games)
            foreach (var (version, path) in history.Versions(service, g.GameId))
            {
                if (version == g.Version) continue;
                try
                {
                    candidates.UnionWith(history.Read(path).Uris);
                    files.Add(path);
                }
                catch (Exception e) when (e is IOException or InvalidDataException)
                {
                    log.LogDebug(e, "Plan file {Path} unreadable", path);
                }
            }
        candidates.ExceptWith(keep);
        var old = new List<CachedObject>();
        var stays = false;
        foreach (var o in objects)
        {
            if (!candidates.Contains(o.Uri)) continue;
            if (o.LastAccess < unusedSince) old.Add(o);
            else stays = true;
        }
        // everything those versions left is gone after this run: their records can go too
        if (!stays)
            lock (_finished) _finished.AddRange(files);
        return old;
    }

    public async Task<long> AfterAsync(CancellationToken ct)
    {
        string[] finished;
        lock (_finished)
        {
            finished = [.. _finished];
            _finished.Clear();
        }
        foreach (var f in finished) history.Forget(f);

        // fresh numbers for the followed games whose plan is known (no line needed)
        await Steam.SteamOldVersions.PastRemovalAsync(cache, time, ct);
        foreach (var p in loader.All)
            foreach (var row in store.Games(p.Service).Where(r => r.Follow))
                loader.Recount(row);
        return 0;
    }
}

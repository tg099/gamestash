using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Dapper;
using Gamestash.Data;
using Gamestash.Notify;
using Gamestash.Proxy;
using Gamestash.Web;
using SteamKit2;

namespace Gamestash.Steam;

/// <summary>A file of the game on the PC and the parts of it Gamestash would like to have.</summary>
public sealed record ReverseFile(string Path, ulong Size, IReadOnlyList<ReverseChunk> Chunks);

/// <summary>One missing chunk: where its bytes are in the file.</summary>
public sealed record ReverseChunk(string Id, ulong Offset, uint Length);

public sealed record ReverseDepot(uint DepotId, string? Problem);

/// <summary>What the browser on the PC is asked to send.</summary>
public sealed record ReversePlan(string Id, uint AppId, string Game, int Chunks, long Bytes, IReadOnlyList<ReverseFile> Files, IReadOnlyList<ReverseDepot> Depots);

/// <summary>How a running import is going.</summary>
public sealed record ReverseStatus(string Id, int Total, int Done, int Mismatch, int TooLarge, int Failed, int Queued, long Bytes, bool Finished);

/// <summary>What became of a game's rebuilt chunks once PCs downloaded them.</summary>
public sealed record ReverseStats(int Imported, int Served, int Accepted, int Rejected);

/// <summary>
/// Rückwärts-Import: a game that is installed on a PC in the home is taken into the cache from that PC
/// instead of the internet. The browser on the PC reads the game folder and sends the plain bytes of the
/// chunks the cache lacks; Gamestash checks each against its chunk id (SHA-1), rebuilds the chunk as
/// Steam's CDN would send it (<see cref="ChunkBuilder"/>) and stores it. Building is CPU work, so it runs
/// on all cores behind a queue. <see cref="ReverseGuard"/> watches whether PCs accept the result.
/// </summary>
public sealed class ReverseImport : BackgroundService
{
    private static readonly TimeSpan Idle = TimeSpan.FromHours(6);
    private readonly SteamLibrary _library;
    private readonly SteamAccounts _accounts;
    private readonly ManifestStore _manifests;
    private readonly GameLoader _loader;
    private readonly CdnRanking _cdn;
    private readonly CacheStore _cache;
    private readonly CacheFiles _files;
    private readonly ReverseGuard _guard;
    private readonly TimeProvider _time;
    private readonly ILogger<ReverseImport> _log;
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly Channel<Work> _work;
    private readonly int _workers = Math.Max(1, Environment.ProcessorCount - 1);

    private sealed record Need(uint DepotId, DepotManifest.ChunkData Info);

    private sealed record DepotCtx(byte[] Key, ChunkTemplate Template);

    private sealed record Work(Session Session, string Sha, Need Need, byte[] Data);

    private sealed class Session(string id, long userId, uint appId, string game, Dictionary<string, Need> needs, Dictionary<uint, DepotCtx> depots)
    {
        public string Id { get; } = id;
        public long UserId { get; } = userId;
        public uint AppId { get; } = appId;
        public string Game { get; } = game;
        public Dictionary<string, Need> Needs { get; } = needs;
        public Dictionary<uint, DepotCtx> Depots { get; } = depots;
        public ConcurrentDictionary<string, byte> Taken { get; } = new();
        public DateTimeOffset Touched;
        public int Done, Mismatch, TooLarge, Failed, Queued;
        public long Bytes;

        public ReverseStatus Status() => new(Id, Needs.Count, Done, Mismatch, TooLarge, Failed, Queued, Interlocked.Read(ref Bytes),
            Done + Mismatch + TooLarge + Failed >= Needs.Count);
    }

    public ReverseImport(SteamLibrary library, SteamAccounts accounts, ManifestStore manifests, GameLoader loader, CdnRanking cdn,
        CacheStore cache, CacheFiles files, ReverseGuard guard, TimeProvider time, ILogger<ReverseImport> log)
    {
        _library = library;
        _accounts = accounts;
        _manifests = manifests;
        _loader = loader;
        _cdn = cdn;
        _cache = cache;
        _files = files;
        _guard = guard;
        _time = time;
        _log = log;
        _work = Channel.CreateBounded<Work>(new BoundedChannelOptions(_workers * 2) { FullMode = BoundedChannelFullMode.Wait });
    }

    // ------------------------------------------------------------------ planning
    public async Task<ReversePlan> StartAsync(uint appId, long userId, CancellationToken ct)
    {
        var app = _library.Current.App(appId) ?? throw ApiException.NotFound();
        var (_, missing, selection) = await _loader.CheckAsync(appId, ct);
        var byDepot = missing.GroupBy(m => m.DepotId).ToDictionary(g => g.Key, g => g.Select(m => m.Chunk.Sha).ToHashSet(StringComparer.Ordinal));

        var needs = new Dictionary<string, Need>(StringComparer.Ordinal);
        var depots = new Dictionary<uint, DepotCtx>();
        var problems = new List<ReverseDepot>();
        var files = new List<ReverseFile>();
        foreach (var d in selection)
        {
            if (!byDepot.TryGetValue(d.DepotId, out var wanted) || wanted.Count == 0) continue;
            var session = _accounts.SessionFor(d.Shared ? appId : d.AppId) ?? throw ApiException.Conflict("steam_offline");
            byte[] key;
            try
            {
                key = await session.DepotKeyAsync(d.AppId, d.DepotId, ct);
            }
            catch (SteamLogonException e)
            {
                _log.LogInformation("Reverse import of {Game}: {Message}", app.Name, e.Message);
                problems.Add(new ReverseDepot(d.DepotId, "no_key"));
                continue;
            }
            var manifest = await FullManifestAsync(session, d, ct);
            if (manifest is null)
            {
                problems.Add(new ReverseDepot(d.DepotId, "no_manifest"));
                continue;
            }
            if (manifest.FilenamesEncrypted) manifest.DecryptFilenames(key);
            var template = await TemplateAsync(d.DepotId, wanted, key, manifest, ct);
            if (template is null || template.Format == ChunkFormat.Zip)
            {
                problems.Add(new ReverseDepot(d.DepotId, template is null ? "unknown_format" : "unsupported_format"));
                continue;
            }
            depots[d.DepotId] = new DepotCtx(key, template);

            foreach (var f in manifest.Files ?? [])
            {
                if (f.Flags.HasFlag(EDepotFileFlag.Directory) || f.Chunks.Count == 0) continue;
                List<ReverseChunk>? list = null;
                foreach (var c in f.Chunks)
                {
                    if (c.ChunkID is null) continue;
                    var sha = Convert.ToHexStringLower(c.ChunkID);
                    if (!wanted.Contains(sha) || needs.ContainsKey(sha)) continue;
                    needs[sha] = new Need(d.DepotId, c);
                    (list ??= []).Add(new ReverseChunk(sha, c.Offset, c.UncompressedLength));
                }
                if (list is not null) files.Add(new ReverseFile(f.FileName.Replace('\\', '/'), f.TotalSize, list));
            }
        }
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var s = new Session(id, userId, appId, app.Name, needs, depots) { Touched = _time.GetUtcNow() };
        _sessions[id] = s;
        _log.LogInformation("Reverse import of {Game}: asking the PC for {Chunks} chunks in {Files} files", app.Name, needs.Count, files.Count);
        return new ReversePlan(id, appId, app.Name, needs.Count, needs.Values.Sum(n => (long)n.Info.UncompressedLength), files, problems);
    }

    private async Task<DepotManifest?> FullManifestAsync(ISteamSession session, SelectedDepot d, CancellationToken ct)
    {
        var path = _manifests.FullFile(d.DepotId, d.Manifest.Gid);
        if (File.Exists(path) && DepotManifest.LoadFromFile(path) is { } known) return known;
        try
        {
            var host = _cdn.Best ?? (await session.CdnHostsAsync(ct)).FirstOrDefault()?.Host ?? throw ApiException.Conflict("steam_offline");
            var dm = await session.ManifestAsync(d.AppId, d.DepotId, d.Manifest.Gid, d.Branch, host, ct);
            _manifests.Save(dm);
            return dm.Full;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidDataException or SteamLogonException && !ct.IsCancellationRequested)
        {
            _log.LogInformation("Full manifest of depot {Depot} not available: {Message}", d.DepotId, e.Message);
            return null;
        }
    }

    /// <summary>
    /// How this depot's chunks are packed: from a chunk already in the cache, else the smallest missing one
    /// is loaded from the internet (it is then in the cache, too).
    /// </summary>
    private async Task<ChunkTemplate?> TemplateAsync(uint depot, HashSet<string> wanted, byte[] key, DepotManifest manifest, CancellationToken ct)
    {
        var have = manifest.Files?.SelectMany(f => f.Chunks).Where(c => c.ChunkID is not null)
            .Select(c => Convert.ToHexStringLower(c.ChunkID!)).FirstOrDefault(sha => !wanted.Contains(sha));
        if (have is not null && _files.TryCached("steam", Uri(depot, have), 8 << 20) is { } cached)
            return ChunkBuilder.TemplateOf(cached, key, _cache.Find("steam", Uri(depot, have))?.ContentType);

        var smallest = manifest.Files?.SelectMany(f => f.Chunks).Where(c => c.ChunkID is not null && wanted.Contains(Convert.ToHexStringLower(c.ChunkID!)))
            .MinBy(c => c.CompressedLength);
        if (smallest is null) return null;
        var sha = Convert.ToHexStringLower(smallest.ChunkID!);
        var host = _cdn.Best ?? "lancache.steamcontent.com";
        try
        {
            var bytes = await _files.GetAsync("steam", "steam", host, Uri(depot, sha),
                GameLoader.Headers.Select(h => new KeyValuePair<string, string[]>(h.Key, [h.Value])).ToList(), 8 << 20, ct);
            wanted.Remove(sha);
            return ChunkBuilder.TemplateOf(bytes, key, _cache.Find("steam", Uri(depot, sha))?.ContentType);
        }
        catch (CacheFileException e)
        {
            _log.LogInformation("No sample chunk of depot {Depot}: {Message}", depot, e.Message);
            return null;
        }
    }

    private static string Uri(uint depot, string sha) => $"/depot/{depot}/chunk/{sha}";

    // ------------------------------------------------------------------ receiving
    public ReverseStatus Status(string id, long userId) => Get(id, userId).Status();

    /// <summary>
    /// The status once nothing is waiting to be built any more, or after <paramref name="max"/>: the browser
    /// waits with one request instead of a timer (timers of a tab in the background are slowed down a lot).
    /// </summary>
    public async Task<ReverseStatus> WaitAsync(string id, long userId, TimeSpan max, CancellationToken ct)
    {
        var s = Get(id, userId);
        var until = _time.GetUtcNow() + max;
        while (Volatile.Read(ref s.Queued) > 0 && _time.GetUtcNow() < until)
        {
            await Task.Delay(250, ct);
            s.Touched = _time.GetUtcNow();
        }
        return s.Status();
    }

    public void End(string id, long userId)
    {
        Get(id, userId);
        _sessions.TryRemove(id, out _);
    }

    private Session Get(string id, long userId)
    {
        if (!_sessions.TryGetValue(id, out var s) || s.UserId != userId) throw ApiException.NotFound();
        s.Touched = _time.GetUtcNow();
        return s;
    }

    /// <summary>
    /// One chunk's plain bytes from the PC. Checked right away (a file from another version doesn't
    /// match); building and storing happens in the background. Returns false for a mismatch.
    /// </summary>
    public async Task<bool> ReceiveAsync(string id, long userId, string sha, Stream body, CancellationToken ct)
    {
        var s = Get(id, userId);
        sha = sha.ToLowerInvariant();
        if (!s.Needs.TryGetValue(sha, out var need)) throw ApiException.NotFound();
        if (s.Taken.ContainsKey(sha)) return true;
        var data = new byte[need.Info.UncompressedLength];
        var read = 0;
        while (read < data.Length)
        {
            var n = await body.ReadAsync(data.AsMemory(read), ct);
            if (n == 0) break;
            read += n;
        }
        var extra = new byte[1];
        if (read != data.Length || await body.ReadAsync(extra, ct) != 0 || !SHA1.HashData(data).AsSpan().SequenceEqual(need.Info.ChunkID))
        {
            // a request cut off half way counts as nothing: the browser sends it again
            if (read != data.Length && ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
            if (s.Taken.TryAdd(sha, 0)) Interlocked.Increment(ref s.Mismatch);
            return false;
        }
        // only now is it taken: a chunk whose upload broke off can come again
        if (!s.Taken.TryAdd(sha, 0)) return true;
        Interlocked.Increment(ref s.Queued);
        await _work.Writer.WriteAsync(new Work(s, sha, need, data), ct);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workers = Enumerable.Range(0, _workers).Select(_ => Task.Run(() => WorkAsync(stoppingToken), CancellationToken.None)).ToList();
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10), _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                foreach (var (id, s) in _sessions)
                    if (_time.GetUtcNow() - s.Touched > Idle) _sessions.TryRemove(id, out _);
        }
        catch (OperationCanceledException)
        {
        }
        _work.Writer.TryComplete();
        await Task.WhenAll(workers);
    }

    private async Task WorkAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var w in _work.Reader.ReadAllAsync(ct))
            {
                try
                {
                    Build(w);
                }
                catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
                {
                    _log.LogWarning(e, "Storing a rebuilt chunk failed");
                    Interlocked.Increment(ref w.Session.Failed);
                }
                finally
                {
                    Interlocked.Decrement(ref w.Session.Queued);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Build(Work w)
    {
        var s = w.Session;
        var depot = s.Depots[w.Need.DepotId];
        var uri = Uri(w.Need.DepotId, w.Sha);
        // a PC may have loaded it meanwhile
        if (_cache.Find("steam", uri) is { Total: { } t } existing && _files.TryCached("steam", uri, t) is not null)
        {
            Interlocked.Increment(ref s.Done);
            return;
        }
        var chunk = ChunkBuilder.Build(w.Data, w.Need.Info, depot.Template, depot.Key, out var why);
        if (chunk is null)
        {
            if (why == BuildFailure.TooLarge) Interlocked.Increment(ref s.TooLarge);
            else Interlocked.Increment(ref s.Failed);
            return;
        }
        var key = new ObjectKey("steam", uri, "steam", _cdn.Best ?? "lancache.steamcontent.com");
        var meta = new SliceMeta(chunk.Length, depot.Template.ContentType ?? "application/x-steam-chunk", null, null);
        for (var idx = 0; idx * CacheStore.SliceSize < chunk.Length || (idx == 0 && chunk.Length == 0); idx++)
        {
            var part = chunk.AsSpan(idx * CacheStore.SliceSize, Math.Min(CacheStore.SliceSize, chunk.Length - idx * CacheStore.SliceSize));
            var temp = _cache.NewTempFile();
            File.WriteAllBytes(temp, part.ToArray());
            _cache.Commit(key, meta, idx, temp, part.Length);
        }
        _guard.Imported(uri, s.AppId, w.Need.DepotId);
        Interlocked.Increment(ref s.Done);
        Interlocked.Add(ref s.Bytes, w.Data.Length);
    }
}

/// <summary>
/// Watches the chunks the reverse import built. The first PC that downloads one is remembered; if the
/// same PC asks for it again within a few minutes, Steam didn't accept it: the copy is dropped and the
/// chunk comes from the internet (<see cref="ICacheGuard"/>). Not asked again: accepted.
/// </summary>
public sealed class ReverseGuard : ICacheGuard
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(20);
    private readonly Db _db;
    private readonly TimeProvider _time;
    private readonly INotifier _notifier;
    private readonly ILogger<ReverseGuard> _log;
    private readonly ConcurrentDictionary<string, Entry> _open = new(StringComparer.Ordinal);
    private long _noticeAt;

    private sealed record Entry(uint AppId, string? Client, long ServedAt);

    public ReverseGuard(Db db, TimeProvider time, INotifier notifier, ILogger<ReverseGuard> log)
    {
        _db = db;
        _time = time;
        _notifier = notifier;
        _log = log;
    }

    private long Now => _time.GetUtcNow().ToUnixTimeSeconds();
    private bool _loaded;
    private readonly Lock _load = new();

    private void Load()
    {
        if (_loaded) return;
        lock (_load)
        {
            if (_loaded) return;
            using var c = _db.Open();
            foreach (var r in c.Query<(string Uri, long AppId, string? Client, long? At)>(
                         "SELECT uri, app_id, served_to, served_at FROM steam_reverse WHERE state IN ('new', 'served')"))
                _open[r.Uri] = new Entry((uint)r.AppId, r.Client, r.At ?? 0);
            _loaded = true;
        }
    }

    public void Imported(string uri, uint appId, uint depotId)
    {
        Load();
        using var c = _db.Open();
        c.Execute(
            """
            INSERT INTO steam_reverse (uri, app_id, depot_id, state, imported_at) VALUES (@uri, @appId, @depotId, 'new', @now)
            ON CONFLICT (uri) DO UPDATE SET state = 'new', imported_at = excluded.imported_at, served_to = NULL, served_at = NULL
            """,
            new { uri, appId = (long)appId, depotId = (long)depotId, now = Now });
        _open[uri] = new Entry(appId, null, 0);
    }

    public bool Refetch(ObjectKey key, string client)
    {
        if (key.Ident != "steam") return false;
        Load();
        if (!_open.TryGetValue(key.Uri, out var e)) return false;
        var now = Now;
        if (e.Client is null)
        {
            _open[key.Uri] = e with { Client = client, ServedAt = now };
            Set(key.Uri, "served", client, now);
            return false;
        }
        if (now - e.ServedAt > Window.TotalSeconds)
        {
            _open.TryRemove(key.Uri, out _);
            Set(key.Uri, "ok", e.Client, e.ServedAt);
            return false;
        }
        if (e.Client != client) return false;
        _open.TryRemove(key.Uri, out _);
        Set(key.Uri, "rejected", client, now);
        if (now - Interlocked.Read(ref _noticeAt) > 3600)
        {
            Interlocked.Exchange(ref _noticeAt, now);
            _notifier.Notify(NoticeKind.Problem, "Steam lehnt übernommene Dateien ab",
                "Ein PC hat eine Datei, die Gamestash aus den Spieldateien eines PCs gebaut hat, gleich noch einmal angefordert. Gamestash lädt sie jetzt aus dem Internet. Prüfe den Rückwärts-Import beim Spiel.");
        }
        _log.LogWarning("Rebuilt chunk {Uri} asked for again by {Client}: counted as rejected", key.Uri, client);
        return true;
    }

    private void Set(string uri, string state, string? client, long at)
    {
        using var c = _db.Open();
        c.Execute("UPDATE steam_reverse SET state = @state, served_to = @client, served_at = @at WHERE uri = @uri", new { uri, state, client, at });
    }

    public ReverseStats Stats(uint appId)
    {
        Load();
        var now = Now;
        // served and not asked again within the window: accepted
        foreach (var (uri, e) in _open)
            if (e.AppId == appId && e.Client is not null && now - e.ServedAt > Window.TotalSeconds && _open.TryRemove(uri, out _))
                Set(uri, "ok", e.Client, e.ServedAt);
        using var c = _db.Open();
        var counts = c.Query<(string State, int N)>("SELECT state, COUNT(*) FROM steam_reverse WHERE app_id = @appId GROUP BY state", new { appId = (long)appId })
            .ToDictionary(x => x.State, x => x.N);
        var imported = counts.Values.Sum();
        return new ReverseStats(imported, counts.GetValueOrDefault("served") + counts.GetValueOrDefault("ok") + counts.GetValueOrDefault("rejected"),
            counts.GetValueOrDefault("ok"), counts.GetValueOrDefault("rejected"));
    }

    /// <summary>The cache objects of a game's rebuilt chunks (to remove them) and forgets them.</summary>
    public List<string> Forget(uint appId)
    {
        Load();
        using var c = _db.Open();
        var uris = c.Query<string>("SELECT uri FROM steam_reverse WHERE app_id = @appId AND state != 'rejected'", new { appId = (long)appId }).AsList();
        c.Execute("DELETE FROM steam_reverse WHERE app_id = @appId", new { appId = (long)appId });
        foreach (var u in uris) _open.TryRemove(u, out _);
        return uris;
    }
}

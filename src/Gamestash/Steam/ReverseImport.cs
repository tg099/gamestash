using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading.Channels;
using Dapper;
using Gamestash.Data;
using Gamestash.Notify;
using Gamestash.Prefill;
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
/// <param name="Done">received and checked: Gamestash packs it, the PC isn't needed for it any more</param>
/// <param name="NoRoom">turned away: the cache disk is full</param>
public sealed record ReverseStatus(string Id, int Total, int Done, int Mismatch, int NoRoom, long Bytes, bool Finished);

/// <summary>A game whose chunks Gamestash is packing (or packed since it started): how far along.</summary>
/// <param name="Fetching">what couldn't be packed was queued to come from the internet</param>
public sealed record ReverseBuilding(uint AppId, string Name, int Queued, long QueuedBytes, int Done, long Bytes, int TooLarge, int Failed, bool Fetching);

/// <summary>What became of a game's rebuilt chunks once PCs downloaded them.</summary>
public sealed record ReverseStats(int Imported, int Served, int Accepted, int Rejected);

/// <summary>
/// Rückwärts-Import: a game that is installed on a PC in the home is taken into the cache from that PC
/// instead of the internet. The browser on the PC reads the game folder and sends the plain bytes of the
/// chunks the cache lacks; Gamestash checks each against its chunk id (SHA-1) and puts it on the cache
/// disk right away (folder .reverse, table steam_reverse_spool), so the PC is done once everything is
/// sent and can be switched off. Rebuilding the chunks as Steam's CDN would send them
/// (<see cref="ChunkBuilder"/>) is CPU work and runs in the background, pausing during live client traffic.
/// <see cref="ReverseGuard"/> watches whether PCs accept the result.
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
    private readonly Db _db;
    private readonly TokenVault _vault;
    private readonly Changes _changes;
    private readonly TimeProvider _time;
    private readonly ILogger<ReverseImport> _log;
    private readonly SliceFetcher? _fetcher;
    private readonly Traffic? _traffic;
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly Channel<Spooled> _work = Channel.CreateUnbounded<Spooled>();
    private readonly int _workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
    private readonly ConcurrentDictionary<uint, DepotCtx> _depots = new();
    private readonly ConcurrentDictionary<uint, Progress> _progress = new();
    /// <summary>counts up when the spool is emptied: work queued before that is dropped</summary>
    private long _generation;
    private long _spoolBytes;
    /// <summary>a game's progress is only added to or forgotten under this: counts mustn't land in a forgotten one</summary>
    private readonly Lock _progressLock = new();
    private CancellationToken _stopping = CancellationToken.None;

    private sealed record Need(uint DepotId, DepotManifest.ChunkData Info);

    private sealed record DepotCtx(byte[] Key, ChunkTemplate Template);

    /// <summary>A chunk the PC sent, waiting on the disk to be packed.</summary>
    /// <param name="Owner">the game's progress it was counted in when queued</param>
    private sealed record Spooled(string Sha, uint AppId, uint DepotId, uint Compressed, uint Uncompressed, uint Checksum, long Generation, Progress? Owner = null);

    private sealed class Progress(string? name)
    {
        public string? Name = name;
        public int Queued, Done, TooLarge, Failed;
        public long QueuedBytes, Bytes;
        public volatile bool Fetching;
        /// <summary>1 once the rest was asked for from the internet; new chunks from a PC reset it</summary>
        public int FetchStarted;

        public ReverseBuilding View(uint appId, SteamLibrary library)
        {
            // right after a restart the library may not be loaded yet: ask again next time
            Name ??= library.Current.App(appId)?.Name;
            return new(appId, Name ?? $"App {appId}", Volatile.Read(ref Queued), Interlocked.Read(ref QueuedBytes),
                Volatile.Read(ref Done), Interlocked.Read(ref Bytes), Volatile.Read(ref TooLarge), Volatile.Read(ref Failed), Fetching);
        }
    }

    private string SpoolDir => Path.Combine(_cache.Root, ".reverse");

    private string SpoolFile(uint depotId, string sha) => Path.Combine(SpoolDir, $"{depotId}_{sha}");
    private string LegacySpoolFile(string sha) => Path.Combine(SpoolDir, sha);

    /// <summary>Kept free on the cache disk: the PC's chunks must not fill it to the last byte.</summary>
    private const long Reserve = 2L << 30;

    private sealed class Session(string id, long userId, uint appId, string game, Dictionary<string, List<Need>> needsBySha, Dictionary<uint, DepotCtx> depots)
    {
        public string Id { get; } = id;
        public long UserId { get; } = userId;
        public uint AppId { get; } = appId;
        public string Game { get; } = game;
        public Dictionary<string, List<Need>> NeedsBySha { get; } = needsBySha;
        public Dictionary<uint, DepotCtx> Depots { get; } = depots;
        public ConcurrentDictionary<string, byte> Taken { get; } = new();
        private long _touchedTicks;
        public DateTimeOffset Touched
        {
            get => new(Interlocked.Read(ref _touchedTicks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref _touchedTicks, value.UtcTicks);
        }
        public int Done, Mismatch, NoRoom;
        public long Bytes;

        public ReverseStatus Status()
        {
            var done = Volatile.Read(ref Done);
            var mismatch = Volatile.Read(ref Mismatch);
            var noRoom = Volatile.Read(ref NoRoom);
            return new(Id, NeedsBySha.Count, done, mismatch, noRoom, Interlocked.Read(ref Bytes),
                done + mismatch + noRoom >= NeedsBySha.Count);
        }
    }

    public ReverseImport(SteamLibrary library, SteamAccounts accounts, ManifestStore manifests, GameLoader loader, CdnRanking cdn,
        CacheStore cache, CacheFiles files, ReverseGuard guard, Db db, TokenVault vault, Changes changes, TimeProvider time, ILogger<ReverseImport> log,
        SliceFetcher? fetcher = null, Traffic? traffic = null)
    {
        _db = db;
        _vault = vault;
        _changes = changes;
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
        _fetcher = fetcher;
        _traffic = traffic;
    }

    // ------------------------------------------------------------------ planning
    public async Task<ReversePlan> StartAsync(uint appId, long userId, CancellationToken ct)
    {
        var app = _library.Current.App(appId) ?? throw ApiException.NotFound();
        var (_, missing, selection) = await _loader.CheckAsync(appId, ct);
        // what a PC sent already is on its way into the cache, keyed per (depot_id, sha)
        HashSet<(uint DepotId, string Sha)> spooled;
        using (var c = _db.Open())
            spooled = c.Query<(long DepotId, string Sha)>("SELECT depot_id, sha FROM steam_reverse_spool")
                .Select(r => ((uint)r.DepotId, r.Sha)).ToHashSet();
        var byDepot = missing.Where(m => !spooled.Contains((m.DepotId, m.Chunk.Sha))).GroupBy(m => m.DepotId)
            .ToDictionary(g => g.Key, g => g.Select(m => m.Chunk.Sha).ToHashSet(StringComparer.Ordinal));

        var seenNeeds = new HashSet<(uint DepotId, string Sha)>();
        var needsBySha = new Dictionary<string, List<Need>>(StringComparer.Ordinal);
        long planBytes = 0;
        var depots = new Dictionary<uint, DepotCtx>();
        var problems = new List<ReverseDepot>();
        var files = new List<ReverseFile>();
        foreach (var d in selection)
        {
            if (!byDepot.TryGetValue(d.DepotId, out var wanted) || wanted.Count == 0) continue;
            var session = _accounts.SessionFor(d.Shared ? appId : (d.DlcAppId ?? d.AppId)) ?? throw ApiException.Conflict("steam_offline");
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
            var template = await TemplateAsync(session, d.AppId, d.DepotId, wanted, key, manifest, ct);
            if (template is null)
            {
                problems.Add(new ReverseDepot(d.DepotId, "unknown_format"));
                continue;
            }
            depots[d.DepotId] = new DepotCtx(key, template);
            RememberDepot(d.DepotId, depots[d.DepotId]);

            foreach (var f in manifest.Files ?? [])
            {
                if (f.Flags.HasFlag(EDepotFileFlag.Directory) || f.Chunks.Count == 0) continue;
                List<ReverseChunk>? list = null;
                foreach (var c in f.Chunks)
                {
                    if (c.ChunkID is null) continue;
                    var sha = Convert.ToHexStringLower(c.ChunkID);
                    if (!wanted.Contains(sha) || !seenNeeds.Add((d.DepotId, sha))) continue;
                    if (!needsBySha.TryGetValue(sha, out var needList))
                    {
                        needsBySha[sha] = needList = [];
                        planBytes += c.UncompressedLength;
                    }
                    needList.Add(new Need(d.DepotId, c));
                    (list ??= []).Add(new ReverseChunk(sha, c.Offset, c.UncompressedLength));
                }
                if (list is not null) files.Add(new ReverseFile(f.FileName.Replace('\\', '/'), f.TotalSize, list));
            }
        }
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var s = new Session(id, userId, appId, app.Name, needsBySha, depots) { Touched = _time.GetUtcNow() };
        _sessions[id] = s;
        _log.LogInformation("Reverse import of {Game}: asking the PC for {Chunks} chunks in {Files} files", app.Name, needsBySha.Count, files.Count);
        return new ReversePlan(id, appId, app.Name, needsBySha.Count, planBytes, files, problems);
    }

    private async Task<DepotManifest?> FullManifestAsync(ISteamSession session, SelectedDepot d, CancellationToken ct)
    {
        var path = _manifests.FullFile(d.DepotId, d.Manifest.Gid);
        if (File.Exists(path))
        {
            try
            {
                if (DepotManifest.LoadFromFile(path) is { } known) return known;
            }
            catch (Exception e)
            {
                // a damaged copy (cut off by a crash in an older version, a bad disk): loaded again below
                _log.LogInformation("Kept manifest of depot {Depot} is unreadable, loading it again: {Message}", d.DepotId, e.Message);
            }
        }
        try
        {
            var hosts = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in _cdn.Current.Hosts)
                if (seen.Add(h.Host)) hosts.Add(h.Host);
            foreach (var h in await session.CdnHostsAsync(ct))
                if (seen.Add(h.Host)) hosts.Add(h.Host);
            if (hosts.Count == 0) hosts.Add("");

            DownloadedManifest? dm = null;
            Exception? last = null;
            foreach (var host in hosts.Take(3))
            {
                try
                {
                    dm = await session.ManifestAsync(d.AppId, d.DepotId, d.Manifest.Gid, d.Branch, host, ct);
                    break;
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    last = e;
                }
            }
            if (dm is null)
            {
                if (last is not null) throw last;
                return null;
            }
            try
            {
                _manifests.Save(dm);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                // not kept for next time; this time it is in memory
                _log.LogWarning(e, "Manifest of depot {Depot} not kept", d.DepotId);
            }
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
    private async Task<ChunkTemplate?> TemplateAsync(ISteamSession session, uint depotAppId, uint depot, HashSet<string> wanted, byte[] key, DepotManifest manifest, CancellationToken ct)
    {
        var have = manifest.Files?.SelectMany(f => f.Chunks).Where(c => c.ChunkID is not null)
            .Select(c => Convert.ToHexStringLower(c.ChunkID!)).FirstOrDefault(sha => !wanted.Contains(sha));
        if (have is not null && _files.TryCached("steam", Uri(depot, have), 8 << 20) is { } cached)
            return ChunkBuilder.TemplateOf(cached, key, _cache.Find("steam", Uri(depot, have))?.ContentType);

        var smallest = manifest.Files?.SelectMany(f => f.Chunks).Where(c => c.ChunkID is not null && wanted.Contains(Convert.ToHexStringLower(c.ChunkID!)))
            .MinBy(c => c.CompressedLength);
        if (smallest is null) return null;
        var sha = Convert.ToHexStringLower(smallest.ChunkID!);
        var hosts = new List<(string Host, string Type)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var liveHosts = await session.CdnHostsAsync(ct);
        var liveByHost = liveHosts.ToDictionary(h => h.Host, h => h, StringComparer.OrdinalIgnoreCase);
        foreach (var h in _cdn.Current.Hosts)
        {
            if (liveByHost.TryGetValue(h.Host, out var live) && !CdnRanking.IsHttpCompatible(live)) continue;
            if (seen.Add(h.Host)) hosts.Add((h.Host, live?.Type ?? h.Type));
        }
        foreach (var h in liveHosts.Where(CdnRanking.IsHttpCompatible))
            if (seen.Add(h.Host)) hosts.Add((h.Host, h.Type));
        if (hosts.Count == 0) return null;

        var uri = Uri(depot, sha);
        var headers = GameLoader.Headers.Select(h => new KeyValuePair<string, string[]>(h.Key, [h.Value])).ToList();
        foreach (var (host, type) in hosts.Take(3))
        {
            try
            {
                var pathAndQuery = uri;
                var triedToken = false;
                if (string.Equals(type, "CDN", StringComparison.OrdinalIgnoreCase))
                {
                    triedToken = true;
                    var auth = await session.CdnAuthTokenAsync(depotAppId, depot, host, ct);
                    if (auth is not null && !string.IsNullOrEmpty(auth.Token))
                        pathAndQuery = SteamCdnPool.AppendToken(uri, auth.Token);
                }
                byte[] bytes;
                try
                {
                    bytes = await _files.GetAsync("steam", "steam", host, pathAndQuery, headers, 8 << 20, ct);
                }
                catch (CacheFileException e) when (e.Status is 401 or 403 && !triedToken)
                {
                    var auth = await session.CdnAuthTokenAsync(depotAppId, depot, host, ct);
                    if (auth is null || string.IsNullOrEmpty(auth.Token)) throw;
                    bytes = await _files.GetAsync("steam", "steam", host, SteamCdnPool.AppendToken(uri, auth.Token), headers, 8 << 20, ct);
                }
                wanted.Remove(sha);
                return ChunkBuilder.TemplateOf(bytes, key, _cache.Find("steam", uri)?.ContentType);
            }
            catch (CacheFileException e)
            {
                _log.LogInformation("No sample chunk of depot {Depot} on {Host}: {Message}", depot, host, e.Message);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogInformation("No sample chunk of depot {Depot} on {Host}: {Message}", depot, host, e.Message);
            }
        }
        return null;
    }

    private static string Uri(uint depot, string sha) => $"/depot/{depot}/chunk/{sha}";

    // ------------------------------------------------------------------ receiving
    public ReverseStatus Status(string id, long userId) => Get(id, userId).Status();

    public void End(string id, long userId)
    {
        var s = Get(id, userId);
        _sessions.TryRemove(id, out _);
        MaybeFetchRest(s.AppId);
    }

    private Session Get(string id, long userId)
    {
        if (!_sessions.TryGetValue(id, out var s) || s.UserId != userId) throw ApiException.NotFound();
        s.Touched = _time.GetUtcNow();
        return s;
    }

    /// <summary>
    /// One chunk's plain bytes from the PC. Checked right away (a file from another version doesn't
    /// match) and put on the disk; packing happens later. Returns false for a mismatch.
    /// </summary>
    public async Task<bool> ReceiveAsync(string id, long userId, string sha, Stream body, CancellationToken ct)
    {
        var s = Get(id, userId);
        sha = sha.ToLowerInvariant();
        if (!s.NeedsBySha.TryGetValue(sha, out var needList) || needList.Count == 0) throw ApiException.NotFound();
        if (s.Taken.ContainsKey(sha)) return true;
        var sample = needList[0];
        var data = new byte[sample.Info.UncompressedLength];
        var read = 0;
        while (read < data.Length)
        {
            var n = await body.ReadAsync(data.AsMemory(read), ct);
            if (n == 0) break;
            read += n;
        }
        var extra = new byte[1];
        if (read != data.Length || await body.ReadAsync(extra, ct) != 0 || !SHA1.HashData(data).AsSpan().SequenceEqual(sample.Info.ChunkID))
        {
            // a request cut off half way counts as nothing: the browser sends it again
            if (read != data.Length && ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
            if (s.Taken.TryAdd(sha, 0)) Interlocked.Increment(ref s.Mismatch);
            return false;
        }
        var cacheHeadroom = _cache.LimitBytes - _cache.UsedBytes - Interlocked.Read(ref _spoolBytes);
        if (cacheHeadroom < data.Length || FreeBytes() < data.Length + Reserve)
        {
            if (s.Taken.TryAdd(sha, 0)) Interlocked.Increment(ref s.NoRoom);
            throw ApiException.Conflict("reverse_no_room");
        }
        // only now is it taken: a chunk whose upload broke off can come again
        if (!s.Taken.TryAdd(sha, 0)) return true;
        try
        {
            Spool(s, sha, needList, data);
        }
        catch
        {
            s.Taken.TryRemove(sha, out _);
            throw;
        }
        Interlocked.Increment(ref s.Done);
        Interlocked.Add(ref s.Bytes, data.Length);
        return true;
    }

    private long FreeBytes()
    {
        try
        {
            return new DriveInfo(_cache.Root).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return long.MaxValue;
        }
    }

    private void Spool(Session s, string sha, List<Need> needList, byte[] data)
    {
        Directory.CreateDirectory(SpoolDir);
        foreach (var need in needList)
        {
            var target = SpoolFile(need.DepotId, sha);
            var temp = _cache.NewTempFile();
            _cache.RegisterTemp(temp);
            try
            {
                File.WriteAllBytes(temp, data);
                File.Move(temp, target, overwrite: true);
            }
            finally
            {
                _cache.UnregisterTemp(temp);
                TryDelete(temp);
            }
            int added;
            using (var c = _db.Open())
                added = c.Execute(
                    """
                    INSERT OR IGNORE INTO steam_reverse_spool (sha, app_id, depot_id, compressed, uncompressed, checksum, received_at)
                    VALUES (@sha, @appId, @depotId, @compressed, @uncompressed, @checksum, @now)
                    """,
                    new
                    {
                        sha, appId = (long)s.AppId, depotId = (long)need.DepotId, compressed = (long)need.Info.CompressedLength,
                        uncompressed = (long)need.Info.UncompressedLength, checksum = (long)need.Info.Checksum, now = _time.GetUtcNow().ToUnixTimeSeconds(),
                    });
            // already waiting for this depot: queued once is enough
            if (added == 0) continue;
            Interlocked.Add(ref _spoolBytes, need.Info.UncompressedLength);
            Enqueue(new Spooled(sha, s.AppId, need.DepotId, need.Info.CompressedLength, need.Info.UncompressedLength, need.Info.Checksum,
                Interlocked.Read(ref _generation)), s.Game);
        }
    }

    private void Enqueue(Spooled w, string? name)
    {
        // after a restart the library may not be loaded yet: the name is looked up when shown
        Progress p;
        lock (_progressLock)
        {
            p = _progress.GetOrAdd(w.AppId, _ => new Progress(name));
            Interlocked.Increment(ref p.Queued);
            Interlocked.Add(ref p.QueuedBytes, w.Uncompressed);
            Volatile.Write(ref p.FetchStarted, 0);
        }
        _work.Writer.TryWrite(w with { Owner = p });
    }

    private void RememberDepot(uint depotId, DepotCtx ctx)
    {
        _depots[depotId] = ctx;
        using var c = _db.Open();
        c.Execute(
            """
            INSERT INTO steam_reverse_depots (depot_id, key, format, zstd_extra, content_type) VALUES (@depotId, @key, @format, @extra, @type)
            ON CONFLICT (depot_id) DO UPDATE SET key = excluded.key, format = excluded.format, zstd_extra = excluded.zstd_extra, content_type = excluded.content_type
            """,
            new { depotId = (long)depotId, key = _vault.Protect(Convert.ToBase64String(ctx.Key)), format = ctx.Template.Format.ToString(), extra = ctx.Template.ZstdExtra, type = ctx.Template.ContentType });
    }

    private DepotCtx? Depot(uint depotId)
    {
        if (_depots.TryGetValue(depotId, out var known)) return known;
        using var c = _db.Open();
        var row = c.QuerySingleOrDefault<(string Key, string Format, byte[]? Extra, string? Type)?>(
            "SELECT key, format, zstd_extra, content_type FROM steam_reverse_depots WHERE depot_id = @depotId", new { depotId = (long)depotId });
        if (row is not { } r || _vault.Unprotect(r.Key) is not { } key || !Enum.TryParse<ChunkFormat>(r.Format, out var format)) return null;
        return _depots[depotId] = new DepotCtx(Convert.FromBase64String(key), new ChunkTemplate(format, r.Extra ?? [], r.Type));
    }

    // ------------------------------------------------------------------ packing
    /// <summary>Every game with chunks waiting, and the ones packed since Gamestash started.</summary>
    public IReadOnlyList<ReverseBuilding> Building() =>
        _progress.Select(p => p.Value.View(p.Key, _library)).OrderByDescending(b => b.Queued > 0).ThenBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>Forgets the games that are through.</summary>
    public void ClearFinished()
    {
        lock (_progressLock)
            foreach (var (id, p) in _progress)
                if (Volatile.Read(ref p.Queued) <= 0) _progress.TryRemove(id, out _);
        _changes.Jobs();
    }

    /// <summary>Throws away what is still waiting to be packed: of one game, or of all (the cache is emptied).</summary>
    public void Drop(uint? appId)
    {
        List<(long DepotId, string Sha, long Uncompressed)> rows;
        using (var c = _db.Open())
        {
            rows = c.Query<(long DepotId, string Sha, long Uncompressed)>(
                "SELECT depot_id, sha, uncompressed FROM steam_reverse_spool WHERE @appId IS NULL OR app_id = @appId", new { appId = (long?)appId }).AsList();
            c.Execute("DELETE FROM steam_reverse_spool WHERE @appId IS NULL OR app_id = @appId", new { appId = (long?)appId });
        }
        // queued work for it finds neither row nor file and is skipped
        long freed = 0;
        foreach (var (depotId, sha, uncompressed) in rows)
        {
            freed += uncompressed;
            TryDelete(SpoolFile((uint)depotId, sha));
            TryDelete(LegacySpoolFile(sha));
        }
        if (appId is null)
        {
            Interlocked.Increment(ref _generation);
            Interlocked.Exchange(ref _spoolBytes, 0);
        }
        else if (freed > 0)
        {
            AdjustSpoolBytes(-freed);
        }
        lock (_progressLock)
            foreach (var (id, _) in _progress)
                if (appId is null || id == appId) _progress.TryRemove(id, out _);
        _changes.Jobs();
    }

    private void AdjustSpoolBytes(long delta)
    {
        while (true)
        {
            var cur = Interlocked.Read(ref _spoolBytes);
            var next = Math.Max(0, cur + delta);
            if (Interlocked.CompareExchange(ref _spoolBytes, next, cur) == cur) return;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        // what was waiting when Gamestash stopped goes on now
        try
        {
            using var c = _db.Open();
            var gen = Interlocked.Read(ref _generation);
            var rows = c.Query<(string Sha, long AppId, long DepotId, long Compressed, long Uncompressed, long Checksum)>(
                "SELECT sha, app_id, depot_id, compressed, uncompressed, checksum FROM steam_reverse_spool ORDER BY received_at").AsList();
            Interlocked.Exchange(ref _spoolBytes, rows.Sum(r => r.Uncompressed));
            foreach (var r in rows)
                Enqueue(new Spooled(r.Sha, (uint)r.AppId, (uint)r.DepotId, (uint)r.Compressed, (uint)r.Uncompressed, (uint)r.Checksum, gen), null);
            if (rows.Count > 0) _log.LogInformation("Reverse import: {Chunks} chunks from PCs still to pack", rows.Count);
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            _log.LogWarning(e, "Reading the reverse import's waiting chunks failed");
        }

        var workers = Enumerable.Range(0, _workers).Select(_ => Task.Run(() => WorkAsync(stoppingToken), CancellationToken.None)).ToList();
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10), _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    foreach (var (id, s) in _sessions)
                        if (_time.GetUtcNow() - s.Touched > Idle && _sessions.TryRemove(id, out _)) MaybeFetchRest(s.AppId);
                }
                catch (Exception e)
                {
                    _log.LogWarning(e, "Reverse import: tidying up idle transfers failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        _work.Writer.TryComplete();
        await Task.WhenAll(workers);
    }

    private bool HasLiveTraffic()
    {
        if (_traffic is null) return false;
        var snap = _traffic.Current;
        return snap.ClientServedSpeed > 0
            || snap.Sessions.Any(s => s.Active && !string.Equals(s.Client, "prefill", StringComparison.OrdinalIgnoreCase));
    }

    private async Task WorkAsync(CancellationToken ct)
    {
        using var zstd = new ChunkBuilder.ZstdPackers();
        try
        {
            await foreach (var w in _work.Reader.ReadAllAsync(ct))
            {
                while (!ct.IsCancellationRequested && HasLiveTraffic())
                    await Task.Delay(TimeSpan.FromMilliseconds(500), _time, ct);
                if (ct.IsCancellationRequested) break;
                var outcome = Outcome.Failed;
                try
                {
                    outcome = Build(w, zstd);
                }
                catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
                {
                    // stays in the spool: tried again after the next start
                    _log.LogWarning(e, "Packing a chunk from a PC failed");
                    outcome = Outcome.Retry;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // anything else (a damaged depot key, the packer or SteamKit throwing): this chunk failed, but
                    // the worker carries on and the chunk is counted, else the game would wait for it for ever
                    _log.LogWarning(e, "Packing a chunk from a PC failed");
                    outcome = Outcome.Failed;
                }
                Count(w, outcome);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private enum Outcome { Done, TooLarge, Failed, Retry, Dropped }

    private void Count(Spooled w, Outcome outcome)
    {
        // counted where it was queued: a game forgotten meanwhile (and maybe started again) isn't thrown off
        if (w.Owner is not { } p) return;
        Interlocked.Decrement(ref p.Queued);
        Interlocked.Add(ref p.QueuedBytes, -w.Uncompressed);
        switch (outcome)
        {
            case Outcome.Done:
                Interlocked.Increment(ref p.Done);
                Interlocked.Add(ref p.Bytes, w.Uncompressed);
                break;
            case Outcome.TooLarge:
                Interlocked.Increment(ref p.TooLarge);
                break;
            case Outcome.Failed or Outcome.Retry:
                Interlocked.Increment(ref p.Failed);
                break;
        }
        MaybeFetchRest(w.AppId);
        _changes.Jobs();
    }

    /// <summary>
    /// Once a game's chunks are all packed and no PC is sending more of it, what couldn't be packed is asked
    /// for from the internet, once: earlier, the chunks a PC is still about to send would be downloaded, too.
    /// </summary>
    private void MaybeFetchRest(uint appId)
    {
        if (_stopping.IsCancellationRequested) return;
        if (!_progress.TryGetValue(appId, out var p) || Volatile.Read(ref p.Queued) > 0) return;
        if (Volatile.Read(ref p.TooLarge) == 0 && Volatile.Read(ref p.Failed) == 0) return;
        if (_sessions.Values.Any(s => s.AppId == appId)) return;
        if (Interlocked.Exchange(ref p.FetchStarted, 1) != 0) return;
        _ = FetchRestAsync(appId, p, _stopping);
    }

    /// <summary>
    /// Parts that couldn't be packed (a few percent of a big game: Valve's packer got them smaller than
    /// Gamestash can) come from the internet now instead of when a PC first needs them: the game is
    /// complete in the cache afterwards, like after a normal download.
    /// </summary>
    private async Task FetchRestAsync(uint appId, Progress p, CancellationToken ct)
    {
        // right after a restart the spool may be through before Steam is connected: wait for it a while
        var until = _time.GetUtcNow() + TimeSpan.FromHours(1);
        var failures = 0;
        try
        {
            for (var attempt = 0; !ct.IsCancellationRequested; attempt++)
            {
                if (_library.Current.App(appId) is not null && _accounts.SessionFor(appId) is not null)
                {
                    try
                    {
                        var job = await _loader.LoadAsync(appId, PrefillReason.Install, null, ct);
                        p.Fetching = job is not null;
                        if (job is not null) _log.LogInformation("Reverse import: the parts that couldn't be packed come from the internet (job {Job})", job);
                        _changes.Jobs();
                        return;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e) when (++failures < 3)
                    {
                        _log.LogInformation(e, "Reverse import: loading the parts that couldn't be packed failed, trying again");
                        await Task.Delay(TimeSpan.FromMinutes(1), _time, ct);
                        continue;
                    }
                    catch (Exception e)
                    {
                        _log.LogWarning(e, "Reverse import: loading the parts that couldn't be packed failed");
                        return;
                    }
                }
                if (_time.GetUtcNow() > until)
                {
                    _log.LogWarning("Reverse import: Steam not ready, the parts that couldn't be packed come from the internet when a PC needs them");
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(attempt < 10 ? 2 : 30), _time, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private Outcome Build(Spooled w, ChunkBuilder.ZstdPackers zstd)
    {
        if (w.Generation != Interlocked.Read(ref _generation)) return Outcome.Dropped;
        var file = SpoolFile(w.DepotId, w.Sha);
        if (!File.Exists(file))
        {
            var legacy = LegacySpoolFile(w.Sha);
            if (File.Exists(legacy))
            {
                file = legacy;
            }
            else
            {
                // the file went missing: its row would keep the chunk out of every later plan
                using var c = _db.Open();
                if (c.Execute("DELETE FROM steam_reverse_spool WHERE depot_id = @depotId AND sha = @sha", new { depotId = (long)w.DepotId, sha = w.Sha }) > 0)
                    AdjustSpoolBytes(-w.Uncompressed);
                return Outcome.Dropped;
            }
        }
        var uri = Uri(w.DepotId, w.Sha);
        var outcome = Pack(w, file, uri, zstd);
        Unspool(w.DepotId, w.Sha, w.Uncompressed);
        return outcome;
    }

    private Outcome Pack(Spooled w, string file, string uri, ChunkBuilder.ZstdPackers zstd)
    {
        // a PC or prefill download may already have it cached or in flight
        if (_fetcher?.IsInflight("steam", uri) == true) return Outcome.Done;
        if (_cache.Find("steam", uri) is { Total: { } t } && _files.TryCached("steam", uri, t) is not null) return Outcome.Done;

        var data = File.ReadAllBytes(file);
        var info = new DepotManifest.ChunkData(Convert.FromHexString(w.Sha), w.Checksum, 0, w.Compressed, w.Uncompressed);
        if (data.Length != w.Uncompressed || !SHA1.HashData(data).AsSpan().SequenceEqual(info.ChunkID)) return Outcome.Failed;
        if (Depot(w.DepotId) is not { } depot) return Outcome.Failed;
        var chunk = ChunkBuilder.Build(data, info, depot.Template, depot.Key, out var why, zstd);
        if (chunk is null) return why == BuildFailure.TooLarge ? Outcome.TooLarge : Outcome.Failed;

        var key = new ObjectKey("steam", uri, "steam", _cdn.Best ?? "lancache.steamcontent.com");
        var meta = new SliceMeta(chunk.Length, depot.Template.ContentType ?? "application/x-steam-chunk", null, null);
        var slices = new List<(long Idx, string TempFile, int Size)>();
        try
        {
            for (var idx = 0; idx * CacheStore.SliceSize < chunk.Length || (idx == 0 && chunk.Length == 0); idx++)
            {
                var part = chunk.AsSpan(idx * CacheStore.SliceSize, Math.Min(CacheStore.SliceSize, chunk.Length - idx * CacheStore.SliceSize));
                var temp = _cache.NewTempFile();
                _cache.RegisterTemp(temp);
                slices.Add((idx, temp, part.Length));
                using var fs = File.Create(temp);
                fs.Write(part);
            }

            if (_fetcher?.IsInflight("steam", uri) == true) return Outcome.Done;
            if (_cache.Find("steam", uri) is { Total: { } existing } && _files.TryCached("steam", uri, existing) is not null) return Outcome.Done;

            var (_, _, committed) = _cache.CommitMany(key, meta, slices, onlyIfAbsent: true);
            if (committed) _guard.Imported(uri, w.AppId, w.DepotId);
            return Outcome.Done;
        }
        finally
        {
            foreach (var (_, temp, _) in slices)
            {
                _cache.UnregisterTemp(temp);
                TryDelete(temp);
            }
        }
    }

    private void Unspool(uint depotId, string sha, uint uncompressed)
    {
        using (var c = _db.Open())
            if (c.Execute("DELETE FROM steam_reverse_spool WHERE depot_id = @depotId AND sha = @sha", new { depotId = (long)depotId, sha }) > 0)
                AdjustSpoolBytes(-uncompressed);
        TryDelete(SpoolFile(depotId, sha));
        TryDelete(LegacySpoolFile(sha));
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Watches the chunks the reverse import built. The first PC that downloads one is remembered; if the
/// same PC asks for it again within a few minutes, Steam didn't accept it: the copy is dropped and the
/// chunk comes from the internet (<see cref="ICacheGuard"/>). Not asked again: accepted.
/// </summary>
public sealed class ReverseGuard : ICacheGuard, IHostedService, IDisposable
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(20);
    private readonly Db _db;
    private readonly TimeProvider _time;
    private readonly INotifier _notifier;
    private readonly ILogger<ReverseGuard> _log;
    private readonly IHttpContextAccessor? _http;
    private readonly ConcurrentDictionary<string, Entry> _open = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<PendingWrite> _pending = new();
    private readonly Lock _flushLock = new();
    private CancellationTokenSource? _stop;
    private Task? _flushLoop;
    private long _noticeAt;
    private int _disposed;

    private sealed record Entry(uint AppId, string? Client, long ServedAt);
    private sealed record PendingWrite(string Uri, string State, string? Client, long At);

    public ReverseGuard(Db db, TimeProvider time, INotifier notifier, ILogger<ReverseGuard> log, IHttpContextAccessor? http = null)
    {
        _db = db;
        _time = time;
        _notifier = notifier;
        _log = log;
        _http = http;
    }

    private long Now => _time.GetUtcNow().ToUnixTimeSeconds();
    private bool _loaded;
    private readonly Lock _load = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        _flushLoop = FlushLoopAsync(_stop.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stop is not null && Volatile.Read(ref _disposed) == 0)
        {
            _stop.Cancel();
            if (_flushLoop is not null)
                try { await _flushLoop.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken); }
                catch (Exception) { }
        }
        Flush();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop?.Cancel();
        _stop?.Dispose();
    }

    private async Task FlushLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _time);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct)) break;
                Flush();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "Reverse guard batch flush failed");
            }
        }
    }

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
        Flush();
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

        // Normal forward Range continuations (e.g. bytes=524288-1048575) and HEAD checks are not rejections.
        var req = _http?.HttpContext?.Request;
        if (req is not null)
        {
            if (HttpMethods.IsHead(req.Method)) return false;
            if (req.Headers.Range.Count > 0
                && RangeHeaderValue.TryParse(req.Headers.Range.ToString(), out var range)
                && range.Ranges.Count == 1
                && range.Ranges.First().From is > 0)
            {
                return false;
            }
        }

        var now = Now;
        if (e.Client is null)
        {
            if (_open.TryUpdate(key.Uri, e with { Client = client, ServedAt = now }, e))
                QueueWrite(key.Uri, "served", client, now);
            return false;
        }
        if (now - e.ServedAt > Window.TotalSeconds)
        {
            if (_open.TryRemove(new KeyValuePair<string, Entry>(key.Uri, e)))
                QueueWrite(key.Uri, "ok", e.Client, e.ServedAt);
            return false;
        }
        if (e.Client != client) return false;
        if (!_open.TryRemove(new KeyValuePair<string, Entry>(key.Uri, e))) return false;
        QueueWrite(key.Uri, "rejected", client, now);
        var lastNotice = Interlocked.Read(ref _noticeAt);
        if (now - lastNotice > 3600 && Interlocked.CompareExchange(ref _noticeAt, now, lastNotice) == lastNotice)
            _notifier.Notify(NoticeKind.Problem, t => t.RebuiltChunksRejected());
        _log.LogWarning("Rebuilt chunk {Uri} asked for again by {Client}: counted as rejected", key.Uri, client);
        return true;
    }

    private void QueueWrite(string uri, string state, string? client, long at) =>
        _pending.Enqueue(new PendingWrite(uri, state, client, at));

    internal void Flush()
    {
        if (_pending.IsEmpty) return;
        lock (_flushLock)
        {
            if (_pending.IsEmpty) return;
            var batch = new List<PendingWrite>();
            while (_pending.TryDequeue(out var w))
                batch.Add(w);
            if (batch.Count == 0) return;

            try
            {
                using var c = _db.Open();
                using var tx = c.BeginTransaction();
                foreach (var w in batch)
                    c.Execute(
                        "UPDATE steam_reverse SET state = @State, served_to = @Client, served_at = @At WHERE uri = @Uri",
                        w, tx);
                tx.Commit();
            }
            catch
            {
                foreach (var w in batch) _pending.Enqueue(w);
                throw;
            }
        }
    }

    public ReverseStats Stats(uint appId)
    {
        Load();
        var now = Now;
        // served and not asked again within the window: accepted
        foreach (var (uri, e) in _open)
            if (e.AppId == appId && e.Client is not null && now - e.ServedAt > Window.TotalSeconds && _open.TryRemove(new KeyValuePair<string, Entry>(uri, e)))
                QueueWrite(uri, "ok", e.Client, e.ServedAt);
        Flush();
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
        Flush();
        using var c = _db.Open();
        var uris = c.Query<string>("SELECT uri FROM steam_reverse WHERE app_id = @appId AND state != 'rejected'", new { appId = (long)appId }).AsList();
        c.Execute("DELETE FROM steam_reverse WHERE app_id = @appId", new { appId = (long)appId });
        foreach (var u in uris) _open.TryRemove(u, out _);
        return uris;
    }
}

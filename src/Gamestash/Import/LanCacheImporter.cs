using System.IO.Enumeration;
using Dapper;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gamestash.Data;
using Gamestash.Notify;
using Gamestash.Proxy;
using Gamestash.Web;
using Microsoft.Data.Sqlite;

namespace Gamestash.Import;

/// <summary>Where the old LanCache cache is mounted in the container (GAMESTASH_IMPORT_DIR); null if not given.</summary>
public sealed record ImportOptions(string? Dir)
{
    public static ImportOptions From(IConfiguration c) =>
        new(c["GAMESTASH_IMPORT_DIR"] is { Length: > 0 } d ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(d.Trim())) : null);
}

/// <summary>Files and bytes of one platform or one skip reason.</summary>
public sealed class Tally
{
    public string Name { get; set; } = "";
    public long Files { get; set; }
    public long Bytes { get; set; }
}

/// <summary>What a check or an import has found so far, or found in the end.</summary>
public sealed class ImportReport
{
    /// <summary>"check" (only looks) or "import"</summary>
    public string Mode { get; set; } = "check";
    public long StartedAt { get; set; }
    public long? FinishedAt { get; set; }
    public bool Cancelled { get; set; }
    public string? Error { get; set; }
    /// <summary>all files looked at, usable or not</summary>
    public long Files { get; set; }
    public long Bytes { get; set; }
    /// <summary>valid LanCache pieces: what a check would take over</summary>
    public long Found { get; set; }
    public long FoundBytes { get; set; }
    /// <summary>import: pieces newly in the cache index</summary>
    public long Imported { get; set; }
    public long ImportedBytes { get; set; }
    /// <summary>files changed in the last minutes: LanCache is probably still running</summary>
    public long Recent { get; set; }
    /// <summary>folders Gamestash may not open</summary>
    public long BlockedDirs { get; set; }
    /// <summary>Gamestash may read but not delete the files: it couldn't make room later</summary>
    public bool ReadOnly { get; set; }
    /// <summary>per platform: what is (check: would be) taken over</summary>
    public List<Tally> Services { get; set; } = [];
    public List<Tally> Skipped { get; set; } = [];

    // live only: speed of this run (a resumed import counts from where it continued)
    [JsonIgnore] internal long SessionStart;
    [JsonIgnore] internal long SessionFiles;
    [JsonIgnore] internal long SessionBytes;

    internal void Add(List<Tally> list, string name, long bytes)
    {
        var t = list.Find(x => x.Name == name);
        if (t is null) list.Add(t = new Tally { Name = name });
        t.Files++;
        t.Bytes += bytes;
    }

    internal ImportReport Copy()
    {
        var c = (ImportReport)MemberwiseClone();
        c.Services = [.. Services.OrderByDescending(x => x.Bytes).Select(x => new Tally { Name = x.Name, Files = x.Files, Bytes = x.Bytes })];
        c.Skipped = [.. Skipped.OrderByDescending(x => x.Files).Select(x => new Tally { Name = x.Name, Files = x.Files, Bytes = x.Bytes })];
        return c;
    }
}

/// <summary>
/// Takes over an existing LanCache cache in place: every nginx cache file is one 1 MiB slice of a URL, so
/// the cache index gets a row pointing at the file and the position of the body in it. Nothing is copied,
/// nothing downloaded again. Works through ~1.5 million files in a fixed order (sorted folders), in batches
/// of a few thousand rows per transaction; an interrupted import continues after the last finished batch,
/// and running it again only adds what isn't indexed yet. It reads with few threads and slows down while
/// PCs are loading from the cache, so the cache stays fast meanwhile.
/// </summary>
public sealed class LanCacheImporter : BackgroundService
{
    public const string SteamHost = "lancache.steamcontent.com";
    private const string CheckKey = "import.check", ResultKey = "import.result", CompletedKey = "import.completed_at", CheckpointKey = "import.checkpoint", DirsKey = "import.dirs";
    internal const int BatchFiles = 400;
    private static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ImportOptions _options;
    private readonly GamestashConfig _config;
    private readonly Db _db;
    private readonly Settings _settings;
    private readonly CacheStore _store;
    private readonly CacheDomains _domains;
    private readonly Traffic _traffic;
    private readonly INotifier _notifier;
    private readonly TimeProvider _time;
    private readonly ILogger<LanCacheImporter> _log;
    private readonly Lock _gate = new();
    private volatile string[] _ownedPrefixes;
    private ImportReport? _live;
    private CancellationTokenSource? _cancel;
    private Task _job = Task.CompletedTask;
    private CancellationToken _stopping;

    public LanCacheImporter(ImportOptions options, GamestashConfig config, Db db, Settings settings, CacheStore store, CacheDomains domains,
        Traffic traffic, INotifier notifier, TimeProvider time, ILogger<LanCacheImporter> log)
    {
        _options = options;
        _config = config;
        _db = db;
        _settings = settings;
        _store = store;
        _domains = domains;
        _traffic = traffic;
        _notifier = notifier;
        _time = time;
        _log = log;
        var completed = settings.Get<long?>(CompletedKey) is not null;
        var savedDirs = settings.Get<string[]>(DirsKey) ?? [];
        var prefixes = savedDirs.Select(NormalizePrefix).Distinct(StringComparer.Ordinal).ToList();
        if (completed && options.Dir is not null)
        {
            var p = NormalizePrefix(options.Dir);
            if (!prefixes.Contains(p, StringComparer.Ordinal)) prefixes.Add(p);
        }
        _ownedPrefixes = [.. prefixes];
        // once slices from an import folder are indexed, evicting/deleting them removes their files too
        store.OwnsForeignFile = OwnsFile;
    }

    private long Now => _time.GetUtcNow().ToUnixTimeSeconds();

    public bool Running
    {
        get { lock (_gate) return _live is not null; }
    }

    private static string NormalizePrefix(string dir)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }

    internal bool OwnsFile(string path)
    {
        var prefixes = _ownedPrefixes;
        if (prefixes.Length == 0) return false;
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        foreach (var prefix in prefixes)
            if (full.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }

    // ------------------------------------------------------------------ status, start, cancel
    public sealed record Status(
        string? Dir,
        bool DirExists,
        bool? Writable,
        long? CompletedAt,
        bool Running,
        bool Resumable,
        ImportReport? Job,
        double? Rate,
        double? FileRate,
        double? EtaSeconds,
        ImportReport? Check,
        ImportReport? Result);

    public Status Current()
    {
        ImportReport? job;
        lock (_gate) job = _live?.Copy();
        var check = _settings.Get<ImportReport>(CheckKey);
        double? rate = null, fileRate = null, eta = null;
        if (job is not null)
        {
            var secs = Math.Max(1, Now - job.SessionStart);
            rate = job.SessionBytes / (double)secs;
            fileRate = job.SessionFiles / (double)secs;
            // the last check tells how much there is in all
            if (check is { Files: > 0 } && fileRate > 0 && job.SessionFiles > 200)
                eta = Math.Max(0, check.Files - job.Files) / fileRate;
        }
        var dirExists = _options.Dir is not null && Directory.Exists(_options.Dir);
        return new Status(
            _options.Dir,
            dirExists,
            dirExists ? WritableCached() : null,
            _settings.Get<long?>(CompletedKey),
            job is not null,
            _settings.Get<Checkpoint>(CheckpointKey) is not null,
            job, rate, fileRate, eta,
            check,
            _settings.Get<ImportReport>(ResultKey));
    }

    /// <summary>Starts a check (<paramref name="import"/> false: only looks, writes nothing) or the import.</summary>
    public void Begin(bool import)
    {
        var dir = _options.Dir ?? throw ApiException.BadRequest("import_no_dir");
        if (!Directory.Exists(dir)) throw ApiException.BadRequest("import_dir_missing");
        if (Overlaps(dir, _config.CacheDir) || Overlaps(dir, _config.DataDir)) throw ApiException.BadRequest("import_overlaps");
        // Gamestash deletes these files later to make room; on a read-only mount that would silently fail
        if (import && !Writable()) throw ApiException.BadRequest("import_readonly");
        lock (_gate)
        {
            if (_live is not null) throw ApiException.Conflict("import_busy");
            var report = import && _settings.Get<Checkpoint>(CheckpointKey) is { } cp ? cp.Report : new ImportReport { Mode = import ? "import" : "check", StartedAt = Now };
            report.SessionStart = Now;
            report.SessionFiles = report.SessionBytes = 0;
            _live = report;
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
            var ct = _cancel.Token;
            _job = Task.Factory.StartNew(() => Run(dir, import, report, ct), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    public void Cancel()
    {
        lock (_gate) _cancel?.Cancel();
    }

    /// <summary>Waits for the running job (tests).</summary>
    internal Task Idle()
    {
        lock (_gate) return _job;
    }

    private static bool Overlaps(string a, string b)
    {
        var x = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)) + Path.DirectorySeparatorChar;
        var y = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)) + Path.DirectorySeparatorChar;
        return x.StartsWith(y, StringComparison.Ordinal) || y.StartsWith(x, StringComparison.Ordinal);
    }

    private sealed record WritableProbe(long At, bool Ok);
    private volatile WritableProbe _writable = new(long.MinValue / 2, false);

    // the status is polled every second or two during an import: probe at most once a minute
    private bool WritableCached()
    {
        var w = _writable;
        if (Now - w.At > 60)
        {
            w = new WritableProbe(Now, Writable());
            _writable = w;
        }
        return w.Ok;
    }

    private bool Writable() => Writable(_options.Dir!);

    private static bool Writable(string dir)
    {
        var probe = Path.Combine(dir, $".gamestash-write-test-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        return Task.CompletedTask;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Cancel();
        await Task.WhenAny(Idle(), Task.Delay(Timeout.Infinite, cancellationToken));
        await base.StopAsync(cancellationToken);
    }

    // ------------------------------------------------------------------ the walk
    private sealed record Checkpoint(string Dir, ImportReport Report);

    private sealed record FileItem(string Path, long Length, long Mtime);

    private sealed record DirWork(string Rel, List<FileItem> Files);

    private void Run(string root, bool import, ImportReport report, CancellationToken ct)
    {
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        }
        catch (Exception e) when (e is PlatformNotSupportedException or ThreadStateException)
        {
            // fine: the limited parallelism is what really keeps the cache fast
        }
        var started = Now;
        var services = _domains.Services.ToHashSet(StringComparer.Ordinal);
        string[]? resume = import && _settings.Get<Checkpoint>(CheckpointKey) is { } cp ? cp.Dir.Split('/', StringSplitOptions.RemoveEmptyEntries) : null;
        _log.LogInformation("LanCache {Mode} of {Dir} started{Resume}", import ? "import" : "check", root, resume is null ? "" : $", continuing after {string.Join('/', resume)}");
        try
        {
            var batch = new List<DirWork>();
            var inBatch = 0;
            var probed = false;
            foreach (var dir in Walk(root, [], resume, report, ct))
            {
                batch.Add(dir);
                inBatch += dir.Files.Count;
                if (inBatch < BatchFiles) continue;
                if (!Process(root, batch, import, report, services, ref probed, ct)) return;
                batch.Clear();
                inBatch = 0;
            }
            if (batch.Count > 0 && !Process(root, batch, import, report, services, ref probed, ct)) return;
            Finish(report, import, cancelled: false, error: null);
        }
        catch (OperationCanceledException)
        {
            Finish(report, import, cancelled: true, error: null);
        }
        catch (Exception e)
        {
            // anything else as well: the job must end, or every later start answers "busy" until a restart
            _log.LogError(e, "LanCache {Mode} failed", import ? "import" : "check");
            Finish(report, import, cancelled: false, error: "failed");
        }
        _log.LogInformation("LanCache {Mode} {How} after {Seconds} s: {Files} files, {Found} usable ({Gb:F1} GB), {Imported} newly indexed",
            import ? "import" : "check", report.Cancelled ? "cancelled" : report.Error is null ? "done" : "failed", Now - started,
            report.Files, report.Found, report.FoundBytes / 1e9, report.Imported);
    }

    private void Finish(ImportReport report, bool import, bool cancelled, string? error)
    {
        ImportReport? notifyFinal = null;
        lock (_gate)
        {
            report.FinishedAt = Now;
            report.Cancelled = cancelled;
            report.Error = error;
            var final = report.Copy();
            if (!import) _settings.Set(CheckKey, final);
            else
            {
                _settings.Set(ResultKey, final);
                if (!cancelled && error is null)
                {
                    _settings.Set<long?>(CompletedKey, final.FinishedAt);
                    using (var c = _db.Open()) c.Execute("DELETE FROM settings WHERE key = @k", new { k = CheckpointKey });
                    notifyFinal = final;
                }
            }
            _live = null;
            _cancel?.Dispose();
            _cancel = null;
        }
        if (notifyFinal is not null)
        {
            try
            {
                _notifier.Notify(NoticeKind.ImportFinished, t => t.ImportFinished(notifyFinal.ImportedBytes, notifyFinal.Imported, SkippedFiles(notifyFinal)));
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "Import notice not sent");
            }
        }
    }

    // what couldn't be used; pieces that were already in the cache don't count
    private static long SkippedFiles(ImportReport r) => r.Skipped.Where(x => x.Name != Name(SkipReason.Known)).Sum(x => x.Files);

    /// <summary>
    /// Folders depth-first in ordinal order, each with its files. With <paramref name="resume"/> (the last
    /// folder of the last committed batch) everything up to and including it is passed over.
    /// </summary>
    private IEnumerable<DirWork> Walk(string dir, string[] rel, string[]? resume, ImportReport report, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cmp = resume is null ? 1 : Compare(rel, resume);
        var onPath = resume is not null && rel.Length <= resume.Length && rel.AsSpan().SequenceEqual(resume.AsSpan(0, rel.Length));
        // before the checkpoint and not one of its parents: done in the run that was interrupted
        if (cmp < 0 && !onPath) yield break;

        List<FileItem> files = [];
        List<string> subdirs = [];
        var cutoff = (_time.GetUtcNow() - RecentWindow).ToUnixTimeSeconds();
        long recent = 0;
        try
        {
            var entries = new FileSystemEnumerable<(bool Dir, string Name, long Length, long Mtime)>(dir,
                (ref FileSystemEntry e) => (e.IsDirectory, e.FileName.ToString(), e.IsDirectory ? 0 : e.Length, e.LastWriteTimeUtc.ToUnixTimeSeconds()),
                new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint });
            foreach (var e in entries)
            {
                // hidden entries are never nginx's (its names are hex); Gamestash's write probe starts with "."
                if (e.Name.StartsWith('.')) continue;
                if (e.Dir) subdirs.Add(e.Name);
                else
                {
                    files.Add(new FileItem(Path.Combine(dir, e.Name), e.Length, e.Mtime));
                    if (e.Mtime > cutoff) recent++;
                }
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            lock (_gate) report.BlockedDirs++;
            yield break;
        }
        if (recent > 0)
            lock (_gate) report.Recent += recent;

        // the folder's own files come before its subfolders; a parent of the checkpoint had its files done
        if (cmp > 0 && files.Count > 0) yield return new DirWork(string.Join('/', rel), files);
        subdirs.Sort(StringComparer.Ordinal);
        foreach (var sub in subdirs)
            foreach (var w in Walk(Path.Combine(dir, sub), [.. rel, sub], resume, report, ct))
                yield return w;
        // an empty-folder end: still a point to continue from
        if (cmp > 0 && files.Count == 0 && subdirs.Count == 0) yield return new DirWork(string.Join('/', rel), files);
    }

    /// <summary>Depth-first order of two folder paths: a parent comes before its children.</summary>
    internal static int Compare(string[] a, string[] b)
    {
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var c = string.CompareOrdinal(a[i], b[i]);
            if (c != 0) return c;
        }
        return a.Length.CompareTo(b.Length);
    }

    // ------------------------------------------------------------------ one batch
    private sealed record Item(FileItem File, NginxCacheEntry Entry, string Ident, string Service, string Host);

    private bool Process(string root, List<DirWork> batch, bool import, ImportReport report, HashSet<string> services, ref bool probed, CancellationToken ct)
    {
        var files = batch.SelectMany(d => d.Files).ToArray();
        var results = new NginxParse[files.Length];
        // PCs loading from the cache come first: one reader then, and a pause after each batch
        var busy = _traffic.Current.ServedSpeed > 5_000_000;
        Parallel.For(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = busy ? 1 : Math.Clamp(Environment.ProcessorCount / 2, 1, 4), CancellationToken = ct },
            i => results[i] = NginxCacheFile.Parse(files[i].Path, files[i].Length));
        ct.ThrowIfCancellationRequested();

        var items = new List<Item>(files.Length);
        var skipped = new List<(SkipReason Reason, long Bytes)>();
        for (var i = 0; i < files.Length; i++)
        {
            if (results[i].Entry is { } e)
            {
                var (ident, service, host) = Classify(e.Ident, services);
                items.Add(new Item(files[i], e, ident, service, host));
            }
            else skipped.Add((results[i].Reason, files[i].Length));
        }

        // nginx makes its folders for its own user: probe the folder of the first valid nginx cache file
        // rather than an unrelated top-level file like readme.txt
        if (!probed && items.Count > 0)
        {
            probed = true;
            if (!Writable(Path.GetDirectoryName(items[0].File.Path)!))
            {
                lock (_gate) report.ReadOnly = true;
                if (import)
                {
                    Finish(report, import, cancelled: false, error: "readonly");
                    return false;
                }
            }
        }

        var outcome = import ? Write(root, items, batch[^1].Rel, files, skipped, report) : [.. items.Select(x => (x, (SkipReason?)null))];
        lock (_gate) Apply(report, files, skipped, outcome, import);
        if (busy) Thread.Sleep(200);
        return true;
    }

    private static void Apply(ImportReport r, FileItem[] files, List<(SkipReason Reason, long Bytes)> skipped, List<(Item Item, SkipReason? Skip)> outcome, bool import)
    {
        r.Files += files.Length;
        r.SessionFiles += files.Length;
        foreach (var f in files)
        {
            r.Bytes += f.Length;
            r.SessionBytes += f.Length;
        }
        foreach (var (reason, bytes) in skipped) r.Add(r.Skipped, Name(reason), bytes);
        foreach (var (it, skip) in outcome)
        {
            r.Found++;
            r.FoundBytes += it.Entry.Size;
            if (skip is { } why) r.Add(r.Skipped, Name(why), it.File.Length);
            else
            {
                if (import)
                {
                    r.Imported++;
                    r.ImportedBytes += it.Entry.Size;
                }
                r.Add(r.Services, it.Service, it.Entry.Size);
            }
        }
    }

    internal static string Name(SkipReason r) => r.ToString().ToLowerInvariant();

    /// <summary>
    /// The cache identity as Gamestash's proxy builds it, from LanCache's: "steam"; a platform name (LanCache
    /// maps every host on the cache-domains list to its platform); or a host (older setups, unlisted hosts).
    /// </summary>
    internal (string Ident, string Service, string Host) Classify(string ident, HashSet<string> services)
    {
        var lower = ident.ToLowerInvariant();
        if (lower == "steam") return ("steam", "steam", SteamHost);
        if (services.Contains(lower)) return (lower, lower, lower);
        // $http_host may carry a port; the proxy keys by the bare host
        var host = lower;
        if (host.LastIndexOf(':') is var colon and > 0 && !host.Contains(']')) host = host[..colon];
        return _domains.ServiceOf(host) is { } svc ? (svc, svc, host) : (host, "other", host);
    }

    /// <summary>
    /// Writes in small transactions under <see cref="CacheStore.Import"/> so live downloads never hit SQLITE_BUSY:
    /// objects upserted, slices inserted unless already there, totals added up, import folder ownership persisted
    /// from the first imported batch, and the checkpoint moved on the final chunk.
    /// </summary>
    private List<(Item Item, SkipReason? Skip)> Write(string root, List<Item> items, string lastDir, FileItem[] files, List<(SkipReason Reason, long Bytes)> skipped, ImportReport report)
    {
        var outcome = new List<(Item Item, SkipReason? Skip)>(items.Count);
        var now = Now;
        var prefix = NormalizePrefix(root);
        var chunks = items.Count > 0 ? items.Chunk(BatchFiles).ToArray() : [[]];

        for (var chunkIdx = 0; chunkIdx < chunks.Length; chunkIdx++)
        {
            var chunk = chunks[chunkIdx];
            var isLast = chunkIdx == chunks.Length - 1;
            string[]? nextDirs = null;

            _store.Import((c, tx) =>
            {
                var sqlTx = (SqliteTransaction)tx;
                using var upsert = Command(c, sqlTx, """
                    INSERT INTO cache_objects (ident, uri, service, host, grp, total, content_type, content_encoding, last_modified, created_at, last_access)
                    VALUES ($ident, $uri, $service, $host, $grp, $total, $ct, $ce, $lm, $now, $access)
                    ON CONFLICT (ident, uri) DO UPDATE SET
                        content_type = CASE WHEN cache_objects.total IS NULL THEN excluded.content_type ELSE cache_objects.content_type END,
                        content_encoding = CASE WHEN cache_objects.total IS NULL THEN excluded.content_encoding ELSE cache_objects.content_encoding END,
                        last_modified = CASE WHEN cache_objects.total IS NULL THEN excluded.last_modified ELSE cache_objects.last_modified END,
                        total = COALESCE(cache_objects.total, excluded.total),
                        last_access = MAX(cache_objects.last_access, excluded.last_access)
                    RETURNING id, total
                    """, "$ident", "$uri", "$service", "$host", "$grp", "$total", "$ct", "$ce", "$lm", "$now", "$access");
                using var slice = Command(c, sqlTx,
                    "INSERT OR IGNORE INTO cache_slices (object_id, idx, size, file, data_offset) VALUES ($id, $idx, $size, $file, $offset)",
                    "$id", "$idx", "$size", "$file", "$offset");
                using var sums = Command(c, sqlTx,
                    "UPDATE cache_objects SET stored_bytes = stored_bytes + $bytes, slice_count = slice_count + $n WHERE id = $id",
                    "$bytes", "$n", "$id");
                using var mark = Command(c, sqlTx,
                    "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT (key) DO UPDATE SET value = excluded.value",
                    "$key", "$value");

                long added = 0;
                foreach (var group in chunk.GroupBy(x => (x.Ident, x.Entry.Uri)))
                {
                    var first = group.First();
                    var e = first.Entry;
                    // LanCache's last use of the file carries over, so the longest unused imports make room first
                    Set(upsert, first.Ident, e.Uri, first.Service, first.Host, CacheGroups.Of(first.Service, first.Host, e.Uri), e.Total,
                        e.ContentType, e.ContentEncoding, e.LastModified, now, group.Max(x => x.File.Mtime));
                    long id, total;
                    using (var r = upsert.ExecuteReader())
                    {
                        r.Read();
                        id = r.GetInt64(0);
                        total = r.IsDBNull(1) ? -1 : r.GetInt64(1);
                    }
                    long bytes = 0, n = 0;
                    foreach (var it in group)
                    {
                        // another version of the file is cached already: these bytes don't belong to it
                        if (it.Entry.Total != total)
                        {
                            outcome.Add((it, SkipReason.Changed));
                            continue;
                        }
                        Set(slice, id, it.Entry.Index, it.Entry.Size, it.File.Path, it.Entry.DataOffset);
                        if (slice.ExecuteNonQuery() == 0)
                        {
                            outcome.Add((it, SkipReason.Known));
                            continue;
                        }
                        bytes += it.Entry.Size;
                        n++;
                        outcome.Add((it, null));
                    }
                    if (n > 0)
                    {
                        Set(sums, bytes, n, id);
                        sums.ExecuteNonQuery();
                        added += bytes;
                    }
                }

                if (added > 0 && !_ownedPrefixes.Contains(prefix, StringComparer.Ordinal))
                {
                    nextDirs = [.. _ownedPrefixes, prefix];
                    Set(mark, DirsKey, JsonSerializer.Serialize(nextDirs, Json));
                    mark.ExecuteNonQuery();
                }

                if (isLast)
                {
                    // where to continue after an interruption, with the counts as they are once this batch is in
                    ImportReport after;
                    lock (_gate) after = report.Copy();
                    Apply(after, files, skipped, outcome, import: true);
                    Set(mark, CheckpointKey, JsonSerializer.Serialize(new Checkpoint(lastDir, after), Json));
                    mark.ExecuteNonQuery();
                }
                return added;
            });

            if (nextDirs is not null) _ownedPrefixes = nextDirs;
        }
        return outcome;
    }

    private static SqliteCommand Command(SqliteConnection c, SqliteTransaction tx, string sql, params string[] names)
    {
        var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var n in names) cmd.Parameters.Add(new SqliteParameter { ParameterName = n });
        cmd.Prepare();
        return cmd;
    }

    private static void Set(SqliteCommand cmd, params object?[] values)
    {
        for (var i = 0; i < values.Length; i++) cmd.Parameters[i].Value = values[i] ?? DBNull.Value;
    }
}

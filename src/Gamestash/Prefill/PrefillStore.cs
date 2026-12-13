using System.Text.Json;
using Dapper;
using Gamestash.Data;
using Microsoft.Data.Sqlite;

namespace Gamestash.Prefill;

public static class JobStates
{
    public const string Waiting = "waiting";
    public const string Running = "running";
    public const string Paused = "paused";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool Open(string state) => state is Waiting or Running or Paused;
}

/// <summary>A queued job as stored. Byte counts: total = all items; needed = what still has to come from the internet.</summary>
public sealed class JobRow
{
    public long Id { get; set; }
    public string Service { get; set; } = "";
    public string Ident { get; set; } = "";
    public string GameId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Reason { get; set; } = "";
    public int Priority { get; set; }
    public long? RequestedBy { get; set; }
    public string Headers { get; set; } = "[]";
    public string State { get; set; } = JobStates.Waiting;
    public long CreatedAt { get; set; }
    public long? StartedAt { get; set; }
    public long? FinishedAt { get; set; }
    public long ItemsTotal { get; set; }
    public long ItemsDone { get; set; }
    public long ItemsFailed { get; set; }
    public long BytesTotal { get; set; }
    public long BytesDone { get; set; }
    public long BytesNeeded { get; set; }
    public long BytesFetched { get; set; }
    /// <summary>Someone moved it to its place by hand: sorting by play habits leaves it there.</summary>
    public bool Placed { get; set; }

    public IReadOnlyList<KeyValuePair<string, string[]>> HeaderList() =>
        (JsonSerializer.Deserialize<string[][]>(Headers) ?? [])
            .Where(h => h.Length == 2)
            .Select(h => new KeyValuePair<string, string[]>(h[0], [h[1]]))
            .ToList();
}

public sealed class ItemRow
{
    public long Id { get; set; }
    public long JobId { get; set; }
    public string Host { get; set; } = "";
    public string Path { get; set; } = "";
    public string Uri { get; set; } = "";
    public long Size { get; set; }
    public long Cached { get; set; }
    public int Attempts { get; set; }
    /// <summary>Only these slices of the file (<see cref="SliceSpec"/>), or null for all of it.</summary>
    public string? Slices { get; set; }
}

/// <summary>
/// The queue in SQLite: one row per job, one per file (a Steam update easily has 100 000 chunks). Items
/// are inserted with one prepared statement in one transaction, and how much of each is already cached
/// is worked out in one statement against the cache index, so a big job is queued in about a second.
/// </summary>
public sealed class PrefillStore(Db db, TimeProvider time, Web.Changes changes)
{
    public const int ItemPending = 0;
    public const int ItemDone = 1;
    public const int ItemFailed = 2;

    /// <summary>Rows per SQLite write transaction during bulk insert/delete so live cache commits never wait long.</summary>
    internal const int BatchSize = 2000;

    private const string JobColumns = """
        id, service, ident, game_id, title, reason, priority, requested_by, headers, state, created_at, started_at,
        finished_at, items_total, items_done, items_failed, bytes_total, bytes_done, bytes_needed, bytes_fetched, placed
        """;

    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    internal static (string Path, string Uri) NormalizePath(string rawPath)
    {
        var path = rawPath.StartsWith('/') ? rawPath : "/" + rawPath;
        var q = path.IndexOf('?');
        return (path, q >= 0 ? path[..q] : path);
    }

    public long Insert(PrefillJob job)
    {
        var now = Now;
        var headers = JsonSerializer.Serialize(job.Headers.Select(h => new[] { h.Key, h.Value }).ToArray());
        // Deduplicate by normalized URI before batching, matching UNIQUE (job_id, uri) + INSERT OR IGNORE
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<(string Host, string Path, string Uri, long Size, string? Slices)>(job.Items.Count);
        foreach (var item in job.Items)
        {
            var (path, uri) = NormalizePath(item.Path);
            if (!seen.Add(uri)) continue;
            items.Add((item.Host.ToLowerInvariant(), path, uri, Math.Max(0, item.Size), item.Slices));
        }

        long id;
        using (var c = db.Open())
        {
            id = c.ExecuteScalar<long>(
                """
                INSERT INTO prefill_jobs (service, ident, game_id, title, reason, priority, requested_by, headers, state, created_at, items_total, bytes_total)
                VALUES (@Service, @Ident, @GameId, @Title, @reason, @Priority, @RequestedBy, @headers, 'inserting', @now, 0, 0) RETURNING id
                """,
                new { job.Service, job.Ident, job.GameId, job.Title, reason = job.Reason.ToString().ToLowerInvariant(), job.Priority, job.RequestedBy, headers, now });
        }

        try
        {
            long prevMaxId = 0;
            for (var offset = 0; offset < items.Count; offset += BatchSize)
            {
                var end = Math.Min(offset + BatchSize, items.Count);
                using var c = db.Open();
                using var tx = c.BeginTransaction();
                using (var insert = c.CreateCommand())
                {
                    insert.Transaction = tx;
                    insert.CommandText = "INSERT OR IGNORE INTO prefill_items (job_id, host, path, uri, size, slices) VALUES ($job, $host, $path, $uri, $size, $slices)";
                    var pJob = insert.Parameters.Add("$job", SqliteType.Integer);
                    var pHost = insert.Parameters.Add("$host", SqliteType.Text);
                    var pPath = insert.Parameters.Add("$path", SqliteType.Text);
                    var pUri = insert.Parameters.Add("$uri", SqliteType.Text);
                    var pSize = insert.Parameters.Add("$size", SqliteType.Integer);
                    var pSlices = insert.Parameters.Add("$slices", SqliteType.Text);
                    insert.Prepare();
                    pJob.Value = id;
                    for (var i = offset; i < end; i++)
                    {
                        var it = items[i];
                        pHost.Value = it.Host;
                        pPath.Value = it.Path;
                        pUri.Value = it.Uri;
                        pSize.Value = it.Size;
                        pSlices.Value = (object?)it.Slices ?? DBNull.Value;
                        insert.ExecuteNonQuery();
                    }
                }

                // what the cache already holds of each file in this batch: those bytes never come from the internet again
                c.Execute(
                    """
                    UPDATE prefill_items SET cached = COALESCE((
                        SELECT SUM(s.size) FROM cache_objects o JOIN cache_slices s ON s.object_id = o.id
                        WHERE o.ident = @ident AND o.uri = prefill_items.uri), 0)
                    WHERE job_id = @id AND id > @prevMaxId
                    """,
                    new { id, ident = job.Ident, prevMaxId }, tx);
                // parts of files: only the listed slices count
                foreach (var (itemId, uri, slices) in c.Query<(long, string, string)>(
                             "SELECT id, uri, slices FROM prefill_items WHERE job_id = @id AND id > @prevMaxId AND slices IS NOT NULL",
                             new { id, prevMaxId }, tx).AsList())
                {
                    var wanted = SliceSpec.Parse(slices).ToHashSet();
                    var have = c.Query<(long Idx, long Size)>(
                        "SELECT s.idx, s.size FROM cache_objects o JOIN cache_slices s ON s.object_id = o.id WHERE o.ident = @ident AND o.uri = @uri",
                        new { ident = job.Ident, uri }, tx);
                    var cached = have.Where(h => wanted.Contains(h.Idx)).Sum(h => h.Size);
                    c.Execute("UPDATE prefill_items SET cached = @cached WHERE id = @itemId", new { cached, itemId }, tx);
                }
                prevMaxId = c.ExecuteScalar<long>("SELECT COALESCE(MAX(id), @prevMaxId) FROM prefill_items WHERE job_id = @id AND id > @prevMaxId", new { id, prevMaxId }, tx);
                tx.Commit();
            }

            using (var c = db.Open())
            using (var tx = c.BeginTransaction())
            {
                c.Execute(
                    """
                    UPDATE prefill_jobs SET
                        state = 'waiting',
                        items_total = (SELECT COUNT(*) FROM prefill_items WHERE job_id = @id),
                        bytes_total = (SELECT COALESCE(SUM(size), 0) FROM prefill_items WHERE job_id = @id),
                        bytes_needed = (SELECT COALESCE(SUM(MAX(size - cached, 0)), 0) FROM prefill_items WHERE job_id = @id)
                    WHERE id = @id AND state = 'inserting'
                    """,
                    new { id }, tx);
                tx.Commit();
            }
        }
        catch
        {
            try
            {
                DeleteItemsBatched(id);
                using var c = db.Open();
                c.Execute("DELETE FROM prefill_jobs WHERE id = @id AND state = 'inserting'", new { id });
            }
            catch
            {
                // best-effort cleanup; ResetRunning also removes stale 'inserting' rows
            }
            throw;
        }

        changes.Jobs();
        return id;
    }

    /// <summary>The same files queued again for the same game while the first job is still open: that one.</summary>
    public long? FindOpenDuplicate(PrefillJob job)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long count = 0, bytes = 0;
        foreach (var item in job.Items)
        {
            var (_, uri) = NormalizePath(item.Path);
            if (!seen.Add(uri)) continue;
            count++;
            bytes += Math.Max(0, item.Size);
        }
        using var c = db.Open();
        return c.ExecuteScalar<long?>(
            """
            SELECT id FROM prefill_jobs j
            WHERE state IN ('waiting', 'running', 'paused') AND service = @Service AND ident = @Ident AND game_id = @GameId AND title = @Title
              AND (SELECT COUNT(*) FROM prefill_items i WHERE i.job_id = j.id) = @count
              AND (SELECT COALESCE(SUM(size), 0) FROM prefill_items i WHERE i.job_id = j.id) = @bytes
            LIMIT 1
            """,
            new { job.Service, job.Ident, job.GameId, job.Title, count, bytes });
    }

    public JobRow? Get(long id)
    {
        using var c = db.Open();
        return c.QuerySingleOrDefault<JobRow>($"SELECT {JobColumns} FROM prefill_jobs WHERE id = @id", new { id });
    }

    /// <summary>Open jobs in the order they run: higher priority first, then first come, first served.</summary>
    public List<JobRow> Open()
    {
        using var c = db.Open();
        return c.Query<JobRow>(
            $"SELECT {JobColumns} FROM prefill_jobs WHERE state IN ('waiting', 'running', 'paused') ORDER BY priority DESC, id").AsList();
    }

    public List<JobRow> Finished(int limit)
    {
        using var c = db.Open();
        return c.Query<JobRow>(
            $"SELECT {JobColumns} FROM prefill_jobs WHERE state IN ('done', 'failed', 'cancelled') ORDER BY finished_at DESC, id DESC LIMIT @limit",
            new { limit }).AsList();
    }

    /// <summary>The next files of a job that still have to be done, after <paramref name="afterId"/>.</summary>
    public List<ItemRow> NextItems(long jobId, long afterId, int limit)
    {
        using var c = db.Open();
        return c.Query<ItemRow>(
            "SELECT id, job_id, host, path, uri, size, cached, attempts, slices FROM prefill_items WHERE job_id = @jobId AND state = 0 AND id > @afterId ORDER BY id LIMIT @limit",
            new { jobId, afterId, limit }).AsList();
    }

    public long Pending(long jobId)
    {
        using var c = db.Open();
        return c.ExecuteScalar<long>("SELECT COUNT(*) FROM prefill_items WHERE job_id = @jobId AND state = 0", new { jobId });
    }

    /// <summary>
    /// A file is done (or gave up). <paramref name="size"/> is its real size, <paramref name="fetched"/> what
    /// came from the internet for it. The job's counters move along in the same transaction.
    /// </summary>
    public void FinishItem(ItemRow item, bool ok, long size, long fetched, int? status)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var changed = c.Execute(
            "UPDATE prefill_items SET state = @state, size = @size, status = @status WHERE id = @Id AND state = 0",
            new { item.Id, state = ok ? ItemDone : ItemFailed, size = ok ? size : item.Size, status }, tx);
        if (changed > 0)
            c.Execute(
                """
                UPDATE prefill_jobs SET
                    items_done = items_done + @done, items_failed = items_failed + @failed,
                    bytes_total = bytes_total + @grow, bytes_done = bytes_done + @size,
                    bytes_needed = MAX(bytes_needed - @needed, 0), bytes_fetched = bytes_fetched + @fetched
                WHERE id = @JobId
                """,
                new
                {
                    item.JobId,
                    done = ok ? 1 : 0,
                    failed = ok ? 0 : 1,
                    grow = ok ? size - item.Size : 0,
                    size = ok ? size : 0,
                    needed = Math.Max(item.Size - item.Cached, 0),
                    fetched,
                }, tx);
        tx.Commit();
    }

    /// <summary>A file whose size was unknown (0): now known from the server, so totals and the finish time are right early.</summary>
    public void LearnSize(ItemRow item, long size, long cached)
    {
        if (item.Size == size) return;
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        if (c.Execute("UPDATE prefill_items SET size = @size, cached = @cached WHERE id = @Id AND state = 0", new { item.Id, size, cached }, tx) == 0)
            return;
        c.Execute(
            "UPDATE prefill_jobs SET bytes_total = MAX(bytes_total + @grow, 0), bytes_needed = MAX(bytes_needed + @needed, 0) WHERE id = @JobId",
            new { item.JobId, grow = size - item.Size, needed = Math.Max(size - cached, 0) - Math.Max(item.Size - item.Cached, 0) }, tx);
        tx.Commit();
        item.Size = size;
        item.Cached = cached;
    }

    public int? Attempted(long itemId)
    {
        using var c = db.Open();
        return c.ExecuteScalar<int?>("UPDATE prefill_items SET attempts = attempts + 1 WHERE id = @itemId RETURNING attempts", new { itemId });
    }

    public void Started(long id)
    {
        using var c = db.Open();
        if (c.Execute("UPDATE prefill_jobs SET state = 'running', started_at = COALESCE(started_at, @now) WHERE id = @id AND state = 'waiting'",
                new { id, now = Now }) > 0)
            changes.Jobs();
    }

    /// <summary>
    /// Done: every file was handled. Failed if none of the files could be loaded. The file list goes, the
    /// counters stay. Returns the new state, or null if the job was no longer running.
    /// </summary>
    public string? Complete(long id)
    {
        string? state;
        using (var c = db.Open())
        using (var tx = c.BeginTransaction())
        {
            state = c.ExecuteScalar<string?>(
                """
                UPDATE prefill_jobs SET finished_at = @now,
                    state = CASE WHEN items_failed > 0 AND items_done = 0 THEN 'failed' ELSE 'done' END,
                    bytes_needed = 0
                WHERE id = @id AND state IN ('waiting', 'running') RETURNING state
                """,
                new { id, now = Now }, tx);
            tx.Commit();
        }
        if (state is not null)
        {
            DeleteItemsBatched(id);
            changes.Jobs();
        }
        return state;
    }

    /// <summary>After a restart nothing is running yet: such jobs wait again and continue where they were.</summary>
    public void ResetRunning()
    {
        List<long> stale;
        using (var c = db.Open())
        {
            c.Execute("UPDATE prefill_jobs SET state = 'waiting' WHERE state = 'running'");
            stale = c.Query<long>("SELECT id FROM prefill_jobs WHERE state IN ('inserting', 'superseded')").AsList();
        }
        foreach (var id in stale)
        {
            DeleteItemsBatched(id);
            using var c = db.Open();
            c.Execute("DELETE FROM prefill_jobs WHERE id = @id AND state IN ('inserting', 'superseded')", new { id });
        }
    }

    public bool Pause(long id) => Exec("UPDATE prefill_jobs SET state = 'paused' WHERE id = @id AND state IN ('waiting', 'running')", id);

    public bool Resume(long id) => Exec("UPDATE prefill_jobs SET state = 'waiting' WHERE id = @id AND state = 'paused'", id);

    /// <summary>To the top of the queue: above the highest priority of all open jobs. It stays there (placed by hand).</summary>
    public bool Top(long id)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var moved = c.Execute(
            """
            UPDATE prefill_jobs SET priority = (SELECT MAX(priority) FROM prefill_jobs WHERE state IN ('waiting', 'running', 'paused') AND id <> @id) + 1, placed = 1
            WHERE id = @id AND state IN ('waiting', 'running', 'paused')
              AND priority <= (SELECT MAX(priority) FROM prefill_jobs WHERE state IN ('waiting', 'running', 'paused') AND id <> @id)
            """, new { id }, tx);
        if (moved > 0)
            c.Execute("UPDATE prefill_jobs SET state = 'waiting' WHERE state = 'running' AND id <> @id", new { id }, tx);
        tx.Commit();
        if (moved > 0) changes.Jobs();
        return moved > 0;
    }

    /// <summary>Downloads moved by hand may be sorted again. Returns how many there were.</summary>
    public int Unplace()
    {
        using var c = db.Open();
        var n = c.Execute("UPDATE prefill_jobs SET placed = 0 WHERE placed = 1 AND state IN ('waiting', 'running', 'paused')");
        if (n > 0) changes.Jobs();
        return n;
    }

    /// <summary>
    /// Puts the open jobs in this order (ids not listed keep their place after the listed ones). Priorities
    /// stay close to what they were, just strictly falling from top to bottom, so jobs queued later still
    /// land where their reason puts them. A job that was running and is no longer first waits again.
    /// <paramref name="moved"/>: the job someone dragged; it keeps its place from now on.
    /// </summary>
    public void Reorder(IReadOnlyList<long> ids, long? moved = null)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var open = c.Query<(long Id, int Priority, string State)>(
            "SELECT id, priority, state FROM prefill_jobs WHERE state IN ('waiting', 'running', 'paused') ORDER BY priority DESC, id", transaction: tx).AsList();
        var known = open.Select(j => j.Id).ToHashSet();
        var order = ids.Distinct().Where(known.Contains).ToList();
        order.AddRange(open.Select(j => j.Id).Where(id => !order.Contains(id)));
        var values = open.Select(j => j.Priority).OrderDescending().ToList();
        var priority = new int[order.Count];
        for (var i = order.Count - 1; i >= 0; i--)
            priority[i] = i == order.Count - 1 ? values[i] : Math.Max(values[i], priority[i + 1] + 1);
        for (var i = 0; i < order.Count; i++)
            c.Execute("UPDATE prefill_jobs SET priority = @p WHERE id = @id", new { p = priority[i], id = order[i] }, tx);
        var first = order.FirstOrDefault(id => open.First(j => j.Id == id).State != JobStates.Paused);
        c.Execute("UPDATE prefill_jobs SET state = 'waiting' WHERE state = 'running' AND id <> @first", new { first }, tx);
        if (moved is { } m && known.Contains(m)) c.Execute("UPDATE prefill_jobs SET placed = 1 WHERE id = @m", new { m }, tx);
        tx.Commit();
        changes.Jobs();
    }

    /// <summary>Stops a job for good. Its file list goes (it can be large); what was loaded stays in the cache.</summary>
    public bool Cancel(long id)
    {
        int n;
        using (var c = db.Open())
        using (var tx = c.BeginTransaction())
        {
            n = c.Execute("UPDATE prefill_jobs SET state = 'cancelled', finished_at = @now WHERE id = @id AND state IN ('waiting', 'running', 'paused')",
                new { id, now = Now }, tx);
            tx.Commit();
        }
        if (n > 0)
        {
            DeleteItemsBatched(id);
            changes.Jobs();
        }
        return n > 0;
    }

    /// <summary>
    /// Stops every open job of a game (<paramref name="gameId"/> null: of the platform, <paramref name="service"/>
    /// null: all of them). Returns the ids stopped.
    /// </summary>
    public IReadOnlyList<long> CancelOpen(string? service, string? gameId)
    {
        List<long> ids;
        using (var c = db.Open())
        using (var tx = c.BeginTransaction())
        {
            ids = c.Query<long>(
                """
                SELECT id FROM prefill_jobs WHERE state IN ('waiting', 'running', 'paused')
                  AND (@service IS NULL OR service = @service) AND (@gameId IS NULL OR game_id = @gameId)
                """,
                new { service, gameId }, tx).AsList();
            foreach (var id in ids)
                c.Execute("UPDATE prefill_jobs SET state = 'cancelled', finished_at = @now WHERE id = @id", new { id, now = Now }, tx);
            tx.Commit();
        }
        foreach (var id in ids) DeleteItemsBatched(id);
        if (ids.Count > 0) changes.Jobs();
        return ids;
    }

    /// <summary>
    /// The other open jobs of <paramref name="newId"/>'s game go into it: a new plan for the game (an update
    /// that changed again, other languages) is the same download going on, not a cancelled one. What they
    /// loaded counts for the new job, which keeps their start, a pause and a place set by hand; they leave
    /// the list. Returns their ids.
    /// </summary>
    public IReadOnlyList<long> Supersede(long newId)
    {
        List<JobRow> olds;
        using (var c = db.Open())
        using (var tx = c.BeginTransaction())
        {
            olds = c.Query<JobRow>(
                $"""
                SELECT {JobColumns} FROM prefill_jobs o
                WHERE o.state IN ('waiting', 'running', 'paused') AND o.id <> @newId
                  AND EXISTS (SELECT 1 FROM prefill_jobs n WHERE n.id = @newId AND n.service = o.service AND n.game_id = o.game_id AND n.game_id <> '')
                """,
                new { newId }, tx).AsList();
            foreach (var o in olds)
            {
                c.Execute(
                    """
                    UPDATE prefill_jobs SET
                        items_total = items_total + @ItemsDone + @ItemsFailed, items_done = items_done + @ItemsDone,
                        items_failed = items_failed + @ItemsFailed, bytes_total = bytes_total + @BytesDone,
                        bytes_done = bytes_done + @BytesDone, bytes_fetched = bytes_fetched + @BytesFetched,
                        created_at = MIN(created_at, @CreatedAt), started_at = COALESCE(MIN(started_at, @StartedAt), started_at, @StartedAt),
                        state = CASE WHEN @State = 'paused' THEN 'paused' ELSE state END,
                        priority = CASE WHEN @Placed = 1 THEN @Priority ELSE priority END,
                        placed = MAX(placed, @Placed)
                    WHERE id = @newId
                    """,
                    new { o.ItemsDone, o.ItemsFailed, o.BytesDone, o.BytesFetched, o.CreatedAt, o.StartedAt, o.State, o.Priority, Placed = o.Placed ? 1 : 0, newId }, tx);
                c.Execute("UPDATE prefill_jobs SET state = 'superseded' WHERE id = @Id", new { o.Id }, tx);
            }
            tx.Commit();
        }
        foreach (var o in olds)
        {
            DeleteItemsBatched(o.Id);
            using var c = db.Open();
            c.Execute("DELETE FROM prefill_jobs WHERE id = @Id AND state = 'superseded'", new { o.Id });
        }
        if (olds.Count > 0) changes.Jobs();
        return olds.Select(o => o.Id).ToList();
    }

    /// <summary>Deletes a job's item rows in short batched transactions so live cache writes never hit SQLITE_BUSY.</summary>
    private void DeleteItemsBatched(long jobId)
    {
        while (true)
        {
            using var c = db.Open();
            var deleted = c.Execute(
                "DELETE FROM prefill_items WHERE id IN (SELECT id FROM prefill_items WHERE job_id = @jobId LIMIT @limit)",
                new { jobId, limit = BatchSize });
            if (deleted < BatchSize) break;
        }
    }

    /// <summary>Removes a finished job from the list.</summary>
    public bool Remove(long id) => Exec("DELETE FROM prefill_jobs WHERE id = @id AND state IN ('done', 'failed', 'cancelled')", id);

    public int ClearFinished()
    {
        using var c = db.Open();
        var n = c.Execute("DELETE FROM prefill_jobs WHERE state IN ('done', 'failed', 'cancelled')");
        if (n > 0) changes.Jobs();
        return n;
    }

    /// <summary>Finished jobs older than <paramref name="before"/> (unix seconds) leave the list on their own.</summary>
    public int PruneFinished(long before)
    {
        using var c = db.Open();
        var n = c.Execute("DELETE FROM prefill_jobs WHERE state IN ('done', 'failed', 'cancelled') AND finished_at < @before", new { before });
        if (n > 0) changes.Jobs();
        return n;
    }

    /// <summary>Which slices of a cached object are there. Read only: it doesn't count as a use of the object.</summary>
    public Dictionary<long, long> CachedSlices(long objectId)
    {
        using var c = db.Open();
        return c.Query<(long Idx, long Size)>("SELECT idx, size FROM cache_slices WHERE object_id = @objectId", new { objectId })
            .ToDictionary(s => s.Idx, s => s.Size);
    }

    private bool Exec(string sql, long id)
    {
        using var c = db.Open();
        if (c.Execute(sql, new { id }) == 0) return false;
        changes.Jobs();
        return true;
    }
}

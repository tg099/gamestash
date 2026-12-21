using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Gamestash.Data;

/// <summary>Recover complete cache_objects leaves detached from the table tree. A page is eligible
/// only when SQLite reports it unreachable and the remaining slices and indexes identify its rows.</summary>
internal static class CachePageRepair
{
    // Do not scan free pages. Those may be stale data from arbitrary, intentionally deleted rows.
    private const int MaxPages = 64;
    private const string Columns = "id,ident,uri,service,host,total,content_type,content_encoding,last_modified,etag,stored_bytes,slice_count,created_at,last_access,grp";

    internal static long[] Find(SqliteConnection db)
    {
        try
        {
            var pages = Unused(db.Query<string>("PRAGMA main.quick_check"), allowOtherErrors: true);
            return pages.Length > 0 && db.ExecuteScalar<bool>("""
                SELECT EXISTS (SELECT 1 FROM cache_slices s
                    WHERE NOT EXISTS (SELECT 1 FROM cache_objects o WHERE o.id=s.object_id))
                """) ? pages : [];
        }
        catch (SqliteException e) when (Db.IsCorruption(e))
        {
            // Let the regular index repair try. Its final full check is mandatory.
            return [];
        }
    }

    private static long[] Unused(IEnumerable<string> messages, bool allowOtherErrors)
    {
        var pages = new SortedSet<long>();
        foreach (var line in messages.SelectMany(m => m.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (line == "*** in database main ***") continue;
            const string prefix = "Page ", suffix = ": never used";
            if (line.StartsWith(prefix, StringComparison.Ordinal) && line.EndsWith(suffix, StringComparison.Ordinal)
                && long.TryParse(line.AsSpan(prefix.Length, line.Length - prefix.Length - suffix.Length),
                    NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 1)
            {
                if (!pages.Add(n) || pages.Count > MaxPages)
                    throw new InvalidDataException("Too many or repeated unreachable pages. Cannot safely recover cache entries.");
            }
            else if (!allowOtherErrors)
                throw new InvalidDataException("Damage outside the detached cache pages remains after rebuilding indexes.");
        }
        return pages.ToArray();
    }

    internal static void RequireOnlyDetachedPages(IEnumerable<string> messages, long[] expected)
    {
        if (!expected.SequenceEqual(Unused(messages, allowOtherErrors: false)))
            throw new InvalidDataException("The unreachable pages changed during trial repair.");
    }

    internal static int Stage(SqliteConnection copy, string snapshot, string scratch, long[] pages)
    {
        CacheKeyRepair.RequireSchema(copy);
        var size = copy.ExecuteScalar<int>("PRAGMA page_size");
        if (copy.ExecuteScalar<string>("PRAGMA encoding") != "UTF-8"
            || copy.ExecuteScalar<string>("SELECT group_concat(name, ',' ORDER BY cid) FROM pragma_table_xinfo('cache_objects')") != Columns
            || copy.ExecuteScalar<bool>("SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE type='trigger')"))
            throw new InvalidDataException("Unrecognised cache layout. Cannot recover detached pages.");

        copy.Execute("""
            CREATE TEMP TABLE recovered AS SELECT * FROM cache_objects NOT INDEXED LIMIT 0;
            CREATE UNIQUE INDEX temp.recovered_ids ON recovered(id);
            CREATE UNIQUE INDEX temp.recovered_keys ON recovered(ident,uri);
            """);
        DatabaseRepair.CreatePrivateFile(scratch);
        try
        {
            CreateProbe(scratch, size);
            using var input = File.OpenRead(snapshot);
            var buffer = new byte[size];
            foreach (var page in pages)
            {
                if (page > input.Length / size) throw new InvalidDataException("Unreachable page outside snapshot.");
                input.Position = (page - 1) * size;
                input.ReadExactly(buffer);
                ReadLeaf(copy, scratch, buffer);
            }
        }
        finally
        {
            DatabaseRepair.DeleteScratchDatabase(scratch);
        }

        CheckMappings(copy);
        return copy.ExecuteScalar<int>("SELECT count(*) FROM recovered");
    }

    // Let SQLite validate and decode a leaf in a two-page file with exactly one table.
    // Overflow chains and cells referencing other pages cannot pass this integrity check.
    private static void CreateProbe(string scratch, int size)
    {
        using var probe = DatabaseRepair.Open(scratch, SqliteOpenMode.ReadWrite);
        probe.Execute($"PRAGMA page_size = {size}");
        probe.Execute("""
            CREATE TABLE leaf (
                id INTEGER PRIMARY KEY, ident TEXT NOT NULL, uri TEXT NOT NULL, service TEXT NOT NULL, host TEXT NOT NULL,
                total INTEGER NOT NULL, content_type TEXT, content_encoding TEXT, last_modified TEXT, etag TEXT,
                stored_bytes INTEGER NOT NULL, slice_count INTEGER NOT NULL, created_at INTEGER NOT NULL,
                last_access INTEGER NOT NULL, grp TEXT NOT NULL
            ) STRICT
            """);
        if (probe.ExecuteScalar<long>("SELECT rootpage FROM sqlite_schema WHERE name='leaf'") != 2
            || probe.ExecuteScalar<int>("PRAGMA page_count") != 2 || probe.ExecuteScalar<int>("PRAGMA page_size") != size)
            throw new InvalidDataException("Unexpected scratch database layout.");
    }

    private static void ReadLeaf(SqliteConnection copy, string scratch, byte[] buffer)
    {
        if (buffer[0] != 0x0d) throw new InvalidDataException("Unreachable page is not a table leaf.");
        using (var file = File.OpenWrite(scratch))
        {
            file.Position = buffer.Length;
            file.Write(buffer);
        }
        copy.Execute("ATTACH DATABASE @scratch AS probe", new { scratch });
        try
        {
            if (copy.Query<string>("PRAGMA probe.integrity_check").AsList() is not ["ok"]
                || copy.Execute("INSERT INTO temp.recovered SELECT * FROM probe.leaf") <= 0)
                throw new InvalidDataException("Invalid or empty detached cache leaf.");
        }
        finally
        {
            copy.Execute("DETACH DATABASE probe");
        }
    }

    private static void CheckMappings(SqliteConnection copy)
    {
        // The rowid ties the physical slice names to a URL. Require independent confirmation
        // before REINDEX discards that evidence. The broken URL index can be incomplete.
        if (copy.ExecuteScalar<bool>("""
            SELECT EXISTS (
                SELECT 1 FROM recovered r
                WHERE r.id<=0 OR r.id>coalesce((SELECT seq FROM sqlite_sequence WHERE name='cache_objects'),0)
                    OR EXISTS (SELECT 1 FROM cache_objects o WHERE o.id=r.id)
                    OR r.ident='' OR substr(r.uri,1,1)<>'/' OR r.host='' OR r.service IN ('','.','..')
                    OR instr(r.service,char(0)) OR r.service GLOB '*[^a-zA-Z0-9._-]*'
                    OR r.created_at<=0 OR r.last_access<r.created_at
                    OR r.stored_bytes<=0 OR r.total<r.stored_bytes OR r.slice_count<=0
                    OR NOT EXISTS (SELECT 1 FROM cache_objects o INDEXED BY cache_objects_service
                        WHERE o.service=r.service AND o.id=r.id)
                    OR NOT EXISTS (SELECT 1 FROM cache_objects o INDEXED BY cache_objects_group
                        WHERE o.service=r.service AND o.grp=r.grp AND o.id=r.id)
                    OR NOT EXISTS (SELECT 1 FROM cache_objects o INDEXED BY cache_objects_lru
                        WHERE o.last_access=r.last_access AND o.id=r.id)
                    OR NOT EXISTS (SELECT 1 FROM cache_slices s WHERE s.object_id=r.id GROUP BY s.object_id
                        HAVING count(*)=r.slice_count AND sum(s.size)=r.stored_bytes
                            AND min(s.idx)>=0 AND max(s.idx)<=(r.total-1)/@size
                            AND count(s.file)=0 AND min(s.data_offset)=0 AND max(s.data_offset)=0
                            AND sum(s.size<>min(@size,r.total-s.idx*@size))=0)
            ) OR EXISTS (
                SELECT 1 FROM cache_objects o INDEXED BY sqlite_autoindex_cache_objects_1 CROSS JOIN recovered r
                WHERE o.id=r.id AND (o.ident<>r.ident OR o.uri<>r.uri)
            ) OR EXISTS (
                SELECT 1 FROM cache_objects o NOT INDEXED CROSS JOIN recovered r
                WHERE o.ident=r.ident AND o.uri=r.uri
            )
            """, new { size = Proxy.CacheStore.SliceSize }))
            throw new InvalidDataException("Detached cache rows do not match surviving indexes and slice metadata.");
    }
}

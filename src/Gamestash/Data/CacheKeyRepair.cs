using Dapper;
using Microsoft.Data.Sqlite;

namespace Gamestash.Data;

/// <summary>Isolate conflicting cache identities. The pre-repair snapshot keeps the original
/// mappings. Files stay on disk, but a request for an ambiguous key must fetch fresh content.</summary>
internal static class CacheKeyRepair
{
    // Never use the UNIQUE index to prove uniqueness: it may be missing one of the rows.
    public static bool HasDuplicates(SqliteConnection db) =>
        db.ExecuteScalar<bool>("""
            SELECT EXISTS (
                SELECT 1 FROM cache_objects NOT INDEXED
                GROUP BY ident, uri HAVING COUNT(*) > 1
            )
            """);

    internal sealed record Result(long Objects, long Slices);

    internal static void RequireSchema(SqliteConnection db, SqliteTransaction? tx = null)
    {
        // Only handle the known cache schema. A trigger, cascade or missing uniqueness constraint
        // could change unrelated data during the table reload.
        if (db.ExecuteScalar<bool>("PRAGMA foreign_keys", transaction: tx)
            || !db.ExecuteScalar<bool>("""
                SELECT EXISTS (
                    SELECT 1 FROM pragma_index_list('cache_objects') i
                    WHERE i.origin = 'u' AND (SELECT group_concat(name, ',' ORDER BY seqno)
                        FROM pragma_index_info(i.name)) = 'ident,uri'
                ) AND EXISTS (
                    SELECT 1 FROM sqlite_schema WHERE name = 'cache_objects' AND type = 'table'
                        AND instr(upper(sql), 'AUTOINCREMENT') > 0
                ) AND EXISTS (
                    SELECT 1 FROM pragma_foreign_key_list('cache_slices')
                    WHERE "from" = 'object_id' AND "table" = 'cache_objects' AND "to" = 'id'
                ) AND NOT EXISTS (
                    SELECT 1 FROM sqlite_schema WHERE type = 'trigger' AND tbl_name IN ('cache_objects','cache_slices','settings')
                )
                """, transaction: tx))
            throw new InvalidDataException("Cannot safely rebuild cache keys with this schema.");
    }

    public static Result Rebuild(SqliteConnection db, SqliteTransaction tx)
    {
        RequireSchema(db, tx);

        // Neither the newest nor the largest duplicate is necessarily the right response. Never
        // combine slices across IDs, even when both objects have the same size or ETag.
        db.Execute("""
            CREATE TEMP TABLE conflicting_ids (id INTEGER PRIMARY KEY);
            INSERT INTO conflicting_ids
            SELECT id FROM (
                SELECT id, COUNT(*) OVER (PARTITION BY ident, uri) AS copies
                FROM cache_objects NOT INDEXED
            ) WHERE copies > 1;
            """, transaction: tx);
        var conflicts = db.ExecuteScalar<long>("SELECT COUNT(*) FROM conflicting_ids", transaction: tx);
        if (conflicts < 2)
            throw new InvalidDataException("Could not confirm duplicate cache keys.");

        var (objects, maxId) = db.QuerySingle<(long, long)>(
            "SELECT COUNT(*), MAX(id) FROM cache_objects NOT INDEXED", transaction: tx);
        var slices = db.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_slices", transaction: tx);

        // A per-row DELETE would consult the broken UNIQUE index and can itself throw SQLITE_CORRUPT.
        // Reload the same table in this transaction, preserving schema, all unaffected IDs, imported
        // file offsets and the AUTOINCREMENT high-water mark. No cascades during the reload.
        db.Execute("""
            CREATE TEMP TABLE retained_objects AS
                SELECT * FROM cache_objects NOT INDEXED WHERE id NOT IN (SELECT id FROM conflicting_ids);
            DELETE FROM cache_slices WHERE object_id IN (SELECT id FROM conflicting_ids);
            """, transaction: tx);
        var removedSlices = db.ExecuteScalar<long>("SELECT changes()", transaction: tx);
        db.Execute("""
            DELETE FROM cache_objects;
            INSERT INTO cache_objects SELECT * FROM retained_objects;
            UPDATE sqlite_sequence SET seq = MAX(seq, @maxId) WHERE name = 'cache_objects';
            """, new { maxId }, tx);

        if (db.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_objects NOT INDEXED", transaction: tx) != objects - conflicts
            || db.ExecuteScalar<long>("SELECT COUNT(*) FROM cache_slices", transaction: tx) != slices - removedSlices
            || db.ExecuteScalar<long>("SELECT seq FROM sqlite_sequence WHERE name='cache_objects'", transaction: tx) < maxId)
            throw new InvalidDataException("Cache row counts or object ID sequence changed unexpectedly.");
        return new(conflicts, removedSlices);
    }
}

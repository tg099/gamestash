namespace Gamestash.Data;

/// <summary>One schema change. The id is recorded once applied; never edit a released one, add a new one.</summary>
public sealed record Migration(string Id, string Sql);

/// <summary>
/// Schema changes, applied in this order, each once. Every feature keeps its own list (ids prefixed with the
/// feature name), so features developed side by side never collide.
/// </summary>
internal static class Migrations
{
    public static IEnumerable<Migration> All =>
        Core
            .Concat(Gamestash.Import.ImportFeature.Migrations)
            .Concat(Gamestash.Steam.SteamFeature.Migrations)
            .Concat(Gamestash.Prefill.PrefillFeature.Migrations)
            .Concat(Gamestash.Manage.ManageFeature.Migrations)
            .Concat(Gamestash.Extras.ExtrasFeature.Migrations)
            .Concat(Gamestash.Platforms.PlatformFeature.Migrations)
            .Concat(Gamestash.Epic.EpicFeature.Migrations)
            .Concat(Gamestash.Ubisoft.UbisoftFeature.Migrations);

    public static readonly Migration[] Core =
    [
        new("core-001", """
        CREATE TABLE users (
            id                   INTEGER PRIMARY KEY,
            username             TEXT    NOT NULL UNIQUE COLLATE NOCASE,
            display_name         TEXT    NOT NULL,
            password_hash        TEXT    NOT NULL,
            is_admin             INTEGER NOT NULL DEFAULT 0,
            must_change_password INTEGER NOT NULL DEFAULT 0,
            theme                TEXT    NOT NULL DEFAULT 'system',
            lang                 TEXT    NOT NULL DEFAULT 'system',
            created_at           INTEGER NOT NULL,
            last_seen_at         INTEGER
        );
        CREATE TABLE sessions (
            token_hash   TEXT    PRIMARY KEY,
            user_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            created_at   INTEGER NOT NULL,
            last_seen_at INTEGER NOT NULL,
            expires_at   INTEGER NOT NULL
        );
        CREATE INDEX sessions_user ON sessions(user_id);
        CREATE TABLE settings (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        """),
        // the cache index: one object per URL, stored in slices of 1 MiB like LanCache does
        new("core-002", """
        CREATE TABLE cache_objects (
            id               INTEGER PRIMARY KEY,
            ident            TEXT    NOT NULL,
            uri              TEXT    NOT NULL,
            service          TEXT    NOT NULL,
            host             TEXT    NOT NULL,
            total            INTEGER,
            content_type     TEXT,
            content_encoding TEXT,
            last_modified    TEXT,
            stored_bytes     INTEGER NOT NULL DEFAULT 0,
            slice_count      INTEGER NOT NULL DEFAULT 0,
            created_at       INTEGER NOT NULL,
            last_access      INTEGER NOT NULL,
            UNIQUE (ident, uri)
        );
        CREATE INDEX cache_objects_lru ON cache_objects(last_access);
        CREATE INDEX cache_objects_service ON cache_objects(service);
        CREATE TABLE cache_slices (
            object_id   INTEGER NOT NULL REFERENCES cache_objects(id) ON DELETE CASCADE,
            idx         INTEGER NOT NULL,
            size        INTEGER NOT NULL,
            file        TEXT,
            data_offset INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (object_id, idx)
        ) WITHOUT ROWID;
        CREATE TABLE traffic_daily (
            day        TEXT    NOT NULL,
            service    TEXT    NOT NULL,
            hit_bytes  INTEGER NOT NULL DEFAULT 0,
            miss_bytes INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (day, service)
        ) WITHOUT ROWID;
        CREATE TABLE unknown_hosts (
            host       TEXT    PRIMARY KEY,
            bytes      INTEGER NOT NULL DEFAULT 0,
            requests   INTEGER NOT NULL DEFAULT 0,
            first_seen INTEGER NOT NULL,
            last_seen  INTEGER NOT NULL,
            cache      INTEGER NOT NULL DEFAULT 0
        );
        """),
        // the group an object belongs to: the depot for Steam, else the host. What games are made of.
        new("core-003", """
        ALTER TABLE cache_objects ADD COLUMN grp TEXT NOT NULL DEFAULT '';
        UPDATE cache_objects SET grp = CASE
            WHEN service = 'steam' AND uri LIKE '/depot/%/%' THEN substr(uri, 8, instr(substr(uri, 8), '/') - 1)
            ELSE host END;
        CREATE INDEX cache_objects_group ON cache_objects(service, grp);
        """),
        // Epic and Battle.net: grouped by build folder and product instead of host (see CacheGroups.Of)
        new("core-004", """
        UPDATE cache_objects SET grp = CASE
            WHEN instr(uri, '/Chunks') > 1 THEN substr(uri, 1, instr(uri, '/Chunks') - 1)
            WHEN lower(uri) LIKE '%.manifest' AND length(rtrim(uri, replace(uri, '/', ''))) > 1
                THEN substr(rtrim(uri, replace(uri, '/', '')), 1, length(rtrim(uri, replace(uri, '/', ''))) - 1)
            ELSE host END
        WHERE service = 'epicgames';
        UPDATE cache_objects SET grp = substr(uri, 1, 5 + instr(substr(uri, 6), '/') - 1)
        WHERE service = 'blizzard' AND uri LIKE '/tpr/%/%' AND instr(substr(uri, 6), '/') > 1;
        """),
        // appearance: own accent colour (#rrggbb, empty = the default violet) and a theme
        new("core-005", """
        ALTER TABLE users ADD COLUMN accent TEXT NOT NULL DEFAULT '';
        ALTER TABLE users ADD COLUMN look   TEXT NOT NULL DEFAULT 'standard';
        """),
        // cache_objects: prevent deleted id reuse (AUTOINCREMENT) and store ETag for change detection & If-Range
        new("core-006", """
        CREATE TABLE cache_objects_new (
            id               INTEGER PRIMARY KEY AUTOINCREMENT,
            ident            TEXT    NOT NULL,
            uri              TEXT    NOT NULL,
            service          TEXT    NOT NULL,
            host             TEXT    NOT NULL,
            total            INTEGER,
            content_type     TEXT,
            content_encoding TEXT,
            last_modified    TEXT,
            etag             TEXT,
            stored_bytes     INTEGER NOT NULL DEFAULT 0,
            slice_count      INTEGER NOT NULL DEFAULT 0,
            created_at       INTEGER NOT NULL,
            last_access      INTEGER NOT NULL,
            grp              TEXT    NOT NULL DEFAULT '',
            UNIQUE (ident, uri)
        );
        INSERT INTO cache_objects_new (id, ident, uri, service, host, total, content_type, content_encoding, last_modified, etag, stored_bytes, slice_count, created_at, last_access, grp)
        SELECT id, ident, uri, service, host, total, content_type, content_encoding, last_modified, NULL, stored_bytes, slice_count, created_at, last_access, grp FROM cache_objects;
        DROP TABLE cache_objects;
        ALTER TABLE cache_objects_new RENAME TO cache_objects;
        CREATE INDEX cache_objects_lru ON cache_objects(last_access);
        CREATE INDEX cache_objects_service ON cache_objects(service);
        CREATE INDEX cache_objects_group ON cache_objects(service, grp);
        """),
    ];
}

using System.Text.Json;
using Dapper;
using Gamestash.Data;
using Gamestash.Prefill;

namespace Gamestash.Steam;

public sealed class SteamAccount
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public long SteamId { get; set; }
    public string AccountName { get; set; } = "";
    public string? PersonaName { get; set; }
    public string Token { get; set; } = "";
    public bool TokenInvalid { get; set; }
    public long CreatedAt { get; set; }
    public long? SyncedAt { get; set; }
    public bool IgnoreGameMode { get; set; }

    /// <summary>The 32-bit account id Steam uses in licenses (OwnerAccountID) and family sharing.</summary>
    public uint AccountId => (uint)(SteamId & 0xffffffff);
}

/// <summary>What Gamestash does with one game: follow it, its overrides, what was loaded.</summary>
public sealed class GameRow
{
    public long AppId { get; set; }
    public bool Follow { get; set; }
    public string? Settings { get; set; }
    /// <summary>"" | "new" (bought, not yet decided) | "suggested" (seen in the cache) | "dismissed"</summary>
    public string Mark { get; set; } = "";
    public long? MarkedAt { get; set; }
    /// <summary>JSON depot → manifest last handed to the engine (or found complete)</summary>
    public string? Loaded { get; set; }
    /// <summary>JSON <see cref="PendingUpdate"/>: an update waiting for a click</summary>
    public string? Pending { get; set; }
    /// <summary>JSON <see cref="CacheState"/>: the last exact check against the manifests</summary>
    public string? Checked { get; set; }
    public long? LastJob { get; set; }
    public long? LastJobAt { get; set; }
}

public sealed record PendingUpdate(IReadOnlyDictionary<uint, ulong> Manifests, long Bytes, long DetectedAt, string Reason);

public sealed class RequestRow
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public long AppId { get; set; }
    public string Status { get; set; } = "pending";
    public long Bytes { get; set; }
    public long CreatedAt { get; set; }
    public long? DecidedAt { get; set; }
    public long? DecidedBy { get; set; }
}

/// <summary>The Steam tables. Small, plain queries; the in-memory view is <see cref="SteamLibrary"/>.</summary>
public sealed class SteamStore(Db db, Settings settings, TimeProvider time, Web.Changes changes, IPlayLog plays)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string GameModeIgnoredKey = "steam.game_mode_ignored";
    private readonly Lock _ignoredLock = new();
    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    // ------------------------------------------------------------------ settings
    public SteamDefaults Defaults() => settings.Get<SteamDefaults>("steam.defaults") ?? new SteamDefaults();
    public void SetDefaults(SteamDefaults d) => settings.Set("steam.defaults", d);
    public uint ChangeNumber() => settings.Get<uint?>("steam.change") ?? 0;
    public void SetChangeNumber(uint n) => settings.Set("steam.change", n);
    /// <summary>The cache index id up to which Steam traffic was looked at for suggestions.</summary>
    public long SeenObjectId() => settings.Get<long?>("steam.seen_object") ?? -1;
    public void SetSeenObjectId(long id) => settings.Set("steam.seen_object", id);

    /// <summary>Steam app ids whose presence should not activate game mode (single-player games, ASF, tools).</summary>
    public IReadOnlySet<uint> GameModeIgnored()
    {
        lock (_ignoredLock)
        {
            return (settings.Get<uint[]>(GameModeIgnoredKey) ?? []).Where(id => id != 0).ToHashSet();
        }
    }

    public bool IsGameModeIgnored(uint appId) => appId != 0 && GameModeIgnored().Contains(appId);

    public void SetGameModeIgnored(uint appId, bool ignored)
    {
        if (appId == 0) return;
        lock (_ignoredLock)
        {
            var set = (settings.Get<uint[]>(GameModeIgnoredKey) ?? []).Where(id => id != 0).ToHashSet();
            var changed = ignored ? set.Add(appId) : set.Remove(appId);
            if (!changed) return;
            settings.Set(GameModeIgnoredKey, set.Order().ToArray());
        }
        changes.Games();
    }

    // ------------------------------------------------------------------ accounts
    public IReadOnlyList<SteamAccount> Accounts()
    {
        using var c = db.Open();
        return c.Query<SteamAccount>("SELECT * FROM steam_accounts ORDER BY id").AsList();
    }

    public SteamAccount? Account(long id)
    {
        using var c = db.Open();
        return c.QuerySingleOrDefault<SteamAccount>("SELECT * FROM steam_accounts WHERE id = @id", new { id });
    }

    /// <summary>Links a Steam account, or renews the token of one already linked by the same person.</summary>
    public SteamAccount Link(long userId, ulong steamId, string accountName, string token)
    {
        using var c = db.Open();
        var sid = (long)steamId;
        var existing = c.QuerySingleOrDefault<SteamAccount>("SELECT * FROM steam_accounts WHERE steam_id = @sid", new { sid });
        if (existing is not null && existing.UserId != userId) throw Web.ApiException.Conflict("steam_account_taken");
        if (existing is null)
            c.Execute(
                "INSERT INTO steam_accounts (user_id, steam_id, account_name, token, created_at) VALUES (@userId, @sid, @accountName, @token, @now)",
                new { userId, sid, accountName, token, now = Now });
        else
            c.Execute("UPDATE steam_accounts SET account_name = @accountName, token = @token, token_invalid = 0 WHERE id = @Id", new { existing.Id, accountName, token });
        return c.QuerySingle<SteamAccount>("SELECT * FROM steam_accounts WHERE steam_id = @sid", new { sid });
    }

    public void SetToken(long id, string token)
    {
        using var c = db.Open();
        c.Execute("UPDATE steam_accounts SET token = @token, token_invalid = 0 WHERE id = @id", new { id, token });
    }

    public void SetTokenInvalid(long id)
    {
        using var c = db.Open();
        c.Execute("UPDATE steam_accounts SET token_invalid = 1 WHERE id = @id", new { id });
    }

    public void ClearTokenInvalid(long id)
    {
        using var c = db.Open();
        c.Execute("UPDATE steam_accounts SET token_invalid = 0 WHERE id = @id AND token_invalid != 0", new { id });
    }

    public void SetPersona(long id, string? name)
    {
        if (string.IsNullOrEmpty(name)) return;
        using var c = db.Open();
        c.Execute("UPDATE steam_accounts SET persona_name = @name WHERE id = @id", new { id, name });
    }

    public void SetSynced(long id)
    {
        using var c = db.Open();
        c.Execute("UPDATE steam_accounts SET synced_at = @now WHERE id = @id", new { id, now = Now });
    }

    public void SetIgnoreGameMode(long accountId, bool ignore)
    {
        using var c = db.Open();
        c.Execute("UPDATE steam_accounts SET ignore_game_mode = @ignore WHERE id = @accountId", new { accountId, ignore });
        changes.Games();
    }

    public void Unlink(long id)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM steam_accounts WHERE id = @id", new { id });
    }

    // ------------------------------------------------------------------ licenses, packages, apps
    /// <summary>Replaces an account's licenses; returns the packages that are new since last time.</summary>
    public IReadOnlyList<uint> ReplaceLicenses(long accountId, IReadOnlyList<LicenseInfo> licenses)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var before = c.Query<long>("SELECT package_id FROM steam_licenses WHERE account_id = @accountId", new { accountId }, tx).ToHashSet();
        c.Execute("DELETE FROM steam_licenses WHERE account_id = @accountId", new { accountId }, tx);
        foreach (var l in licenses)
            c.Execute(
                "INSERT OR REPLACE INTO steam_licenses (account_id, package_id, access_token, owner_account_id, created_at) VALUES (@accountId, @p, @t, @o, @at)",
                new { accountId, p = (long)l.PackageId, t = unchecked((long)l.AccessToken), o = (long)l.OwnerAccountId, at = l.Created.ToUnixTimeSeconds() }, tx);
        tx.Commit();
        return licenses.Select(l => l.PackageId).Where(p => !before.Contains(p)).ToList();
    }

    public IReadOnlyList<(long AccountId, uint PackageId, uint Owner)> Licenses()
    {
        using var c = db.Open();
        return c.Query<(long, long, long)>("SELECT account_id, package_id, owner_account_id FROM steam_licenses")
            .Select(r => (r.Item1, (uint)r.Item2, (uint)r.Item3)).ToList();
    }

    public IReadOnlyList<(long AccountId, LicenseInfo License)> LicenseDetails()
    {
        using var c = db.Open();
        return c.Query<(long AccountId, long PackageId, long AccessToken, long Owner, long CreatedAt)>(
                "SELECT account_id, package_id, access_token, owner_account_id, created_at FROM steam_licenses")
            .Select(r => (r.AccountId, new LicenseInfo(
                (uint)r.PackageId,
                unchecked((ulong)r.AccessToken),
                (uint)r.Owner,
                DateTimeOffset.FromUnixTimeSeconds(r.CreatedAt))))
            .ToList();
    }

    public Dictionary<uint, uint> PackageChangeNumbers()
    {
        using var c = db.Open();
        return c.Query<(long, long)>("SELECT package_id, change_number FROM steam_packages").ToDictionary(r => (uint)r.Item1, r => (uint)r.Item2);
    }

    public void SavePackages(IEnumerable<PackageInfo> packages)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        foreach (var p in packages)
            c.Execute(
                "INSERT OR REPLACE INTO steam_packages (package_id, change_number, app_ids, depot_ids, fetched_at) VALUES (@id, @cn, @apps, @depots, @now)",
                new { id = (long)p.PackageId, cn = (long)p.ChangeNumber, apps = JsonSerializer.Serialize(p.AppIds), depots = JsonSerializer.Serialize(p.DepotIds), now = Now }, tx);
        tx.Commit();
    }

    public IReadOnlyList<PackageInfo> Packages()
    {
        using var c = db.Open();
        return c.Query<(long Id, long Cn, string Apps, string Depots)>("SELECT package_id, change_number, app_ids, depot_ids FROM steam_packages")
            .Select(r => new PackageInfo((uint)r.Id, (uint)r.Cn, JsonSerializer.Deserialize<List<uint>>(r.Apps)!, JsonSerializer.Deserialize<List<uint>>(r.Depots)!))
            .ToList();
    }

    public void SaveApps(IEnumerable<AppInfo> apps)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        foreach (var a in apps)
            c.Execute(
                "INSERT OR REPLACE INTO steam_apps (app_id, change_number, name, type, info, fetched_at) VALUES (@id, @cn, @Name, @Type, @info, @now)",
                new { id = (long)a.AppId, cn = (long)a.ChangeNumber, a.Name, a.Type, info = JsonSerializer.Serialize(a, Json), now = Now }, tx);
        tx.Commit();
    }

    public Dictionary<uint, uint> AppChangeNumbers()
    {
        using var c = db.Open();
        return c.Query<(long, long)>("SELECT app_id, change_number FROM steam_apps").ToDictionary(r => (uint)r.Item1, r => (uint)r.Item2);
    }

    public IReadOnlyList<AppInfo> Apps()
    {
        using var c = db.Open();
        return c.Query<string>("SELECT info FROM steam_apps").Select(i => JsonSerializer.Deserialize<AppInfo>(i, Json)!).ToList();
    }

    // ------------------------------------------------------------------ played
    public void ReplacePlayed(long accountId, IReadOnlyList<PlayedGame> games)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        foreach (var g in games)
            c.Execute(
                """
                INSERT INTO steam_played (account_id, app_id, last_played, minutes) VALUES (@accountId, @app, @last, @min)
                ON CONFLICT (account_id, app_id) DO UPDATE SET last_played = MAX(COALESCE(last_played, 0), COALESCE(excluded.last_played, 0)), minutes = excluded.minutes
                """,
                new { accountId, app = (long)g.AppId, last = g.LastPlayed?.ToUnixTimeSeconds(), min = g.Minutes }, tx);
        tx.Commit();
        plays.Played("steam", games.Where(g => g.LastPlayed is not null).Select(g => (g.AppId.ToString(), g.LastPlayed!.Value)));
    }

    public void SetPlayedNow(long accountId, uint appId)
    {
        using var c = db.Open();
        c.Execute(
            """
            INSERT INTO steam_played (account_id, app_id, last_played) VALUES (@accountId, @app, @now)
            ON CONFLICT (account_id, app_id) DO UPDATE SET last_played = @now
            """,
            new { accountId, app = (long)appId, now = Now });
        plays.Played("steam", [(appId.ToString(), time.GetUtcNow())]);
    }

    /// <summary>Per app: when anyone last played it.</summary>
    public Dictionary<uint, long> LastPlayed()
    {
        using var c = db.Open();
        return c.Query<(long, long)>("SELECT app_id, MAX(last_played) FROM steam_played WHERE last_played > 0 GROUP BY app_id")
            .ToDictionary(r => (uint)r.Item1, r => r.Item2);
    }

    // ------------------------------------------------------------------ games
    public GameRow? Game(uint appId)
    {
        using var c = db.Open();
        return c.QuerySingleOrDefault<GameRow>("SELECT * FROM steam_games WHERE app_id = @appId", new { appId = (long)appId });
    }

    public IReadOnlyList<GameRow> Games()
    {
        using var c = db.Open();
        return c.Query<GameRow>("SELECT * FROM steam_games").AsList();
    }

    private void Upsert(uint appId, string set, object args)
    {
        using var c = db.Open();
        c.Execute("INSERT OR IGNORE INTO steam_games (app_id) VALUES (@appId)", new { appId = (long)appId });
        var p = new DynamicParameters(args);
        p.Add("appId", (long)appId);
        c.Execute($"UPDATE steam_games SET {set} WHERE app_id = @appId", p);
        changes.Games();
    }

    public void SetFollow(uint appId, bool follow) =>
        Upsert(appId, "follow = @follow, mark = CASE WHEN @follow THEN '' ELSE mark END", new { follow });

    public void SetOverride(uint appId, GameOverride? o) =>
        Upsert(appId, "settings = @s", new { s = o is null ? null : JsonSerializer.Serialize(o, Json) });

    public void SetMark(uint appId, string mark) => Upsert(appId, "mark = @mark, marked_at = @now", new { mark, now = Now });

    public void SetLoaded(uint appId, IReadOnlyDictionary<uint, ulong> manifests) =>
        Upsert(appId, "loaded = @l, pending = NULL", new { l = JsonSerializer.Serialize(manifests) });

    /// <summary>A skipped version has no download to repair, even if automatic updates are enabled later.</summary>
    public void SkipUpdate(uint appId, IReadOnlyDictionary<uint, ulong> manifests) =>
        Upsert(appId, "loaded = @l, pending = NULL, last_job = NULL, last_job_at = NULL", new { l = JsonSerializer.Serialize(manifests) });

    /// <summary>No longer kept: nothing counts as loaded or waiting, so following it again loads it anew.</summary>
    public void Unfollowed(uint appId) => Upsert(appId, "follow = 0, loaded = NULL, pending = NULL, last_job = NULL, last_job_at = NULL", new { });

    public void SetPending(uint appId, PendingUpdate? p) =>
        Upsert(appId, "pending = @p", new { p = p is null ? null : JsonSerializer.Serialize(p, Json) });

    public void SetChecked(uint appId, CacheState s) => Upsert(appId, "checked = @s", new { s = JsonSerializer.Serialize(s, Json) });

    public void SetJob(uint appId, long jobId) => Upsert(appId, "last_job = @jobId, last_job_at = @now", new { jobId, now = Now });

    public static GameOverride? OverrideOf(GameRow? g) => g?.Settings is { } s ? JsonSerializer.Deserialize<GameOverride>(s, Json) : null;
    public static Dictionary<uint, ulong>? LoadedOf(GameRow? g) => g?.Loaded is { } s ? JsonSerializer.Deserialize<Dictionary<uint, ulong>>(s) : null;
    public static PendingUpdate? PendingOf(GameRow? g) => g?.Pending is { } s ? JsonSerializer.Deserialize<PendingUpdate>(s, Json) : null;
    public static CacheState? CheckedOf(GameRow? g) => g?.Checked is { } s ? JsonSerializer.Deserialize<CacheState>(s, Json) : null;

    // ------------------------------------------------------------------ manifests
    public void SaveManifest(ManifestChunks m)
    {
        using var c = db.Open();
        c.Execute(
            "INSERT OR REPLACE INTO steam_manifests (depot_id, manifest_id, chunks, download, size, fetched_at) VALUES (@d, @m, @n, @dl, @sz, @now)",
            new { d = (long)m.DepotId, m = unchecked((long)m.ManifestId), n = m.Chunks.Count, dl = m.Download, sz = m.Size, now = Now });
    }

    /// <summary>Manifests whose files were deleted (versions that are gone).</summary>
    public void ForgetManifests(IEnumerable<(uint Depot, ulong Manifest)> manifests)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        foreach (var (depot, manifest) in manifests)
            c.Execute("DELETE FROM steam_manifests WHERE depot_id = @d AND manifest_id = @m", new { d = (long)depot, m = unchecked((long)manifest) }, tx);
        tx.Commit();
    }

    // ------------------------------------------------------------------ requests, quotas
    public IReadOnlyList<RequestRow> Requests()
    {
        using var c = db.Open();
        return c.Query<RequestRow>("SELECT * FROM steam_requests ORDER BY created_at DESC").AsList();
    }

    public RequestRow? Request(long id)
    {
        using var c = db.Open();
        return c.QuerySingleOrDefault<RequestRow>("SELECT * FROM steam_requests WHERE id = @id", new { id });
    }

    public RequestRow AddRequest(long userId, uint appId, long bytes, string status)
    {
        using var c = db.Open();
        c.Execute(
            """
            INSERT INTO steam_requests (user_id, app_id, status, bytes, created_at) VALUES (@userId, @app, @status, @bytes, @now)
            ON CONFLICT (user_id, app_id) DO UPDATE SET status = excluded.status, bytes = excluded.bytes, created_at = excluded.created_at, decided_at = NULL, decided_by = NULL
            """,
            new { userId, app = (long)appId, status, bytes, now = Now });
        return c.QuerySingle<RequestRow>("SELECT * FROM steam_requests WHERE user_id = @userId AND app_id = @app", new { userId, app = (long)appId });
    }

    public void Decide(long id, string status, long? by)
    {
        using var c = db.Open();
        c.Execute("UPDATE steam_requests SET status = @status, decided_at = @now, decided_by = @by WHERE id = @id", new { id, status, now = Now, by });
    }

    public void DeleteRequest(long id)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM steam_requests WHERE id = @id", new { id });
    }

    public Dictionary<long, long> Quotas()
    {
        using var c = db.Open();
        return c.Query<(long, long)>("SELECT user_id, max_bytes FROM steam_quotas").ToDictionary(r => r.Item1, r => r.Item2);
    }

    /// <summary>null removes the user's own quota (the default applies).</summary>
    public void SetQuota(long userId, long? maxBytes)
    {
        using var c = db.Open();
        if (maxBytes is null) c.Execute("DELETE FROM steam_quotas WHERE user_id = @userId", new { userId });
        else c.Execute("INSERT OR REPLACE INTO steam_quotas (user_id, max_bytes) VALUES (@userId, @maxBytes)", new { userId, maxBytes });
    }
}

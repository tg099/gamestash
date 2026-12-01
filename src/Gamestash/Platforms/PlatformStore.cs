using System.Text.Json;
using Dapper;
using Gamestash.Data;
using Gamestash.Prefill;
using Gamestash.Games;

namespace Gamestash.Platforms;

/// <summary>Games of Epic, Battle.net & co. in SQLite: one row per game, settings and states as JSON.</summary>
public sealed class PlatformStore(Db db, Settings settings, TimeProvider time, Web.Changes changes, IPlayLog plays)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private long Now => time.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>Raised after a game's cache groups changed (the catalog maps groups to games).</summary>
    public event Action? GroupsChanged;

    public PlatformDefaults Defaults(string service) => settings.Get<PlatformDefaults>($"platform.{service}.defaults") ?? new PlatformDefaults();

    public void SetDefaults(string service, PlatformDefaults d) => settings.Set($"platform.{service}.defaults", d);

    public List<PlatformGameRow> Games(string service)
    {
        using var c = db.Open();
        return c.Query<PlatformGameRow>("SELECT * FROM platform_games WHERE service = @service", new { service }).AsList();
    }

    public List<PlatformGameRow> All()
    {
        using var c = db.Open();
        return c.Query<PlatformGameRow>("SELECT * FROM platform_games").AsList();
    }

    public PlatformGameRow? Game(string service, string id)
    {
        using var c = db.Open();
        return c.QuerySingleOrDefault<PlatformGameRow>("SELECT * FROM platform_games WHERE service = @service AND game_id = @id", new { service, id });
    }

    /// <summary>
    /// Takes the platform's current list: new games are added, known ones get their name, art and version
    /// refreshed, games no longer listed are marked gone (their settings and what is cached stay).
    /// Returns the ids that are new.
    /// </summary>
    public List<string> Sync(string service, IReadOnlyList<PlatformTitle> titles, bool firstSync)
    {
        var now = Now;
        var added = new List<string>();
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var known = c.Query<string>("SELECT game_id FROM platform_games WHERE service = @service", new { service }, tx).ToHashSet();
        foreach (var t in titles)
        {
            var owners = JsonSerializer.Serialize(t.Owners, Json);
            if (known.Contains(t.Id))
            {
                c.Execute(
                    """
                    UPDATE platform_games SET name = @Name, image = @Image, image_wide = @ImageWide, version = @Version, owners = @owners,
                        last_played = COALESCE(@LastPlayed, last_played), seen_at = @now, gone = 0
                    WHERE service = @service AND game_id = @Id
                    """,
                    new { t.Name, t.Image, t.ImageWide, t.Version, owners, t.LastPlayed, now, service, t.Id }, tx);
            }
            else
            {
                c.Execute(
                    """
                    INSERT INTO platform_games (service, game_id, name, image, image_wide, version, owners, mark, last_played, seen_at)
                    VALUES (@service, @Id, @Name, @Image, @ImageWide, @Version, @owners, @mark, @LastPlayed, @now)
                    """,
                    new { service, t.Id, t.Name, t.Image, t.ImageWide, t.Version, owners, mark = firstSync ? "" : "new", t.LastPlayed, now }, tx);
                added.Add(t.Id);
            }
        }
        var ids = titles.Select(t => t.Id).ToHashSet();
        foreach (var id in known.Where(k => !ids.Contains(k)))
            c.Execute("UPDATE platform_games SET gone = 1 WHERE service = @service AND game_id = @id", new { service, id }, tx);
        tx.Commit();
        plays.Played(service, titles.Where(t => t.LastPlayed is not null).Select(t => (t.Id, DateTimeOffset.FromUnixTimeSeconds(t.LastPlayed!.Value))));
        changes.Games();
        return added;
    }

    /// <summary>A game Gamestash knows about without the platform listing it (yet), e.g. a Battle.net product just added.</summary>
    public void Ensure(string service, PlatformTitle t)
    {
        using var c = db.Open();
        c.Execute(
            """
            INSERT INTO platform_games (service, game_id, name, image, image_wide, version, owners, seen_at)
            VALUES (@service, @Id, @Name, @Image, @ImageWide, @Version, '[]', @now)
            ON CONFLICT (service, game_id) DO UPDATE SET gone = 0
            """,
            new { service, t.Id, t.Name, t.Image, t.ImageWide, t.Version, now = Now });
        changes.Games();
    }

    public void Remove(string service, string id)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM platform_games WHERE service = @service AND game_id = @id", new { service, id });
        changes.Games();
        GroupsChanged?.Invoke();
    }

    private void Set(string service, string id, string assignments, object values)
    {
        using var c = db.Open();
        var p = new DynamicParameters(values);
        p.Add("service", service);
        p.Add("id", id);
        c.Execute($"UPDATE platform_games SET {assignments} WHERE service = @service AND game_id = @id", p);
        changes.Games();
    }

    public void SetFollow(string service, string id, bool follow) =>
        Set(service, id, "follow = @follow, mark = CASE WHEN @follow THEN '' ELSE mark END", new { follow });

    public void SetMark(string service, string id, string mark) => Set(service, id, "mark = @mark", new { mark });

    public void SetOverride(string service, string id, PlatformOverride? o) =>
        Set(service, id, "settings = @s", new { s = o is null ? null : JsonSerializer.Serialize(o, Json) });

    public void SetLoaded(string service, string id, string version) => Set(service, id, "loaded = @version, pending = NULL", new { version });

    /// <summary>No longer kept: nothing counts as loaded or waiting, so following it again loads it anew.</summary>
    public void Unfollowed(string service, string id) => Set(service, id, "follow = 0, loaded = NULL, pending = NULL, stage_job = NULL", new { });

    public void SetPending(string service, string id, PlatformPending? p) =>
        Set(service, id, "pending = @p", new { p = p is null ? null : JsonSerializer.Serialize(p, Json) });

    public void SetChecked(string service, string id, PlatformState s) => Set(service, id, "checked = @s", new { s = JsonSerializer.Serialize(s, Json) });

    public void SetJob(string service, string id, long job) => Set(service, id, "last_job = @job, last_job_at = @now", new { job, now = Now });

    public void SetStage(string service, string id, long? job) => Set(service, id, "stage_job = @job", new { job });

    public void SetPlanInfo(string service, string id, PlanInfo info)
    {
        var json = JsonSerializer.Serialize(info, Json);
        if (Game(service, id)?.PlanInfo == json) return;
        Set(service, id, "plan_info = @json", new { json });
    }

    public static PlanInfo? PlanInfoOf(PlatformGameRow? g)
    {
        if (g?.PlanInfo is not { } s) return null;
        try
        {
            return JsonSerializer.Deserialize<PlanInfo>(s, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void SetGroups(string service, string id, IReadOnlyList<string> groups)
    {
        var json = JsonSerializer.Serialize(groups.Order(StringComparer.Ordinal).ToList(), Json);
        if (Game(service, id)?.Groups == json) return;
        Set(service, id, "groups = @json", new { json });
        GroupsChanged?.Invoke();
    }

    public static PlatformOverride? OverrideOf(PlatformGameRow? g) => g?.Settings is { } s ? JsonSerializer.Deserialize<PlatformOverride>(s, Json) : null;
    public static PlatformPending? PendingOf(PlatformGameRow? g) => g?.Pending is { } s ? JsonSerializer.Deserialize<PlatformPending>(s, Json) : null;
    public static PlatformState? CheckedOf(PlatformGameRow? g) => g?.Checked is { } s ? JsonSerializer.Deserialize<PlatformState>(s, Json) : null;
    public static IReadOnlyList<string> GroupsOf(PlatformGameRow? g) => g?.Groups is { } s ? JsonSerializer.Deserialize<List<string>>(s, Json) ?? [] : [];
    public static IReadOnlyList<string> OwnersOf(PlatformGameRow? g) => g?.Owners is { } s ? JsonSerializer.Deserialize<List<string>>(s, Json) ?? [] : [];

    public static PlatformTitle TitleOf(PlatformGameRow g) => new(g.GameId, g.Name, g.Image, g.ImageWide, g.Version ?? "", OwnersOf(g), g.LastPlayed);
}

/// <summary>One platform's games for the storage view: cache group → game, from the groups each game's last plan named.</summary>
public sealed class PlatformCatalog : IGameCatalogSource
{
    private readonly PlatformStore _store;
    private volatile Dictionary<string, PlatformGameRow>? _byGroup;

    public PlatformCatalog(string service, PlatformStore store)
    {
        Service = service;
        _store = store;
        store.GroupsChanged += () => _byGroup = null;
    }

    public string Service { get; }

    private Dictionary<string, PlatformGameRow> Map()
    {
        if (_byGroup is { } m) return m;
        var map = new Dictionary<string, PlatformGameRow>(StringComparer.Ordinal);
        foreach (var g in _store.Games(Service))
            foreach (var grp in PlatformStore.GroupsOf(g))
                map.TryAdd(grp, g);
        _byGroup = map;
        return map;
    }

    public GameInfo? ForGroup(string service, string group) =>
        service == Service && Map().TryGetValue(group, out var g) ? new GameInfo(Service, g.GameId, g.Name, g.ImageWide ?? g.Image) : null;

    public IReadOnlyList<string> GroupsOf(string service, string gameId) =>
        service == Service ? PlatformStore.GroupsOf(_store.Game(Service, gameId)) : [];

    /// <summary>Drops the map after games were added or renamed.</summary>
    public void Invalidate() => _byGroup = null;
}

namespace Gamestash.Manage;

/// <summary>A storage item together with its platform, for lists that span platforms.</summary>
public sealed record PlatformItem(string Service, StorageItem Item);

/// <summary>
/// Something worth tidying up. Kinds: "unused" (nothing of it loaded by any PC for half a year),
/// "big_unused" (large games unused for three months), "slow" (groups that read slower than the LAN
/// needs), "stray" (files the health check found that belong to nothing).
/// </summary>
public sealed record Suggestion(string Kind, int Days, long Bytes, int Count, IReadOnlyList<PlatformItem> Items);

/// <summary>Thresholds of the clean-up rules.</summary>
public sealed record SuggestionRules(int UnusedDays, long UnusedMinBytes, int BigDays, long BigMinBytes, int BigMax, long StrayMinBytes)
{
    /// <summary>Half a year and 10 GB; big means 20 GB unused for three months; stray files from 1 GB on.</summary>
    public static readonly SuggestionRules Default = new(180, 10_000_000_000, 90, 20_000_000_000, 5, 1_000_000_000);
}

/// <summary>The rules behind the clean-up card. Only suggests what is worth a look; usually it says nothing.</summary>
public static class Suggestions
{
    public static IReadOnlyList<Suggestion> For(StorageIndex index, IntegrityReport? health, long now, SuggestionRules? rules = null)
    {
        var r = rules ?? SuggestionRules.Default;
        var list = new List<Suggestion>();
        var groups = index.Groups();
        var unusedBefore = now - r.UnusedDays * 86400L;
        var bigBefore = now - r.BigDays * 86400L;

        var unused = groups.Where(g => g.LastUsed < unusedBefore).ToList();
        if (unused.Sum(g => g.Bytes) >= r.UnusedMinBytes)
            list.Add(new Suggestion("unused", r.UnusedDays, unused.Sum(g => g.Bytes), unused.Count, ItemsOf(index, unused)));

        // big games between three and six months unused (older ones are in "unused" already)
        var big = ItemsOf(index, groups.Where(g => g.LastUsed < bigBefore && g.LastUsed >= unusedBefore))
            .Where(i => i.Item.Bytes >= r.BigMinBytes)
            .Take(r.BigMax)
            .ToList();
        if (big.Count > 0)
            list.Add(new Suggestion("big_unused", r.BigDays, big.Sum(i => i.Item.Bytes), big.Count, big));

        var speeds = index.Speeds();
        var slow = groups.Where(g => speeds.GetValueOrDefault((g.Service, g.Group)) is { MaybeCached: false } s && s.BytesPerSecond < SpeedCheck.LanBytesPerSecond).ToList();
        if (slow.Count > 0)
            list.Add(new Suggestion("slow", 0, slow.Sum(g => g.Bytes), slow.Count, ItemsOf(index, slow, speeds)));

        if (health is { Cleaned: false } h && h.OrphanBytes + h.TempBytes >= r.StrayMinBytes)
            list.Add(new Suggestion("stray", 0, h.OrphanBytes + h.TempBytes, (int)(h.Orphans + h.TempFiles), []));
        return list;
    }

    private static List<PlatformItem> ItemsOf(StorageIndex index, IEnumerable<GroupStat> groups, Dictionary<(string, string), SpeedResult>? speeds = null) =>
        groups.GroupBy(g => g.Service)
            .SelectMany(s => index.ItemsOf(s.Key, s, speeds ?? index.Speeds(s.Key)).Select(i => new PlatformItem(s.Key, i)))
            .OrderByDescending(i => i.Item.Bytes)
            .ToList();
}

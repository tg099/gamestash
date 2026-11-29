using Gamestash.Data;

namespace Gamestash.Steam;

/// <summary>
/// Which Steam content server is fastest from this line: once a day the same chunk is downloaded from a
/// few servers (about 1 MB each) and the fastest one goes into the prefill jobs. Real Steam clients pick
/// their own servers; that doesn't matter for the cache, its key is only the path.
/// </summary>
public sealed class CdnRanking(Settings settings, ICdnProbe probe, ManifestStore manifests, TimeProvider time, ILogger<CdnRanking> log)
{
    private const string Key = "steam.cdn";
    private const int MaxHosts = 6;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public sealed record Ranked(string Host, string Type, double? BytesPerSecond);

    public sealed record State(IReadOnlyList<Ranked> Hosts, long MeasuredAt, string? Sample);

    public State Current => settings.Get<State>(Key) ?? new State([], 0, null);

    /// <summary>The host for prefill items; null until servers are known.</summary>
    public string? Best => Current.Hosts.FirstOrDefault()?.Host;

    public bool Due => time.GetUtcNow().ToUnixTimeSeconds() - Current.MeasuredAt > 86400 || Current.Hosts.Count == 0;

    /// <summary>Fastest first; servers that failed or weren't measured go last, by Steam's load figure.</summary>
    public static IReadOnlyList<Ranked> Rank(IEnumerable<(CdnHost Host, double? Speed)> measured) =>
        measured.OrderByDescending(m => m.Speed ?? -1).ThenBy(m => m.Host.Load).ThenBy(m => m.Host.Host, StringComparer.Ordinal)
            .Select(m => new Ranked(m.Host.Host, m.Host.Type, m.Speed)).ToList();

    public async Task<State> MeasureAsync(ISteamSession session, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var hosts = (await session.CdnHostsAsync(ct)).Take(MaxHosts).ToList();
            var sample = Sample();
            var results = new List<(CdnHost, double?)>();
            foreach (var h in hosts)
            {
                // one after the other: in parallel they would share the line and all look slow
                double? speed = sample is { } s ? await probe.MeasureAsync($"http://{h.Host}{s}", ct) : null;
                results.Add((h, speed));
            }
            var state = new State(Rank(results), time.GetUtcNow().ToUnixTimeSeconds(), sample);
            if (state.Hosts.Count > 0) settings.Set(Key, state);
            log.LogInformation("Steam content servers ranked: {Hosts}", string.Join(", ", state.Hosts.Select(h => $"{h.Host} {(h.BytesPerSecond ?? 0) / 1e6:F1} MB/s")));
            return state;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A chunk of about 1 MB from a manifest already on disk, so every server is timed with the same file.</summary>
    private string? Sample()
    {
        if (!Directory.Exists(manifests.Dir)) return null;
        foreach (var file in Directory.EnumerateFiles(manifests.Dir, "*.chunks", SearchOption.AllDirectories).Take(20))
        {
            ManifestChunks m;
            try { m = ManifestStore.Read(File.ReadAllBytes(file)); }
            catch (Exception e) when (e is IOException or InvalidDataException) { continue; }
            var pick = m.Chunks.Where(c => c.Compressed is >= 256_000 and <= 1_100_000).OrderByDescending(c => c.Compressed).FirstOrDefault();
            if (pick.Sha is not null) return $"/depot/{m.DepotId}/chunk/{pick.Sha}";
        }
        return null;
    }
}

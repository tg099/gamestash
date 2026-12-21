// Contracts between features that are built side by side. Each has a do-nothing default (registered in
// Program.cs with TryAdd after all features), so every feature compiles and runs on its own; the feature
// that owns a contract registers the real implementation in its Add… method.

namespace Gamestash.Games
{
    /// <summary>Objects of one cache group that only earlier versions of a game needed.</summary>
    public sealed record OldObjects(string Service, string Group, IReadOnlyList<long> Ids, long Bytes);

    /// <summary>
    /// What a platform knows about its games' versions, for tidying up: which cached objects belong to
    /// versions no PC downloads any more (a game updated weekly for a year leaves a lot behind). Steam and
    /// the other platforms each answer for theirs; storage management deletes what they name.
    /// </summary>
    public interface IOldVersions
    {
        /// <param name="unusedSince">unix seconds: objects a PC read after this stay, whatever version they belong to</param>
        Task<IReadOnlyList<OldObjects>> FindAsync(long unusedSince, CancellationToken ct);

        /// <summary>
        /// After the old objects are gone: the platform's own leftovers of those versions (manifest files
        /// and the like) and fresh numbers for its games. Returns the bytes freed outside the cache.
        /// </summary>
        Task<long> AfterAsync(CancellationToken ct);
    }

    /// <summary>A game as people know it, e.g. Steam app 730 "Counter-Strike 2".</summary>
    public sealed record GameInfo(string Service, string Id, string Name, string? ImageUrl);

    /// <summary>
    /// Turns cache groups into games. The cache groups objects by (service, group): for Steam the group is
    /// the depot id, for other platforms the host. Owned by Steam (depot → app); others answer null for now.
    /// </summary>
    public interface IGameCatalog
    {
        /// <summary>The game a cache group belongs to, or null if unknown.</summary>
        GameInfo? ForGroup(string service, string group);

        /// <summary>All cache groups of a game (Steam: its depots, including DLC and language depots).</summary>
        IReadOnlyList<string> GroupsOf(string service, string gameId);
    }

    public sealed class NoGameCatalog : IGameCatalog
    {
        public GameInfo? ForGroup(string service, string group) => null;
        public IReadOnlyList<string> GroupsOf(string service, string gameId) => [];
    }

    /// <summary>One platform's part of the catalog (Steam, Epic, Battle.net); the catalog asks the one for the service.</summary>
    public interface IGameCatalogSource : IGameCatalog
    {
        /// <summary>The cache's platform key ("steam", "epicgames", "blizzard").</summary>
        string Service { get; }
    }

    /// <summary>All platforms' catalogs behind one <see cref="IGameCatalog"/>.</summary>
    public sealed class GameCatalog(IEnumerable<IGameCatalogSource> sources) : IGameCatalog
    {
        private readonly Dictionary<string, IGameCatalogSource> _by = sources.ToDictionary(s => s.Service);

        public GameInfo? ForGroup(string service, string group) => _by.GetValueOrDefault(service)?.ForGroup(service, group);

        public IReadOnlyList<string> GroupsOf(string service, string gameId) => _by.GetValueOrDefault(service)?.GroupsOf(service, gameId) ?? [];
    }
}

namespace Gamestash.Prefill
{
    /// <summary>
    /// One file a PC would request: Host and path as on the wire, size if known. <paramref name="Slices"/>
    /// limits it to parts of the file, as 1 MiB slice numbers ("0-3,7"): Battle.net clients read only the
    /// byte ranges they need out of large archives, and only those are worth loading.
    /// </summary>
    public sealed record PrefillItem(string Host, string Path, long Size, string? Slices = null);

    /// <summary>Slice numbers written compactly: "0-3,7,9-12".</summary>
    public static class SliceSpec
    {
        public static string Format(IEnumerable<long> slices)
        {
            var sorted = slices.Distinct().Order().ToList();
            var parts = new List<string>();
            for (var i = 0; i < sorted.Count;)
            {
                var j = i;
                while (j + 1 < sorted.Count && sorted[j + 1] == sorted[j] + 1) j++;
                parts.Add(i == j ? sorted[i].ToString() : $"{sorted[i]}-{sorted[j]}");
                i = j + 1;
            }
            return string.Join(',', parts);
        }

        public static IEnumerable<long> Parse(string spec)
        {
            foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dash = part.IndexOf('-');
                if (dash < 0)
                {
                    yield return long.Parse(part);
                    continue;
                }
                var from = long.Parse(part[..dash]);
                var to = long.Parse(part[(dash + 1)..]);
                for (var i = from; i <= to; i++) yield return i;
            }
        }
    }

    public enum PrefillReason { Update, Install, Preload, Purchase, Request, Manual }

    /// <summary>
    /// Load a set of files into the cache, e.g. the chunks of a Steam update. The engine fetches every item
    /// through the cache exactly as a PC would (same cache key: Ident + path), skips what is already there,
    /// and honours time windows, throttling and game mode.
    /// </summary>
    /// <param name="Service">platform key as in the cache ("steam")</param>
    /// <param name="Ident">cache identity: "steam" for Steam, else the host</param>
    /// <param name="GameId">platform's id of the game (Steam app id)</param>
    /// <param name="Headers">request headers to send (Steam: User-Agent "Valve/Steam HTTP Client 1.0")</param>
    /// <param name="Priority">higher runs first; the game being played now gets the highest</param>
    /// <param name="RequestedBy">user id if a person asked for it</param>
    public sealed record PrefillJob(
        string Service,
        string Ident,
        string GameId,
        string Title,
        PrefillReason Reason,
        int Priority,
        long? RequestedBy,
        IReadOnlyList<KeyValuePair<string, string>> Headers,
        IReadOnlyList<PrefillItem> Items);

    /// <summary>A signed download address, optionally on a different CDN host than the manifest listed.</summary>
    public sealed record SignedUrl(string PathAndQuery, string? Host = null);

    /// <summary>
    /// A platform whose CDN only hands out files under signed, short-lived addresses (Ubisoft). Its plans
    /// list the plain paths; the prefill engine asks for signatures right before downloading.
    /// </summary>
    public interface IUrlSigner
    {
        /// <summary>The platform key (prefill job service) this signer is for.</summary>
        string Service { get; }

        /// <summary>For each given path (without query), the path and query to download it from now.</summary>
        Task<IReadOnlyDictionary<string, string>> SignAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct);

        /// <summary>For each given path (without query), the signed path/query and optional host to download it from now.</summary>
        async Task<IReadOnlyDictionary<string, SignedUrl>> SignUrlsAsync(string gameId, IReadOnlyList<string> uris, CancellationToken ct)
        {
            var plain = await SignAsync(gameId, uris, ct);
            return plain.ToDictionary(kv => kv.Key, kv => new SignedUrl(kv.Value));
        }

        /// <summary>
        /// Host-aware signing: prefers <paramref name="preferredHost"/> when usable and avoids <paramref name="failedHosts"/>.
        /// </summary>
        Task<IReadOnlyDictionary<string, SignedUrl>> SignUrlsAsync(
            string gameId, IReadOnlyList<string> uris, string? preferredHost, IReadOnlySet<string>? failedHosts, CancellationToken ct) =>
            SignUrlsAsync(gameId, uris, ct);

        /// <summary>Tells the signer that a signed host failed (e.g. 401/403/5xx), so it may switch hosts.</summary>
        void ReportHostFailure(string host, int? statusCode) { }
    }

    /// <summary>A platform's pool of CDN hosts for failover when a single edge server fails.</summary>
    public interface ICdnHostPool
    {
        string Service { get; }
        string? PickHost(string gameId, string defaultHost, IReadOnlySet<string> failedHosts);
        void ReportFailure(string host, int? statusCode);
    }

    public interface IPrefillQueue
    {
        /// <summary>Queues a job and returns its id.</summary>
        Task<long> EnqueueAsync(PrefillJob job, CancellationToken ct);

        /// <summary>When that many bytes from the internet would be done, honouring windows and throttle; null if unknown.</summary>
        DateTimeOffset? EstimateFinish(long bytes);

        /// <summary>
        /// Stops the open jobs of a game, e.g. when it is no longer kept or was deleted from the cache.
        /// <paramref name="gameId"/> null: every job of the platform; <paramref name="service"/> null: every job.
        /// Returns how many were stopped. What they loaded stays in the cache.
        /// </summary>
        int Cancel(string? service, string? gameId);

        /// <summary>
        /// Raised after a job went through all its files (state "done", or "failed" if none could be loaded):
        /// the game's numbers are worth counting again, and earlier versions may now be tidied away.
        /// </summary>
        event Action<FinishedJob>? JobFinished;
    }

    /// <summary>A job that went through: which game, and how it ended.</summary>
    public sealed record FinishedJob(long Id, string Service, string GameId, string State, string Reason, int ItemsFailed = 0);

    public sealed class NoPrefillQueue : IPrefillQueue
    {
        public Task<long> EnqueueAsync(PrefillJob job, CancellationToken ct) => throw new NotSupportedException("No prefill engine registered");
        public DateTimeOffset? EstimateFinish(long bytes) => null;
        public int Cancel(string? service, string? gameId) => 0;
        public event Action<FinishedJob>? JobFinished { add { } remove { } }
    }

    /// <summary>Someone is playing (or stopped): downloads from the internet pause while any source says so.</summary>
    public interface IGameModeSignals
    {
        /// <param name="source">who reports, e.g. "steam:76561198…"; the same source switches its own report off</param>
        /// <param name="gameId">platform game id if known (e.g. Steam app id), so the UI can ignore it</param>
        void Report(string source, bool active, string? reason, string? gameId = null);
    }

    /// <summary>Whether game mode is on right now, as the engine that pauses downloads sees it (Home Assistant shows it).</summary>
    public interface IGameModeState
    {
        bool Active { get; }
    }

    public sealed class NoGameModeSignals : IGameModeSignals
    {
        public void Report(string source, bool active, string? reason, string? gameId = null) { }
    }

    /// <summary>
    /// When games were played, so the queue can put first what will probably be played today. Owned by
    /// Prefill; Steam and the platforms report what they learn ("is playing", "last played"). Reporting the
    /// same day twice is harmless.
    /// </summary>
    public interface IPlayLog
    {
        void Played(string service, IEnumerable<(string GameId, DateTimeOffset At)> plays);
    }

    public sealed class NoPlayLog : IPlayLog
    {
        public void Played(string service, IEnumerable<(string GameId, DateTimeOffset At)> plays) { }
    }
}

namespace Gamestash.Users
{
    /// <summary>
    /// A feature that keeps something per user outside the database rows that go with the user (a running
    /// Steam connection, a library in memory). Told after a user was deleted.
    /// </summary>
    public interface IUserCleanup
    {
        Task UserDeletedAsync(long userId);
    }
}

namespace Gamestash.Notify
{
    /// <summary>Kinds of events people can be told about (ntfy, Gotify, Discord, Telegram …).</summary>
    public enum NoticeKind { UpdateCached, DownloadFinished, CacheFull, NewVersion, GameRequested, ImportFinished, Problem }

    /// <summary>Tells people about events. Owned by Extras; fire and forget, never throws.</summary>
    public interface INotifier
    {
        void Notify(NoticeKind kind, string title, string message);

        /// <summary>
        /// The same, worded in the instance's language: the notifier picks German or English texts
        /// (<see cref="Gamestash.Texts.ServerTexts"/>). Stand-ins without a language get the German ones.
        /// </summary>
        void Notify(NoticeKind kind, Func<Gamestash.Texts.ServerTexts, Gamestash.Texts.ServerText> text)
        {
            var t = text(Gamestash.Texts.ServerTexts.German);
            Notify(kind, t.Title, t.Message);
        }
    }

    public sealed class NoNotifier : INotifier
    {
        public void Notify(NoticeKind kind, string title, string message) { }
    }
}

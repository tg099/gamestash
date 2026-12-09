using Gamestash.Notify;
using Gamestash.Prefill;
using Gamestash.Users;
using Gamestash.Web;

namespace Gamestash.Steam;

/// <summary>
/// Normal users ask for a game to be kept in the cache; an admin approves (or the setting does).
/// Each user's open and approved requests must fit their quota.
/// </summary>
public sealed class SteamRequests(SteamStore store, SteamLibrary library, GameLoader loader, UserStore users, INotifier notifier, ILogger<SteamRequests> log)
{
    private readonly Lock _requestLock = new();

    public long QuotaOf(long userId) => store.Quotas().TryGetValue(userId, out var q) ? q : store.Defaults().DefaultQuota;

    /// <summary>What a user's open and approved requests take today (current sizes of those games).</summary>
    public long UsedBy(long userId) =>
        store.Requests().Where(r => r.UserId == userId && r.Status is "pending" or "approved").Sum(r => SizeOf((uint)r.AppId) ?? r.Bytes);

    public long? SizeOf(uint appId) => library.Current.App(appId) is { } app ? loader.StateOf(app, store.Game(appId)).Total : null;

    public async Task<RequestRow> RequestAsync(User user, uint appId, CancellationToken ct)
    {
        if (library.Current.App(appId) is not { IsGame: true } app) throw ApiException.NotFound();
        long size;
        bool approve;
        RequestRow row;
        lock (_requestLock)
        {
            if (store.Game(appId) is { Follow: true }) throw ApiException.Conflict("steam_already_followed");
            size = SizeOf(appId) ?? 0;
            var existing = store.Requests().FirstOrDefault(r => r.UserId == user.Id && r.AppId == appId && r.Status is "pending" or "approved");
            if (existing is not null) return existing;
            if (!Rules.FitsQuota(QuotaOf(user.Id), UsedBy(user.Id), size)) throw ApiException.BadRequest("steam_quota");

            approve = user.IsAdmin || store.Defaults().AutoApprove;
            row = store.AddRequest(user.Id, appId, size, approve ? "approved" : "pending");
        }
        if (approve) await ApproveAsync(row.Id, user.IsAdmin ? user.Id : null, ct);
        else notifier.Notify(NoticeKind.GameRequested, t => t.GameRequested(user.DisplayName, app.Name, size));
        return store.Request(row.Id) ?? row;
    }

    public async Task ApproveAsync(long id, long? by, CancellationToken ct)
    {
        var r = store.Request(id) ?? throw ApiException.NotFound();
        store.Decide(id, "approved", by);
        var appId = (uint)r.AppId;
        store.SetFollow(appId, true);
        try
        {
            await loader.LoadAsync(appId, PrefillReason.Request, r.UserId, ct);
        }
        catch (ApiException e) when (e.Code is "steam_offline" or "steam_no_engine")
        {
            // followed already: the watcher loads it once Steam (or the engine) is there
            log.LogInformation("Request {Id} approved, loading later: {Code}", id, e.Code);
        }
    }

    public void Deny(long id, long by)
    {
        if (store.Request(id) is null) throw ApiException.NotFound();
        store.Decide(id, "denied", by);
    }

    public object View(RequestRow r)
    {
        var app = library.Current.App((uint)r.AppId);
        return new
        {
            r.Id,
            r.UserId,
            UserName = users.Get(r.UserId)?.DisplayName ?? "?",
            r.AppId,
            Name = app?.Name ?? $"App {r.AppId}",
            Header = app?.HeaderImage,
            r.Status,
            Bytes = SizeOf((uint)r.AppId) ?? r.Bytes,
            r.CreatedAt,
            r.DecidedAt,
        };
    }
}

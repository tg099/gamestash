using Gamestash.Auth;
using Gamestash.Prefill;
using Gamestash.Users;
using Gamestash.Web;

namespace Gamestash.Steam;

/// <summary>/api/steam: linked accounts, sign-in, the library, per-game settings, requests.</summary>
public static class SteamEndpoints
{
    public sealed record PasswordLogin(string? Username, string? Password);
    public sealed record CodeInput(string? Code);
    public sealed record FollowInput(bool Follow);
    public sealed record LoadInput(bool Follow);
    public sealed record QuotaInput(long? MaxBytes);
    public sealed record AccountGameModeInput(bool IgnoreGameMode);

    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/steam").RequireAccount();
        var admin = app.MapGroup("/api/steam").RequireAccount(admin: true);

        // ------------------------------------------------------------ accounts
        g.MapGet("/accounts", (HttpContext ctx, SteamStore store, SteamAccounts accounts, SteamLibrary library, UserStore users) =>
        {
            var me = ctx.Account()!;
            var snap = library.Current;
            var ignored = store.GameModeIgnored();
            var counts = snap.Owners.Where(o => snap.App(o.Key)?.IsGame == true)
                .SelectMany(o => o.Value.Select(x => x.AccountId)).GroupBy(x => x).ToDictionary(x => x.Key, x => x.Count());
            return store.Accounts().Where(a => me.IsAdmin || a.UserId == me.Id).Select(a =>
            {
                var st = a.TokenInvalid ? new ConnectionState(Connection.SignInAgain, null, 0, null, 0) : accounts.StateOf(a.Id);
                return new
                {
                    a.Id,
                    a.UserId,
                    UserName = users.Get(a.UserId)?.DisplayName,
                    Mine = a.UserId == me.Id,
                    SteamId = a.SteamId.ToString(),
                    a.AccountName,
                    a.PersonaName,
                    a.IgnoreGameMode,
                    State = st.State.ToString().ToLowerInvariant() switch { "signinagain" => "signin", var s => s },
                    st.Error,
                    st.RetryAt,
                    Playing = st.State != Connection.Connected || st.PlayingApp == 0 ? null : new
                    {
                        AppId = st.PlayingApp,
                        Name = snap.App(st.PlayingApp)?.Name,
                        Ignored = a.IgnoreGameMode || ignored.Contains(st.PlayingApp),
                    },
                    a.SyncedAt,
                    Games = counts.GetValueOrDefault(a.Id),
                };
            });
        });

        g.MapPut("/accounts/{id:long}/gamemode", (long id, AccountGameModeInput req, HttpContext ctx, SteamStore store, SteamAccounts accounts) =>
        {
            var a = Mine(ctx, store, id);
            store.SetIgnoreGameMode(a.Id, req.IgnoreGameMode);
            accounts.RefreshGameMode();
            return Results.NoContent();
        });

        // ------------------------------------------------------------ game mode ignore list
        admin.MapGet("/gamemode/ignored", (SteamStore store, SteamLibrary library, SteamAccounts accounts) =>
        {
            var snap = library.Current;
            var playing = store.Accounts()
                .Where(a => !a.TokenInvalid)
                .Select(a => accounts.StateOf(a.Id))
                .Where(st => st.State == Connection.Connected && st.PlayingApp != 0)
                .Select(st => st.PlayingApp)
                .ToHashSet();
            return store.GameModeIgnored()
                .Select(id => new
                {
                    AppId = id,
                    Name = snap.App(id)?.Name,
                    Playing = playing.Contains(id),
                })
                .OrderBy(x => x.Name ?? $"App {x.AppId}", StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.AppId);
        });

        admin.MapPut("/gamemode/ignored/{id:long}", (long id, SteamStore store, SteamAccounts accounts) =>
        {
            var appId = AppId(id);
            store.SetGameModeIgnored(appId, true);
            accounts.RefreshGameMode();
            return Results.NoContent();
        });

        admin.MapDelete("/gamemode/ignored/{id:long}", (long id, SteamStore store, SteamAccounts accounts) =>
        {
            var appId = AppId(id);
            store.SetGameModeIgnored(appId, false);
            accounts.RefreshGameMode();
            return Results.NoContent();
        });

        g.MapDelete("/accounts/{id:long}", async (long id, HttpContext ctx, SteamStore store, SteamAccounts accounts, SteamLibrary library) =>
        {
            var a = Mine(ctx, store, id);
            await accounts.Stop(a.Id);
            store.Unlink(a.Id);
            library.Rebuild();
            return Results.NoContent();
        });

        g.MapPost("/accounts/{id:long}/reconnect", (long id, HttpContext ctx, SteamStore store, SteamAccounts accounts) =>
        {
            accounts.Start(Mine(ctx, store, id));
            return Results.NoContent();
        });

        // ------------------------------------------------------------ sign-in
        g.MapGet("/login", (HttpContext ctx, SteamLogins logins) => logins.Get(ctx.Account()!.Id) is { } v ? Results.Ok(v) : Results.NoContent());
        g.MapPost("/login/qr", (HttpContext ctx, SteamLogins logins, CancellationToken ct) => logins.StartQrAsync(ctx.Account()!.Id, ct));
        g.MapPost("/login/password", (PasswordLogin req, HttpContext ctx, SteamLogins logins, CancellationToken ct) =>
            logins.StartPasswordAsync(ctx.Account()!.Id, req.Username, req.Password, ct));
        g.MapPost("/login/code", (CodeInput req, HttpContext ctx, SteamLogins logins, CancellationToken ct) => logins.SendCodeAsync(ctx.Account()!.Id, req.Code, ct));
        g.MapDelete("/login", async (HttpContext ctx, SteamLogins logins) =>
        {
            await logins.CancelAsync(ctx.Account()!.Id);
            return Results.NoContent();
        });

        // ------------------------------------------------------------ library
        g.MapGet("/games", (HttpContext ctx, SteamStore store, SteamLibrary library, SteamAccounts accounts, GameLoader loader, SteamRequests requests) =>
        {
            var me = ctx.Account()!;
            var snap = library.Current;
            var rows = store.Games().ToDictionary(r => (uint)r.AppId);
            var played = store.LastPlayed();
            var reqs = store.Requests().Where(r => r.Status is "pending" or "approved").GroupBy(r => (uint)r.AppId).ToDictionary(x => x.Key, x => x.ToList());
            var linked = store.Accounts();
            var ignored = store.GameModeIgnored();
            var playing = new HashSet<uint>();
            var blocking = new HashSet<uint>();
            foreach (var a in linked)
            {
                if (a.TokenInvalid) continue;
                var st = accounts.StateOf(a.Id);
                if (st.State != Connection.Connected || st.PlayingApp == 0) continue;
                playing.Add(st.PlayingApp);
                if (!a.IgnoreGameMode && !ignored.Contains(st.PlayingApp))
                    blocking.Add(st.PlayingApp);
            }
            var connected = accounts.Sessions().Count;
            return new
            {
                Connected = connected,
                Accounts = linked.Count,
                Offline = connected > 0 || linked.Count == 0 ? null : OfflineOf(linked, accounts),
                Quota = requests.QuotaOf(me.Id),
                QuotaUsed = requests.UsedBy(me.Id),
                Games = snap.Games.Select(id => Summary(snap, snap.Apps[id], rows.GetValueOrDefault(id), loader, played, reqs.GetValueOrDefault(id), me, playing.Contains(id), ignored.Contains(id), blocking.Contains(id))),
            };
        });

        // why no account is connected: sign-in needed beats all; else the most recent reason, and since
        // when nothing has been connected (the UI waits a moment before it worries anybody)
        static object OfflineOf(IReadOnlyList<SteamAccount> linked, SteamAccounts accounts)
        {
            var states = linked.Select(a => (a, st: a.TokenInvalid ? new ConnectionState(Connection.SignInAgain, null, 0, null, 0) : accounts.StateOf(a.Id))).ToList();
            var signIn = states.All(x => x.st.State == Connection.SignInAgain);
            var since = states.Select(x => x.a.TokenInvalid ? 0 : accounts.DownSince(x.a.Id) ?? 0).DefaultIfEmpty(0).Max();
            var reason = signIn ? "signin" : states.Select(x => x.st.Error).FirstOrDefault(e => e == "replaced") ?? "connecting";
            var retry = states.Select(x => x.st.RetryAt).Where(x => x is not null).DefaultIfEmpty(null).Min();
            return new { Reason = reason, Since = since == 0 ? (long?)null : since, RetryAt = retry };
        }

        g.MapGet("/games/{id:long}", (long id, HttpContext ctx, SteamStore store, SteamLibrary library, SteamAccounts accounts, GameLoader loader, SteamRequests requests) =>
        {
            var me = ctx.Account()!;
            var snap = library.Current;
            var appId = AppId(id);
            var app = snap.App(appId) ?? throw ApiException.NotFound();
            var row = store.Game(appId);
            var settings = loader.SettingsOf(appId);
            var sel = loader.Selection(app, settings);
            var reqs = store.Requests().Where(r => r.AppId == appId).ToList();
            var ownedDlcs = snap.OwnedDlcs(app);
            var dlcIds = app.Dlcs.Concat(app.Depots.Select(d => d.DlcAppId).OfType<uint>()).Concat(ownedDlcs).Distinct();
            var linked = store.Accounts();
            var appIgnored = store.IsGameModeIgnored(appId);
            var playing = false;
            var blocking = false;
            foreach (var a in linked)
            {
                if (a.TokenInvalid) continue;
                var st = accounts.StateOf(a.Id);
                if (st.State != Connection.Connected || st.PlayingApp != appId) continue;
                playing = true;
                if (!a.IgnoreGameMode && !appIgnored) blocking = true;
            }
            var branch = app.Branches.FirstOrDefault(b => b.Name == settings.Branch);
            return new
            {
                Game = Summary(snap, app, row, loader, store.LastPlayed(), reqs.Where(r => r.Status is "pending" or "approved").ToList(), me, playing, appIgnored, blocking),
                Depots = sel.Select(d => new
                {
                    d.DepotId,
                    Name = snap.App(d.AppId)?.Depots.FirstOrDefault(x => x.DepotId == d.DepotId)?.Name,
                    d.Language,
                    d.DlcAppId,
                    DlcName = d.DlcAppId is { } dl ? snap.App(dl)?.Name : null,
                    d.Shared,
                    d.Manifest.Download,
                    d.Manifest.Size,
                    Manifest = d.Manifest.Gid.ToString(),
                    d.Branch,
                }),
                Languages = DepotSelector.DepotLanguages(app),
                Branches = app.Branches.Select(b => new { b.Name, b.Description, b.PasswordRequired, b.BuildId, b.TimeUpdated }),
                BuildId = branch?.BuildId,
                Updated = branch?.TimeUpdated,
                Dlcs = dlcIds.Select(d => new
                {
                    AppId = d,
                    Name = snap.App(d)?.Name ?? $"DLC {d}",
                    Owned = ownedDlcs.Contains(d),
                    Selected = ownedDlcs.Contains(d) && (settings.Dlcs is null || settings.Dlcs.Contains(d)),
                    HasContent = app.Depots.Any(x => x.DlcAppId == d) || snap.App(d)?.Depots.Any(x => x.Manifests.Count > 0) == true,
                }).OrderByDescending(d => d.Owned).ThenBy(d => d.Name),
                Settings = settings,
                Override = SteamStore.OverrideOf(row),
                Requests = reqs.Where(r => me.IsAdmin || r.UserId == me.Id).Select(requests.View),
            };
        });

        admin.MapPut("/games/{id:long}/settings", async (long id, GameOverride body, SteamStore store, SteamLibrary library, SteamWatcher watcher, GameLoader loader,
            IPrefillQueue queue, ILogger<SteamWatcher> log, CancellationToken ct) =>
        {
            var appId = AppId(id);
            if (library.Current.App(appId) is null) throw ApiException.NotFound();
            if (body.UpdateMode is { } m && !UpdateModes.Valid(m)) throw ApiException.BadRequest("input_invalid");
            if (body.PlayedDays is < 1 or > 3650) throw ApiException.BadRequest("input_invalid");
            if (body.Languages?.Any(l => l is null) == true || body.Os?.Any(o => o is null) == true) throw ApiException.BadRequest("input_invalid");
            if (body.Os is { Count: 0 }) throw ApiException.BadRequest("steam_os_empty");
            var empty = body == new GameOverride();
            store.SetOverride(appId, empty ? null : body);
            // loading right now: it goes on with the new choice (a language taken out stops loading)
            if (queue.Cancel("steam", appId.ToString()) > 0)
            {
                var row = store.Game(appId);
                try
                {
                    await loader.LoadAsync(appId, row is { Follow: true } ? PrefillReason.Update : PrefillReason.Manual, null, ct);
                }
                catch (ApiException e) when (e.Code is "steam_offline" or "steam_no_engine" or "steam_manifest")
                {
                    log.LogInformation("App {App}: loading with the new choice postponed: {Code}", appId, e.Code);
                }
                return Results.NoContent();
            }
            // other languages or DLC count as a new version: the rule of the game decides about loading
            await watcher.ReconcileAsync(appId, ct);
            return Results.NoContent();
        });

        g.MapPost("/games/{id:long}/check", async (long id, GameLoader loader, CancellationToken ct) => (await loader.CheckAsync(AppId(id), ct)).State);
        g.MapGet("/games/{id:long}/preview", (long id, GameLoader loader, CancellationToken ct) => loader.PreviewAsync(AppId(id), ct));

        admin.MapPost("/games/{id:long}/load", async (long id, LoadInput req, HttpContext ctx, SteamStore store, GameLoader loader, CancellationToken ct) =>
        {
            var appId = AppId(id);
            if (req.Follow) store.SetFollow(appId, true);
            try
            {
                var job = await loader.LoadAsync(appId, req.Follow ? PrefillReason.Install : PrefillReason.Manual, ctx.Account()!.Id, ct);
                return new { Job = job, Later = false };
            }
            catch (ApiException e) when (req.Follow && e.Code is "steam_offline" or "steam_no_engine")
            {
                // followed now; the watcher loads it as soon as Steam (or the engine) is there
                return new { Job = (long?)null, Later = true };
            }
        });

        admin.MapPut("/games/{id:long}/follow", async (long id, FollowInput req, SteamStore store, SteamWatcher watcher, IPrefillQueue queue, CancellationToken ct) =>
        {
            var appId = AppId(id);
            if (req.Follow)
            {
                store.SetFollow(appId, true);
                await watcher.ReconcileAsync(appId, ct);
                return new { Cancelled = 0 };
            }
            // no longer kept: what is still queued for it stops, and following it again loads it anew
            store.Unfollowed(appId);
            return new { Cancelled = queue.Cancel("steam", appId.ToString()) };
        });

        admin.MapPost("/games/{id:long}/dismiss", (long id, SteamStore store) =>
        {
            store.SetMark(AppId(id), "dismissed");
            return Results.NoContent();
        });

        // an update waiting in "ask" mode: load it, or skip this version
        admin.MapPost("/games/{id:long}/pending", async (long id, SteamStore store, GameLoader loader, CancellationToken ct) =>
        {
            var job = await loader.LoadAsync(AppId(id), PrefillReason.Update, null, ct);
            return new { Job = job };
        });
        admin.MapDelete("/games/{id:long}/pending", (long id, SteamStore store) =>
        {
            var appId = AppId(id);
            var row = store.Game(appId);
            if (SteamStore.PendingOf(row) is { } p) store.SkipUpdate(appId, p.Manifests);
            return Results.NoContent();
        });

        // ------------------------------------------------------------ requests
        g.MapPost("/games/{id:long}/request", async (long id, HttpContext ctx, SteamRequests requests, CancellationToken ct) =>
            requests.View(await requests.RequestAsync(ctx.Account()!, AppId(id), ct)));

        g.MapGet("/requests", (HttpContext ctx, SteamStore store, SteamRequests requests) =>
        {
            var me = ctx.Account()!;
            return store.Requests().Where(r => me.IsAdmin || r.UserId == me.Id).Select(requests.View);
        });

        g.MapDelete("/requests/{id:long}", (long id, HttpContext ctx, SteamStore store) =>
        {
            var me = ctx.Account()!;
            var r = store.Request(id) ?? throw ApiException.NotFound();
            if (r.UserId != me.Id && !me.IsAdmin) throw ApiException.Forbidden();
            store.DeleteRequest(id);
            return Results.NoContent();
        });

        admin.MapPost("/requests/{id:long}/approve", async (long id, HttpContext ctx, SteamRequests requests, CancellationToken ct) =>
        {
            await requests.ApproveAsync(id, ctx.Account()!.Id, ct);
            return Results.NoContent();
        });
        admin.MapPost("/requests/{id:long}/deny", (long id, HttpContext ctx, SteamRequests requests) =>
        {
            requests.Deny(id, ctx.Account()!.Id);
            return Results.NoContent();
        });

        // ------------------------------------------------------------ settings
        admin.MapGet("/settings", (SteamStore store, SteamRequests requests, UserStore users, CdnRanking cdn) =>
        {
            var quotas = store.Quotas();
            return new
            {
                Defaults = store.Defaults(),
                Users = users.List().Select(u => new { u.Id, u.DisplayName, u.IsAdmin, Quota = quotas.TryGetValue(u.Id, out var q) ? q : (long?)null, Used = requests.UsedBy(u.Id) }),
                Cdn = cdn.Current,
            };
        });

        admin.MapPut("/settings", (SteamDefaults body, SteamStore store, SteamWatcher watcher) =>
        {
            if (!UpdateModes.Valid(body.UpdateMode) || body.PlayedDays is < 1 or > 3650 || body.DefaultQuota < 0) throw ApiException.BadRequest("input_invalid");
            if (body.Languages is null || body.Languages.Any(l => l is null) || body.Os is null || body.Os.Any(o => o is null))
                throw ApiException.BadRequest("input_invalid");
            var os = body.Os.Select(o => o.Trim().ToLowerInvariant()).Where(o => o.Length > 0).Distinct().ToList();
            if (os.Count == 0) throw ApiException.BadRequest("steam_os_empty");
            store.SetDefaults(body with
            {
                Languages = body.Languages.Select(l => l.Trim().ToLowerInvariant()).Where(l => l.Length > 0).Distinct().ToList(),
                Os = os,
            });
            watcher.SweepSoon();
            return store.Defaults();
        });

        admin.MapPut("/quotas/{userId:long}", (long userId, QuotaInput req, SteamStore store, UserStore users) =>
        {
            if (users.Get(userId) is null) throw ApiException.NotFound();
            if (req.MaxBytes is < 0) throw ApiException.BadRequest("input_invalid");
            store.SetQuota(userId, req.MaxBytes);
            return Results.NoContent();
        });

        admin.MapPost("/cdn/measure", async (SteamAccounts accounts, CdnRanking cdn, CancellationToken ct) =>
            await cdn.MeasureAsync(accounts.SessionFor() ?? throw ApiException.Conflict("steam_offline"), ct));
    }

    internal static uint AppId(long id) =>
        id is > 0 and <= uint.MaxValue ? (uint)id : throw ApiException.NotFound();

    private static SteamAccount Mine(HttpContext ctx, SteamStore store, long id)
    {
        var me = ctx.Account()!;
        var a = store.Account(id) ?? throw ApiException.NotFound();
        if (a.UserId != me.Id && !me.IsAdmin) throw ApiException.Forbidden();
        return a;
    }

    private static object Summary(SteamLibrary.Snapshot snap, AppInfo app, GameRow? row, GameLoader loader, IReadOnlyDictionary<uint, long> played,
        List<RequestRow>? reqs, User me, bool playing, bool ignoreGameMode, bool blocking)
    {
        var state = loader.StateOf(app, row);
        var pending = SteamStore.PendingOf(row);
        return new
        {
            app.AppId,
            app.Name,
            app.HeaderImage,
            app.Capsule,
            Owners = snap.OwnersOf(app.AppId).Select(o => new { o.UserId, o.Name, o.Family }),
            Follow = row?.Follow ?? false,
            Mark = row?.Mark is { Length: > 0 } m && !(row?.Follow ?? false) ? m : null,
            Size = state.Total,
            Cached = state.Cached,
            state.Exact,
            state.Complete,
            Pending = pending is null ? null : new { pending.Bytes, pending.DetectedAt, pending.Reason },
            LastPlayed = played.TryGetValue(app.AppId, out var lp) ? lp : (long?)null,
            Playing = playing,
            Blocking = blocking,
            IgnoreGameMode = ignoreGameMode,
            Preload = app.Preloadable,
            Requested = reqs is { Count: > 0 } ? new { Mine = reqs.Any(r => r.UserId == me.Id), Pending = reqs.Count(r => r.Status == "pending"), Approved = reqs.Any(r => r.Status == "approved") } : null,
            app.ReleaseDate,
        };
    }
}

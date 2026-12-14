using Gamestash.Auth;
using Gamestash.Data;
using Gamestash.Platforms;
using Gamestash.Prefill;
using Gamestash.Users;
using Gamestash.Web;

namespace Gamestash.Epic;

/// <summary>Step 6: Epic Games Store accounts and games (the shared part is in Platforms/).</summary>
public static class EpicFeature
{
    /// <summary>This feature's schema changes; ids start with "epic-".</summary>
    public static readonly Migration[] Migrations =
    [
        new("epic-001", """
        CREATE TABLE epic_accounts (
            id              INTEGER PRIMARY KEY,
            user_id         INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            account_id      TEXT    NOT NULL UNIQUE,
            display_name    TEXT    NOT NULL,
            token           TEXT    NOT NULL,
            refresh_expires INTEGER,
            token_invalid   INTEGER NOT NULL DEFAULT 0,
            created_at      INTEGER NOT NULL,
            synced_at       INTEGER
        );
        CREATE TABLE epic_playtime (
            account_id INTEGER NOT NULL REFERENCES epic_accounts(id) ON DELETE CASCADE,
            app_name   TEXT    NOT NULL,
            seconds    INTEGER NOT NULL,
            changed_at INTEGER,
            PRIMARY KEY (account_id, app_name)
        ) WITHOUT ROWID;
        CREATE TABLE epic_items (
            catalog_item_id TEXT    PRIMARY KEY,
            title           TEXT    NOT NULL,
            image_tall      TEXT,
            image_wide      TEXT,
            main_game       TEXT,
            fetched_at      INTEGER NOT NULL
        );
        """),
    ];

    public static IServiceCollection AddEpic(this IServiceCollection services)
    {
        services.AddSingleton<EpicApi>();
        services.AddSingleton<EpicSdl>();
        services.AddSingleton<EpicAccounts>();
        services.AddSingleton<IUserCleanup, EpicUserCleanup>();
        services.AddPlatform<EpicPlatform>(EpicPlatform.Key);
        services.AddSingleton<IUrlSigner>(sp => sp.GetRequiredService<EpicPlatform>());
        services.AddSingleton<ICdnHostPool>(sp => sp.GetRequiredService<EpicPlatform>());
        return services;
    }

    public sealed record LinkInput(string? Code);

    public static IEndpointRouteBuilder MapEpic(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/epic").RequireAccount();

        g.MapGet("/login", () => new { Url = EpicApi.LoginUrl });

        g.MapGet("/accounts", (HttpContext ctx, EpicAccounts accounts, PlatformStore store, UserStore users) =>
        {
            var me = ctx.Account()!;
            var games = store.Games(EpicPlatform.Key).Where(x => !x.Gone).SelectMany(x => PlatformStore.OwnersOf(x)).GroupBy(x => x).ToDictionary(x => x.Key, x => x.Count());
            return accounts.All().Where(a => me.IsAdmin || a.UserId == me.Id).Select(a => new
            {
                a.Id,
                a.UserId,
                UserName = users.Get(a.UserId)?.DisplayName,
                Mine = a.UserId == me.Id,
                a.DisplayName,
                State = a.TokenInvalid ? "signin" : "ok",
                a.SyncedAt,
                Games = games.GetValueOrDefault(a.DisplayName),
            });
        });

        g.MapPost("/accounts", async (LinkInput req, HttpContext ctx, EpicAccounts accounts, PlatformLoader loader, PlatformWatcher watcher, CancellationToken ct) =>
        {
            var a = await accounts.LinkAsync(ctx.Account()!.Id, req.Code, ct);
            await watcher.SyncAsync(loader.Platform(EpicPlatform.Key), ct);
            return new { a.Id, a.DisplayName };
        });

        g.MapDelete("/accounts/{id:long}", async (long id, HttpContext ctx, EpicAccounts accounts, PlatformLoader loader, PlatformWatcher watcher, CancellationToken ct) =>
        {
            var me = ctx.Account()!;
            var a = accounts.Get(id) ?? throw ApiException.NotFound();
            if (a.UserId != me.Id && !me.IsAdmin) throw ApiException.NotFound();
            accounts.Unlink(id);
            await watcher.SyncAsync(loader.Platform(EpicPlatform.Key), ct);
            return Results.NoContent();
        });
        return app;
    }
}

internal sealed class EpicUserCleanup(EpicAccounts accounts, PlatformWatcher watcher) : IUserCleanup
{
    public Task UserDeletedAsync(long userId)
    {
        accounts.ForgetDeleted();
        watcher.Poke(EpicPlatform.Key);
        return Task.CompletedTask;
    }
}

using Gamestash.Auth;
using Gamestash.Data;
using Gamestash.Platforms;
using Gamestash.Prefill;
using Gamestash.Users;
using Gamestash.Web;

namespace Gamestash.Ubisoft;

/// <summary>Ubisoft Connect accounts and games (the shared part is in Platforms/).</summary>
public static class UbisoftFeature
{
    /// <summary>This feature's schema changes; ids start with "ubisoft-".</summary>
    public static readonly Migration[] Migrations =
    [
        new("ubisoft-001", """
        CREATE TABLE ubisoft_accounts (
            id            INTEGER PRIMARY KEY,
            user_id       INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            profile_id    TEXT    NOT NULL UNIQUE,
            display_name  TEXT    NOT NULL,
            token         TEXT    NOT NULL,
            token_invalid INTEGER NOT NULL DEFAULT 0,
            created_at    INTEGER NOT NULL,
            synced_at     INTEGER
        );
        UPDATE cache_objects SET grp = substr(uri, 1, 18 + instr(substr(uri, 20), '/'))
        WHERE service = 'uplay' AND uri LIKE '/uplaypc/downloads/%/%' AND instr(substr(uri, 20), '/') > 1;
        """),
    ];

    public static IServiceCollection AddUbisoft(this IServiceCollection services)
    {
        services.AddSingleton<UbisoftApi>();
        services.AddSingleton<UbisoftAccounts>();
        services.AddSingleton<IUserCleanup, UbisoftUserCleanup>();
        services.AddPlatform<UbisoftPlatform>(UbisoftPlatform.Key);
        services.AddSingleton<IUrlSigner>(sp => sp.GetRequiredService<UbisoftPlatform>());
        return services;
    }

    public sealed record LinkInput(string? Email, string? Password);
    public sealed record ConfirmInput(string? Pending, string? Code);

    public static IEndpointRouteBuilder MapUbisoft(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/ubisoft").RequireAccount();

        g.MapGet("/accounts", (HttpContext ctx, UbisoftAccounts accounts, PlatformStore store, UserStore users) =>
        {
            var me = ctx.Account()!;
            var games = store.Games(UbisoftPlatform.Key).Where(x => !x.Gone).SelectMany(x => PlatformStore.OwnersOf(x)).GroupBy(x => x).ToDictionary(x => x.Key, x => x.Count());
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

        // e-mail and password; answers with the account, or with "pending" when Ubisoft wants a code
        g.MapPost("/accounts", async (LinkInput req, HttpContext ctx, UbisoftAccounts accounts, PlatformLoader loader, PlatformWatcher watcher, CancellationToken ct) =>
        {
            var r = await accounts.LinkAsync(ctx.Account()!.Id, req.Email, req.Password, ct);
            if (r.Account is not { } a) return Results.Ok(new { r.Pending });
            await watcher.SyncAsync(loader.Platform(UbisoftPlatform.Key), ct);
            return Results.Ok(new { a.Id, a.DisplayName });
        });

        g.MapPost("/accounts/confirm", async (ConfirmInput req, HttpContext ctx, UbisoftAccounts accounts, PlatformLoader loader, PlatformWatcher watcher, CancellationToken ct) =>
        {
            var a = await accounts.ConfirmAsync(ctx.Account()!.Id, req.Pending, req.Code, ct);
            await watcher.SyncAsync(loader.Platform(UbisoftPlatform.Key), ct);
            return new { a.Id, a.DisplayName };
        });

        g.MapDelete("/accounts/{id:long}", async (long id, HttpContext ctx, UbisoftAccounts accounts, PlatformLoader loader, PlatformWatcher watcher, CancellationToken ct) =>
        {
            var me = ctx.Account()!;
            var a = accounts.Get(id) ?? throw ApiException.NotFound();
            if (a.UserId != me.Id && !me.IsAdmin) throw ApiException.NotFound();
            accounts.Unlink(id);
            await watcher.SyncAsync(loader.Platform(UbisoftPlatform.Key), ct);
            return Results.NoContent();
        });
        return app;
    }
}

internal sealed class UbisoftUserCleanup(UbisoftAccounts accounts, PlatformWatcher watcher) : IUserCleanup
{
    public Task UserDeletedAsync(long userId)
    {
        accounts.ForgetDeleted(userId);
        watcher.Poke(UbisoftPlatform.Key);
        return Task.CompletedTask;
    }
}

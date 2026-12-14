using Gamestash.Auth;
using Gamestash.Platforms;
using Gamestash.Prefill;
using Gamestash.Web;

namespace Gamestash.Blizzard;

/// <summary>Step 6: Battle.net games, all known ones listed, others added by the admin (the shared part is in Platforms/).</summary>
public static class BlizzardFeature
{
    public static IServiceCollection AddBlizzard(this IServiceCollection services)
    {
        services.AddPlatform<BlizzardPlatform>(BlizzardPlatform.Key);
        services.AddSingleton<ICdnHostPool>(sp => sp.GetRequiredService<BlizzardPlatform>());
        return services;
    }

    public sealed record ProductInput(string? Code);

    public static IEndpointRouteBuilder MapBlizzard(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/blizzard").RequireAccount();
        var admin = app.MapGroup("/api/blizzard").RequireAccount(admin: true);

        // the games added by product code (the known ones are always listed)
        g.MapGet("/products", (BlizzardPlatform platform) =>
            platform.Products().Select(c => new { Code = c, Name = BlizzardPlatform.NameOf(c) }));

        admin.MapPost("/products", async (ProductInput req, BlizzardPlatform platform, PlatformStore store, PlatformWatcher watcher, CancellationToken ct) =>
        {
            var code = req.Code?.Trim().ToLowerInvariant();
            if (!BlizzardPlatform.ValidCode(code)) throw ApiException.BadRequest("input_invalid");
            if (BlizzardPlatform.IsKnown(code!)) return Results.NoContent();
            platform.SetProducts([.. platform.Products(), code!]);
            store.Ensure(BlizzardPlatform.Key, new PlatformTitle(code!, BlizzardPlatform.NameOf(code!), null, null, "", [], null));
            await watcher.SyncAsync(platform, ct);
            if (watcher.StatusOf(BlizzardPlatform.Key).Error is { } err)
            {
                // the version server doesn't know it: take it out again
                platform.SetProducts(platform.Products().Where(c => c != code));
                if (store.Game(BlizzardPlatform.Key, code!) is { Follow: false }) store.Remove(BlizzardPlatform.Key, code!);
                await watcher.SyncAsync(platform, ct);
                throw ApiException.BadRequest(err == "unreachable" ? "blizzard_unknown" : err);
            }
            return Results.NoContent();
        });

        admin.MapDelete("/products/{code}", async (string code, BlizzardPlatform platform, PlatformStore store, PlatformWatcher watcher, CancellationToken ct) =>
        {
            code = code.Trim().ToLowerInvariant();
            if (BlizzardPlatform.IsKnown(code)) throw ApiException.BadRequest("blizzard_known");
            platform.SetProducts(platform.Products().Where(c => c != code));
            store.SetFollow(BlizzardPlatform.Key, code, false);
            await watcher.SyncAsync(platform, ct);
            return Results.NoContent();
        });
        return app;
    }
}

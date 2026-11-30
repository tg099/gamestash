using Gamestash.Auth;
using Gamestash.Platforms;
using Gamestash.Web;

namespace Gamestash.Blizzard;

/// <summary>Step 6: Battle.net games, picked by the admin (the shared part is in Platforms/).</summary>
public static class BlizzardFeature
{
    public static IServiceCollection AddBlizzard(this IServiceCollection services)
    {
        services.AddPlatform<BlizzardPlatform>(BlizzardPlatform.Key);
        return services;
    }

    public sealed record ProductInput(string? Code);

    public static IEndpointRouteBuilder MapBlizzard(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/blizzard").RequireAccount();
        var admin = app.MapGroup("/api/blizzard").RequireAccount(admin: true);

        g.MapGet("/products", (BlizzardPlatform platform) =>
        {
            var added = platform.Products().ToHashSet();
            var known = BlizzardPlatform.Known.Select(p => new { p.Code, p.Name, Added = added.Contains(p.Code) }).ToList();
            var other = added.Where(c => BlizzardPlatform.Known.All(k => k.Code != c)).Select(c => new { Code = c, Name = c, Added = true });
            return known.Concat(other);
        });

        admin.MapPost("/products", async (ProductInput req, BlizzardPlatform platform, PlatformStore store, PlatformWatcher watcher, CancellationToken ct) =>
        {
            var code = req.Code?.Trim().ToLowerInvariant();
            if (!BlizzardPlatform.ValidCode(code)) throw ApiException.BadRequest("input_invalid");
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
            platform.SetProducts(platform.Products().Where(c => c != code));
            store.SetFollow(BlizzardPlatform.Key, code, false);
            await watcher.SyncAsync(platform, ct);
            return Results.NoContent();
        });
        return app;
    }
}

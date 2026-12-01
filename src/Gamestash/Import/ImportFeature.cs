using Gamestash.Auth;
using Gamestash.Data;

namespace Gamestash.Import;

/// <summary>Step 3: takes over an existing LanCache cache without copying it.</summary>
public static class ImportFeature
{
    /// <summary>This feature's schema changes, applied in order; ids start with "import-".</summary>
    public static readonly Migration[] Migrations =
    [
        // The proxy now keys hosts on the cache-domains list by their platform, as LanCache does (its maps
        // turn every listed host into the platform's name). Objects cached before that move to the new key;
        // where the same path was cached from two hosts of a platform, the second stays under its host and
        // ages out.
        new("import-001", """
        UPDATE OR IGNORE cache_objects SET ident = service WHERE service NOT IN ('steam', 'other') AND ident <> service;
        """),
    ];

    public static IServiceCollection AddImport(this IServiceCollection services)
    {
        services.AddSingleton(sp => ImportOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<LanCacheImporter>();
        services.AddHostedService(sp => sp.GetRequiredService<LanCacheImporter>());
        return services;
    }

    public static IEndpointRouteBuilder MapImport(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/import").RequireAccount(admin: true);
        g.MapGet("", (LanCacheImporter importer) => importer.Current());
        // only looks: counts what would be taken over, writes nothing
        g.MapPost("/check", (LanCacheImporter importer) =>
        {
            importer.Begin(import: false);
            return Results.Accepted(value: importer.Current());
        });
        g.MapPost("/start", (LanCacheImporter importer) =>
        {
            importer.Begin(import: true);
            return Results.Accepted(value: importer.Current());
        });
        g.MapPost("/cancel", (LanCacheImporter importer) =>
        {
            importer.Cancel();
            return importer.Current();
        });
        // the overview's checklist: "I have no LanCache" puts this step away for every admin
        app.MapSetupHints();
        return app;
    }
}

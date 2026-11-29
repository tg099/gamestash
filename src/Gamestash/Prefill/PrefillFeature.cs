using Gamestash.Data;

namespace Gamestash.Prefill;

/// <summary>Step 4: the engine that loads queued downloads into the cache (time windows, throttling, game mode, ETA).</summary>
public static class PrefillFeature
{
    /// <summary>This feature's schema changes, applied in order; ids start with "prefill-".</summary>
    public static readonly Migration[] Migrations = [];

    public static IServiceCollection AddPrefill(this IServiceCollection services) => services;

    public static IEndpointRouteBuilder MapPrefill(this IEndpointRouteBuilder app) => app;
}

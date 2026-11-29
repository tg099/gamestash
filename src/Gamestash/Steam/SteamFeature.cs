using Gamestash.Data;

namespace Gamestash.Steam;

/// <summary>Step 4: Steam accounts, library, per-game settings and update detection; builds prefill jobs.</summary>
public static class SteamFeature
{
    /// <summary>This feature's schema changes, applied in order; ids start with "steam-".</summary>
    public static readonly Migration[] Migrations = [];

    public static IServiceCollection AddSteam(this IServiceCollection services) => services;

    public static IEndpointRouteBuilder MapSteam(this IEndpointRouteBuilder app) => app;
}

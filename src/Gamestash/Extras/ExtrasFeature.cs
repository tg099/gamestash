using Gamestash.Data;

namespace Gamestash.Extras;

/// <summary>Step 7: notifications, Home Assistant (MQTT), DNS check, year in review.</summary>
public static class ExtrasFeature
{
    /// <summary>This feature's schema changes, applied in order; ids start with "extras-".</summary>
    public static readonly Migration[] Migrations = [];

    public static IServiceCollection AddExtras(this IServiceCollection services) => services;

    public static IEndpointRouteBuilder MapExtras(this IEndpointRouteBuilder app) => app;
}

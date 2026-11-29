using Gamestash.Data;

namespace Gamestash.Import;

/// <summary>Step 3: takes over an existing LanCache cache without copying it.</summary>
public static class ImportFeature
{
    /// <summary>This feature's schema changes, applied in order; ids start with "import-".</summary>
    public static readonly Migration[] Migrations = [];

    public static IServiceCollection AddImport(this IServiceCollection services) => services;

    public static IEndpointRouteBuilder MapImport(this IEndpointRouteBuilder app) => app;
}

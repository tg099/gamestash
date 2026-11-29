using Gamestash.Data;

namespace Gamestash.Manage;

/// <summary>Step 5: managing what is stored (deleting, clean-up suggestions, speed test).</summary>
public static class ManageFeature
{
    /// <summary>This feature's schema changes, applied in order; ids start with "manage-".</summary>
    public static readonly Migration[] Migrations = [];

    public static IServiceCollection AddManage(this IServiceCollection services) => services;

    public static IEndpointRouteBuilder MapManage(this IEndpointRouteBuilder app) => app;
}

using Gamestash.Platforms;

namespace Gamestash.Riot;

/// <summary>League of Legends, kept on the newest version (the shared part is in Platforms/).</summary>
public static class RiotFeature
{
    public static IServiceCollection AddRiot(this IServiceCollection services)
    {
        services.AddPlatform<RiotPlatform>(RiotPlatform.Key);
        return services;
    }
}

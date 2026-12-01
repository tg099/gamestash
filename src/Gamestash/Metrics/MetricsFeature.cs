using System.Security.Cryptography;
using System.Text;

namespace Gamestash.Metrics;

/// <summary>Prometheus metrics at GET /metrics on the web port, off unless GAMESTASH_METRICS=true.</summary>
public static class MetricsFeature
{
    public static IServiceCollection AddPrometheus(this IServiceCollection services)
    {
        services.AddSingleton(sp => MetricsOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<MetricsCollector>();
        return services;
    }

    public static IEndpointRouteBuilder MapPrometheus(this IEndpointRouteBuilder app)
    {
        // always mapped: switched off it answers 404 itself instead of the web UI's index.html
        app.MapMethods("/metrics", [HttpMethods.Get, HttpMethods.Head], (HttpContext ctx, MetricsOptions options, MetricsCollector collector) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!options.Enabled)
                return Results.Text("Metrics are off. Set GAMESTASH_METRICS=true to switch them on.\n", "text/plain", Encoding.UTF8, StatusCodes.Status404NotFound);
            if (options.Token is { } token && !Authorized(ctx.Request.Headers.Authorization.ToString(), token))
            {
                ctx.Response.Headers.WWWAuthenticate = "Bearer realm=\"gamestash\"";
                return Results.Text("Bearer token missing or wrong.\n", "text/plain", Encoding.UTF8, StatusCodes.Status401Unauthorized);
            }
            return Results.Text(collector.Collect(), Exposition.ContentType);
        });
        return app;
    }

    internal static bool Authorized(string header, string token)
    {
        const string scheme = "Bearer ";
        if (!header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return false;
        // compared in constant time, so the answer time says nothing about how much of the token was right
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(header[scheme.Length..].Trim()));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }
}

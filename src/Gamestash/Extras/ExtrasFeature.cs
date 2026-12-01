using Gamestash.Data;
using Gamestash.Extras.Dns;
using Gamestash.Extras.HomeAssistant;
using Gamestash.Extras.Notify;
using Gamestash.Extras.Review;
using Gamestash.Notify;

namespace Gamestash.Extras;

/// <summary>Step 7: notifications, Home Assistant (MQTT), DNS check, year in review.</summary>
public static class ExtrasFeature
{
    /// <summary>This feature's schema changes, applied in order; ids start with "extras-". Settings live in the settings table.</summary>
    public static readonly Migration[] Migrations = [];

    public static IServiceCollection AddExtras(this IServiceCollection services)
    {
        // the language notices and Home Assistant names are written in
        services.AddSingleton<Texts.ServerLanguage>();

        // notifications: the real INotifier (Program.cs only adds the do-nothing one if none is registered)
        services.AddSingleton<Notifier>();
        services.AddSingleton<INotifier>(sp => sp.GetRequiredService<Notifier>());
        services.AddHostedService(sp => sp.GetRequiredService<Notifier>());
        // no request logging: Telegram and Discord carry their secrets in the URL
        services.AddHttpClient(Notifier.ClientName, (sp, c) =>
        {
            c.Timeout = TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd($"Gamestash/{sp.GetRequiredService<GamestashConfig>().Version}");
        }).RemoveAllLoggers();

        // Home Assistant over MQTT
        services.AddSingleton<IHaReadings, LiveReadings>();
        services.AddSingleton<Func<IMqttConnection>>(_ => () => new MqttNetConnection());
        services.AddSingleton<HaBridge>();
        services.AddHostedService(sp => sp.GetRequiredService<HaBridge>());

        // DNS check; the Technitium API token travels in the query string, so no request logging either
        services.AddSingleton<IDnsProbe, DnsClientProbe>();
        services.AddSingleton<DnsCheck>();
        services.AddHttpClient(DnsCheck.ClientName, c => c.Timeout = TimeSpan.FromSeconds(10)).RemoveAllLoggers();
        return services;
    }

    public static IEndpointRouteBuilder MapExtras(this IEndpointRouteBuilder app)
    {
        app.MapNotify();
        app.MapHomeAssistant();
        app.MapDnsCheck();
        app.MapReview();
        return app;
    }
}

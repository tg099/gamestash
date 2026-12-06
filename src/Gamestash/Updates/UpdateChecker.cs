using System.Text.Json.Serialization;
using Gamestash.Auth;
using Gamestash.Data;
using Gamestash.Notify;

namespace Gamestash.Updates;

/// <summary>
/// Is there a newer Gamestash? Asks GitHub for the latest release twice a day and tells admins in the UI.
/// Nothing is installed automatically: Unraid pulls the new image.
/// </summary>
public sealed class UpdateChecker(GamestashConfig config, Settings settings, IHttpClientFactory http, TimeProvider time, INotifier notifier, ILogger<UpdateChecker> log)
    : BackgroundService
{
    private const string Key = "update.last";
    private static readonly TimeSpan Every = TimeSpan.FromHours(12);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public sealed record Last(string? Latest, string? Url, long CheckedAt, string? Error);

    public sealed record State(bool Enabled, string Current, string? Latest, string? Url, long? CheckedAt, string? Error, bool Available);

    private sealed record Release(
        [property: JsonPropertyName("tag_name")] string? TagName,
        [property: JsonPropertyName("html_url")] string? HtmlUrl);

    /// <summary>Only release builds look for updates; a development build ("dev") has nothing to compare.</summary>
    public bool Enabled => config.UpdateCheck && SemVer.TryParse(config.Version, out _);

    public State Current()
    {
        var last = settings.Get<Last>(Key);
        var available = last?.Latest is { } latest
            && SemVer.TryParse(latest, out var l) && SemVer.TryParse(config.Version, out var c) && l > c;
        return new State(Enabled, config.Version, last?.Latest, last?.Url, last?.CheckedAt, last?.Error, available);
    }

    public async Task<State> CheckAsync(CancellationToken ct)
    {
        if (!Enabled) return Current();
        await _gate.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow().ToUnixTimeSeconds();
            try
            {
                var client = http.CreateClient(nameof(UpdateChecker));
                var release = await client.GetFromJsonAsync<Release>($"https://api.github.com/repos/{config.UpdateRepo}/releases/latest", ct);
                var tag = release?.TagName?.TrimStart('v', 'V');
                var seen = settings.Get<Last>(Key)?.Latest;
                settings.Set(Key, new Last(tag, release?.HtmlUrl, now, null));
                // told once, when a newer release shows up for the first time
                if (tag is not null && tag != seen && SemVer.TryParse(tag, out var l) && SemVer.TryParse(config.Version, out var c) && l > c)
                    notifier.Notify(NoticeKind.NewVersion, t => t.NewVersion(tag, config.Version));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or NotSupportedException)
            {
                // NotSupportedException: an answer that isn't JSON at all (a captive portal's page)
                if (ct.IsCancellationRequested) throw;
                log.LogInformation("Update check failed: {Message}", e.Message);
                var prev = settings.Get<Last>(Key);
                settings.Set(Key, new Last(prev?.Latest, prev?.Url, now, e.Message));
            }
            return Current();
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) return;
        // let the server come up first
        await Task.Delay(TimeSpan.FromSeconds(30), time, stoppingToken);
        using var timer = new PeriodicTimer(Every, time);
        do
        {
            try
            {
                await CheckAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // GitHub answering something odd, the database busy: asked again next time
                log.LogInformation("Update check failed: {Message}", e.Message);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/update").RequireAccount(admin: true);
        g.MapGet("", (UpdateChecker u) => u.Current());
        g.MapPost("/check", (UpdateChecker u, CancellationToken ct) => u.CheckAsync(ct));
    }
}

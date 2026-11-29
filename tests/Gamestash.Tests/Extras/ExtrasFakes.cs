using System.Collections.Concurrent;
using System.Net;
using Gamestash.Data;
using Microsoft.Extensions.Configuration;

namespace Gamestash.Tests.Extras;

/// <summary>A clock the test moves by hand (timers still run in real time).</summary>
internal sealed class TestTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

/// <summary>Answers HTTP requests from a function and remembers what was sent.</summary>
internal sealed class FakeHttp(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler, IHttpClientFactory
{
    public sealed record Sent(HttpMethod Method, Uri Uri, string? Authorization, string Body);

    public ConcurrentQueue<Sent> Requests { get; } = new();

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        Requests.Enqueue(new Sent(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
        return answer(request, body);
    }

    public static HttpResponseMessage Ok(string body = "{}") => new(HttpStatusCode.OK) { Content = new StringContent(body) };
}

/// <summary>A data folder with a migrated database, deleted afterwards.</summary>
internal sealed class TempData : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));

    public TempData()
    {
        Config = GamestashConfig.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GAMESTASH_DATA_DIR"] = Dir,
            ["GAMESTASH_CACHE_DIR"] = Path.Combine(Dir, "cache"),
            ["GAMESTASH_VERSION"] = "1.4.0",
        }).Build());
        Db = new Db(Config);
        Db.Migrate();
        Settings = new Settings(Db);
    }

    public GamestashConfig Config { get; }
    public Db Db { get; }
    public Settings Settings { get; }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
    }
}

internal static class Wait
{
    public static async Task Until(Func<bool> condition, int ms = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not met in time");
            await Task.Delay(10);
        }
    }
}

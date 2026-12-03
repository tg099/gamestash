using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Gamestash.Tests;

/// <summary>A Gamestash with its own empty data folder per test class.</summary>
public sealed class AppFactory(IReadOnlyDictionary<string, string>? settings = null) : WebApplicationFactory<Program>
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "gamestash-tests", Guid.NewGuid().ToString("N"));

    public string DataDir => _dataDir;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("GAMESTASH_DATA_DIR", _dataDir);
        builder.UseSetting("GAMESTASH_WEB_DIR", Path.Combine(_dataDir, "no-web"));
        builder.UseSetting("GAMESTASH_UPDATE_CHECK", "false");
        foreach (var (k, v) in settings ?? new Dictionary<string, string>()) builder.UseSetting(k, v);
    }

    /// <summary>A browser-like client: keeps cookies and sends the CSRF header.</summary>
    public HttpClient Browser()
    {
        var c = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        c.DefaultRequestHeaders.Add("X-Gamestash", "1");
        return c;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { }
    }
}

internal static class Http
{
    public static async Task<JsonElement> Json(this HttpResponseMessage res, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == expected, $"expected {(int)expected}, got {(int)res.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    public static async Task<string> Error(this HttpResponseMessage res, HttpStatusCode expected)
    {
        var json = await res.Json(expected);
        return json.GetProperty("error").GetString()!;
    }

    public static Task<HttpResponseMessage> Post(this HttpClient c, string url, object? body = null) =>
        c.PostAsJsonAsync(url, body ?? new { });

    public static Task<HttpResponseMessage> Put(this HttpClient c, string url, object body) => c.PutAsJsonAsync(url, body);
}

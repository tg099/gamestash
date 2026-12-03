using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Gamestash.Proxy;

/// <summary>
/// "Does this PC reach Gamestash through its DNS?": the web UI has the browser load
/// http://lancache.steamcontent.com/__gamestash/pc-check/{nonce}. The PC resolves that name as Steam
/// would; only if its DNS answers with Gamestash does the request arrive here, and it is noted.
/// </summary>
public sealed class PcCheck(TimeProvider time)
{
    public const string Prefix = "/__gamestash/pc-check";
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, Entry> _open = new();

    public sealed record Entry(long CreatedAt, string? Client = null, long? SeenAt = null);

    public string Create()
    {
        var now = time.GetUtcNow();
        foreach (var (k, e) in _open)
            if (now.ToUnixTimeSeconds() - e.CreatedAt > Keep.TotalSeconds) _open.TryRemove(k, out _);
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        _open[nonce] = new Entry(now.ToUnixTimeSeconds());
        return nonce;
    }

    public Entry? Get(string nonce) => _open.TryGetValue(nonce, out var e) ? e : null;

    /// <summary>A request arrived on the cache port; true when it belonged to a check.</summary>
    public bool Hit(string nonce, string client)
    {
        if (!_open.TryGetValue(nonce, out var e)) return false;
        _open[nonce] = e with { Client = client, SeenAt = time.GetUtcNow().ToUnixTimeSeconds() };
        return true;
    }

    public static async Task AnswerAsync(HttpContext ctx, bool known)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        // loaded as an image from the web UI; opened as a page in a tab it says what it found
        if (!ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.ContentType = "image/gif";
            await ctx.Response.Body.WriteAsync(Gif);
            return;
        }
        ctx.Response.ContentType = "text/html; charset=utf-8";
        var de = ctx.Request.Headers.AcceptLanguage.ToString().StartsWith("de", StringComparison.OrdinalIgnoreCase);
        var text = (known, de) switch
        {
            (true, true) => "Dieser PC erreicht Gamestash über seinen DNS. Du kannst diesen Tab schließen.",
            (true, false) => "This PC reaches Gamestash through its DNS. You can close this tab.",
            (false, true) => "Dieser PC erreicht Gamestash über seinen DNS. Der Test war aber schon abgelaufen, starte ihn in Gamestash neu.",
            (false, false) => "This PC reaches Gamestash through its DNS. The test had expired, though: start it again in Gamestash.",
        };
        await ctx.Response.WriteAsync($"<!doctype html><meta name=viewport content=\"width=device-width\"><title>Gamestash</title><body style=\"font:17px system-ui;margin:3em auto;max-width:32em;padding:0 1em\"><p style=\"font-size:40px;margin:0\">✓</p><p>{text}</p>");
    }

    // a transparent 1×1 GIF
    private static readonly byte[] Gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
}

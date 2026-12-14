using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Gamestash.Platforms;

namespace Gamestash.Epic;

/// <summary>An app the account may install: what Epic's launcher lists under "assets".</summary>
public sealed record EpicAsset(string AppName, string BuildVersion, string CatalogItemId, string Namespace);

/// <summary>Catalog details of an item: name, art, and the base game for a DLC.</summary>
public sealed record EpicItem(string Id, string Title, string? Tall, string? Wide, string? MainGameId);

/// <summary>Where a build's manifest is: one URL per CDN, each with its signed query.</summary>
public sealed record EpicManifestUrl(string Host, string Path, string Query);

/// <summary>A token answer of Epic's account service.</summary>
public sealed record EpicToken(string AccessToken, DateTimeOffset ExpiresAt, string RefreshToken, DateTimeOffset? RefreshExpiresAt, string AccountId, string DisplayName);

public sealed class EpicApiException(string message, HttpStatusCode status, string? code) : HttpRequestException(message, null, status)
{
    /// <summary>Epic's errorCode, e.g. "errors.com.epicgames.account.oauth.authorization_code_not_found"</summary>
    public string? Code { get; } = code;
}

/// <summary>
/// The Epic Games services the launcher uses, with the launcher's public client (as legendary and the
/// Heroic launcher do). Only reading: sign-in, the assets an account owns, catalog details, play time,
/// and where a build's manifest is.
/// </summary>
public sealed class EpicApi(IHttpClientFactory http)
{
    public const string ClientId = "34a02cf8f4414e29b15921876da36f9a";
    private const string ClientSecret = "daafbccc737745039dffe53d94fc76cf";
    public const string UserAgent = "UELauncher/17.0.1-37584233+++Portal+Release-Live Windows/10.0.19045.1.256.64bit";
    private const string Account = "https://account-public-service-prod03.ol.epicgames.com";
    private const string Launcher = "https://launcher-public-service-prod06.ol.epicgames.com";
    private const string Catalog = "https://catalog-public-service-prod06.ol.epicgames.com";
    private const string Library = "https://library-service.live.use1a.on.epicgames.com";

    /// <summary>Where a person signs in; the page then shows the code to paste into Gamestash.</summary>
    public static string LoginUrl =>
        "https://www.epicgames.com/id/login?redirectUrl=" +
        Uri.EscapeDataString($"https://www.epicgames.com/id/api/redirect?clientId={ClientId}&responseType=code");

    private HttpClient Client() => http.CreateClient(PlatformHttp.Name);

    public Task<EpicToken> ExchangeCodeAsync(string code, CancellationToken ct) =>
        TokenAsync([new("grant_type", "authorization_code"), new("code", code), new("token_type", "eg1")], ct);

    public Task<EpicToken> RefreshAsync(string refreshToken, CancellationToken ct) =>
        TokenAsync([new("grant_type", "refresh_token"), new("refresh_token", refreshToken), new("token_type", "eg1")], ct);

    private async Task<EpicToken> TokenAsync(KeyValuePair<string, string>[] form, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Account}/account/api/oauth/token") { Content = new FormUrlEncodedContent(form) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{ClientId}:{ClientSecret}")));
        using var doc = await SendAsync(req, ct);
        var r = doc.RootElement;
        return new EpicToken(
            r.GetProperty("access_token").GetString()!,
            r.TryGetProperty("expires_at", out var ea) && ea.TryGetDateTimeOffset(out var e) ? e : DateTimeOffset.UtcNow.AddSeconds(r.GetProperty("expires_in").GetInt32()),
            r.GetProperty("refresh_token").GetString()!,
            r.TryGetProperty("refresh_expires_at", out var ra) && ra.TryGetDateTimeOffset(out var re) ? re : null,
            r.GetProperty("account_id").GetString()!,
            r.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : "");
    }

    public async Task<List<EpicAsset>> AssetsAsync(string token, CancellationToken ct)
    {
        using var doc = await GetAsync($"{Launcher}/launcher/api/public/assets/Windows?label=Live", token, ct);
        var list = new List<EpicAsset>();
        foreach (var a in doc.RootElement.EnumerateArray())
        {
            if (Str(a, "appName") is not { } app || Str(a, "catalogItemId") is not { } cid || Str(a, "namespace") is not { } ns) continue;
            list.Add(new EpicAsset(app, Str(a, "buildVersion") ?? "", cid, ns));
        }
        return list;
    }

    public async Task<Dictionary<string, EpicItem>> ItemsAsync(string token, string ns, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var result = new Dictionary<string, EpicItem>(StringComparer.Ordinal);
        foreach (var chunk in ids.Chunk(50))
        {
            // one id= per item: a comma-separated list is read as a single id and finds nothing
            var url = $"{Catalog}/catalog/api/shared/namespace/{Uri.EscapeDataString(ns)}/bulk/items?{string.Join('&', chunk.Select(id => "id=" + Uri.EscapeDataString(id)))}"
                      + "&includeDLCDetails=true&includeMainGameDetails=true&country=DE&locale=de-DE";
            using var doc = await GetAsync(url, token, ct);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var v = p.Value;
                string? Image(params string[] types)
                {
                    if (!v.TryGetProperty("keyImages", out var imgs)) return null;
                    foreach (var t in types)
                        foreach (var i in imgs.EnumerateArray())
                            if (Str(i, "type") == t && Str(i, "url") is { } u) return u;
                    return null;
                }
                var main = v.TryGetProperty("mainGameItem", out var m) && m.ValueKind == JsonValueKind.Object ? Str(m, "id") : null;
                result[p.Name] = new EpicItem(p.Name, Str(v, "title") ?? p.Name,
                    Image("DieselGameBoxTall", "OfferImageTall", "Thumbnail"), Image("DieselGameBox", "OfferImageWide", "DieselStoreFrontWide"), main);
            }
        }
        return result;
    }

    /// <summary>Seconds played per app name.</summary>
    public async Task<Dictionary<string, long>> PlaytimeAsync(string token, string accountId, CancellationToken ct)
    {
        using var doc = await GetAsync($"{Library}/library/api/public/playtime/account/{Uri.EscapeDataString(accountId)}/all", token, ct);
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var e in doc.RootElement.EnumerateArray())
            if (Str(e, "artifactId") is { } app && e.TryGetProperty("totalTime", out var t) && t.TryGetInt64(out var s))
                map[app] = s;
        return map;
    }

    public async Task<(string Build, List<EpicManifestUrl> Urls)> ManifestUrlsAsync(string token, EpicAsset a, CancellationToken ct)
    {
        using var doc = await GetAsync(
            $"{Launcher}/launcher/api/public/assets/v2/platform/Windows/namespace/{Uri.EscapeDataString(a.Namespace)}/catalogItem/{Uri.EscapeDataString(a.CatalogItemId)}/app/{Uri.EscapeDataString(a.AppName)}/label/Live",
            token, ct);
        if (!doc.RootElement.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array || elements.GetArrayLength() == 0)
            throw new InvalidDataException($"Epic returned no manifest elements for {a.AppName}");
        var el = elements[0];
        if (!el.TryGetProperty("manifests", out var manifests) || manifests.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"Epic returned no manifests for {a.AppName}");
        var urls = new List<EpicManifestUrl>();
        foreach (var m in manifests.EnumerateArray())
        {
            if (!Uri.TryCreate(Str(m, "uri"), UriKind.Absolute, out var u)) continue;
            var existingQuery = u.Query.TrimStart('?');
            var qpQuery = m.TryGetProperty("queryParams", out var qp) && qp.ValueKind == JsonValueKind.Array ? SignedQuery(qp) : "";
            var query = (existingQuery.Length, qpQuery.Length) switch
            {
                (> 0, > 0) => $"{existingQuery}&{qpQuery}",
                (> 0, 0) => existingQuery,
                _ => qpQuery,
            };
            urls.Add(new EpicManifestUrl(u.Host.ToLowerInvariant(), u.AbsolutePath, query));
        }
        return (Str(el, "buildVersion") ?? a.BuildVersion, urls);
    }

    /// <summary>
    /// The signed query of a manifest URL, exactly as Epic gives it: the CDN checks the signature against
    /// these characters, so escaping them again ("=" → "%3D") makes it refuse the download (403).
    /// </summary>
    internal static string SignedQuery(JsonElement queryParams) =>
        queryParams.ValueKind != JsonValueKind.Array
            ? ""
            : string.Join('&', queryParams.EnumerateArray()
                .Where(p => p.ValueKind == JsonValueKind.Object && Str(p, "name") is { Length: > 0 })
                .Select(p => $"{Str(p, "name")}={Str(p, "value") ?? ""}"));

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private Task<JsonDocument> GetAsync(string url, string token, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return SendAsync(req, ct);
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using (req)
        {
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var res = await Client().SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
            {
                string? code = null;
                try
                {
                    using var err = JsonDocument.Parse(body);
                    code = Str(err.RootElement, "errorCode");
                }
                catch (JsonException)
                {
                }
                throw new EpicApiException($"Epic answered {(int)res.StatusCode} {code}", res.StatusCode, code);
            }
            return JsonDocument.Parse(body);
        }
    }
}

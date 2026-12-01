using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Gamestash.Platforms;

namespace Gamestash.Ubisoft;

/// <summary>A signed-in Ubisoft session: the ticket for Ubisoft's services, and the long-lived one to renew it.</summary>
public sealed record UbiSession(string Ticket, string SessionId, string ProfileId, string Name, DateTimeOffset Expires, string? RememberMe);

/// <summary>A sign-in answer: a session, or a request for the code of the second factor.</summary>
public sealed record UbiLogin(UbiSession? Session, string? TwoFactorTicket);

public sealed class UbiApiException(string message, HttpStatusCode status, int? code) : HttpRequestException(message, null, status)
{
    /// <summary>Ubisoft's errorCode (1 is wrong credentials).</summary>
    public int? Code { get; } = code;
}

/// <summary>
/// Ubisoft's account service as Ubisoft Connect uses it (the same calls as the open-source ubisoft-demux
/// and UplayKit). Gamestash never keeps the password: it is used once, after that only the remember-me
/// ticket, which Ubisoft renews with every use.
/// </summary>
public sealed class UbisoftApi(IHttpClientFactory http)
{
    private const string Sessions = "https://public-ubiservices.ubi.com/v3/profiles/sessions";
    public const string AppId = "f68a4bb5-608a-4ff2-8123-be8ef797e0a6";

    public Task<UbiLogin> LoginAsync(string email, string password, CancellationToken ct) =>
        SendAsync("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{email}:{password}")), null, ct);

    public Task<UbiLogin> TwoFactorAsync(string ticket, string code, CancellationToken ct) => SendAsync($"ubi_2fa_v1 t={ticket}", code, ct);

    public async Task<UbiSession> RenewAsync(string rememberMe, CancellationToken ct) =>
        (await SendAsync($"rm_v1 t={rememberMe}", null, ct)).Session ?? throw new UbiApiException("Ubisoft asks for a second factor", HttpStatusCode.Unauthorized, null);

    private async Task<UbiLogin> SendAsync(string authorization, string? code, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Sessions)
        {
            Content = new StringContent("""{"rememberMe":true}""", Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("Authorization", authorization);
        req.Headers.TryAddWithoutValidation("Ubi-AppId", AppId);
        req.Headers.TryAddWithoutValidation("Ubi-RequestedPlatformType", "uplay");
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("Massgate", null));
        if (code is not null) req.Headers.TryAddWithoutValidation("Ubi-2faCode", code);
        using var res = await http.CreateClient(PlatformHttp.Name).SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            int? err = null;
            try
            {
                using var e = JsonDocument.Parse(body);
                if (e.RootElement.TryGetProperty("errorCode", out var c) && c.TryGetInt32(out var n)) err = n;
            }
            catch (JsonException)
            {
            }
            throw new UbiApiException($"Ubisoft answered {(int)res.StatusCode} {err}", res.StatusCode, err);
        }
        using var doc = JsonDocument.Parse(body);
        return Read(doc.RootElement);
    }

    internal static UbiLogin Read(JsonElement r)
    {
        var ticket = Str(r, "ticket");
        if (string.IsNullOrEmpty(ticket))
            return new UbiLogin(null, Str(r, "twoFactorAuthenticationTicket") ?? throw new InvalidDataException("Ubisoft sent neither a ticket nor a second-factor request"));
        var expires = DateTimeOffset.TryParse(Str(r, "expiration"), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var e) ? e : DateTimeOffset.UtcNow.AddHours(2);
        return new UbiLogin(new UbiSession(ticket, Str(r, "sessionId") ?? "", Str(r, "profileId") ?? "", Str(r, "nameOnPlatform") ?? "",
            expires, Str(r, "rememberMeTicket")), null);
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

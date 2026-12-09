using Gamestash.Users;
using Gamestash.Web;

namespace Gamestash.Auth;

/// <summary>Who is asking: resolved once per API request from the session cookie.</summary>
public static class AccountContext
{
    private static readonly object Key = new();

    public static User? Account(this HttpContext ctx) => ctx.Items[Key] as User;

    public static string? SessionToken(this HttpContext ctx) => ctx.Request.Cookies[Sessions.Cookie];

    /// <summary>Resolves the session for /api requests and enforces the CSRF header on writes.</summary>
    public static IApplicationBuilder UseAccounts(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        if (!ctx.Request.Path.StartsWithSegments("/api"))
        {
            await next();
            return;
        }

        // A custom header can't be sent cross-site without a CORS preflight, which this server never grants.
        // X-Api-Key (Home Assistant and other scripts) is such a header too, and carries no cookie anyway.
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
            && ctx.Request.Headers["X-Gamestash"] != "1" && !ctx.Request.Headers.ContainsKey("X-Api-Key"))
        {
            await ApiException.Result(StatusCodes.Status403Forbidden, "csrf").ExecuteAsync(ctx);
            return;
        }

        if (ctx.SessionToken() is { Length: > 0 } token)
        {
            var user = ctx.RequestServices.GetRequiredService<Sessions>().Resolve(token, out var extended);
            if (user is not null)
            {
                ctx.Items[Key] = user;
                if (extended) ctx.SetSessionCookie(token);
            }
            else ctx.Response.Cookies.Delete(Sessions.Cookie);
        }

        // what the API says is never cached by the browser or a proxy
        ctx.Response.Headers.CacheControl = "no-store";
        await next();
    });

    /// <summary>Signed in, with the start password already replaced; optionally an admin.</summary>
    public static TBuilder RequireAccount<TBuilder>(this TBuilder builder, bool admin = false)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (ic, next) =>
        {
            var user = ic.HttpContext.Account();
            if (user is null) return ApiException.Result(StatusCodes.Status401Unauthorized, "unauthenticated");
            if (user.MustChangePassword) return ApiException.Result(StatusCodes.Status403Forbidden, "password_change_required");
            if (admin && !user.IsAdmin) return ApiException.Result(StatusCodes.Status403Forbidden, "forbidden");
            return await next(ic);
        });

    public static void SetSessionCookie(this HttpContext ctx, string token) =>
        ctx.Response.Cookies.Append(Sessions.Cookie, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = ctx.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = Sessions.Lifetime,
        });
}

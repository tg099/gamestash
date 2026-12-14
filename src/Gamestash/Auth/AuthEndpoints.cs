using Gamestash.Users;
using Gamestash.Web;

namespace Gamestash.Auth;

public static class AuthEndpoints
{
    public sealed record SetupRequest(string? Username, string? DisplayName, string? Password, string? SetupCode = null);
    public sealed record LoginRequest(string? Username, string? Password);
    public sealed record MeRequest(string? DisplayName, string? Theme, string? Lang, string? Accent = null, string? Look = null);
    public sealed record PasswordRequest(string? Current, string? New);

    public static void MapAuth(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/auth");

        g.MapGet("/state", (HttpContext ctx, UserStore users) => new
        {
            SetupNeeded = !users.Any(),
            User = ctx.Account()?.ToSelf(),
        });

        // first start: the administrator is whoever knows the setup code from the container's log
        g.MapPost("/setup", (SetupRequest req, HttpContext ctx, UserStore users, Sessions sessions, SetupCode code, LoginThrottle throttle) =>
        {
            if (users.Any()) throw ApiException.Conflict("setup_done");
            // limited per address and, as the address can be spoofed through X-Forwarded-For, overall
            var key = "setup:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            if (throttle.Blocked(key) || throttle.Blocked("setup", LoginThrottle.MaxAccountFailures))
                return ApiException.Result(StatusCodes.Status429TooManyRequests, "too_many_attempts");
            if (!code.Matches(req.SetupCode))
            {
                throttle.Failed(key);
                throttle.Failed("setup");
                return ApiException.Result(StatusCodes.Status403Forbidden, "setup_code_wrong");
            }
            var user = users.CreateFirstAdmin(
                UserRules.Username(req.Username),
                UserRules.DisplayName(req.DisplayName),
                Passwords.Hash(UserRules.Password(req.Password)));
            throttle.Succeeded(key);
            throttle.Succeeded("setup");
            ctx.SetSessionCookie(sessions.Create(user.Id));
            return Results.Ok(new { User = user.ToSelf() });
        });

        g.MapPost("/login", (LoginRequest req, HttpContext ctx, UserStore users, Sessions sessions, LoginThrottle throttle) =>
        {
            var key = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            // the address comes from X-Forwarded-For when a LAN host sends one: guesses at one account are
            // counted across addresses as well, so rotating that header doesn't lift the limit
            var account = string.IsNullOrWhiteSpace(req.Username) ? null : "account:" + req.Username.Trim().ToLowerInvariant();
            if (throttle.Blocked(key) || (account is not null && throttle.Blocked(account, LoginThrottle.MaxAccountFailures)))
                return ApiException.Result(StatusCodes.Status429TooManyRequests, "too_many_attempts");
            var user = string.IsNullOrWhiteSpace(req.Username) ? null : users.FindByUsername(req.Username.Trim());
            // verified even without a user, so the answer takes as long for an unknown name as for a wrong password
            if (!Passwords.Verify(req.Password ?? "", user?.PasswordHash) || user is null)
            {
                throttle.Failed(key);
                if (account is not null && user is not null) throttle.Failed(account);
                return ApiException.Result(StatusCodes.Status401Unauthorized, "invalid_credentials");
            }
            throttle.Succeeded(key);
            if (account is not null) throttle.Succeeded(account);
            if (ctx.SessionToken() is { Length: > 0 } oldToken) sessions.Delete(oldToken);
            ctx.SetSessionCookie(sessions.Create(user.Id));
            return Results.Ok(new { User = user.ToSelf() });
        });

        g.MapPost("/logout", (HttpContext ctx, Sessions sessions) =>
        {
            if (ctx.SessionToken() is { Length: > 0 } token) sessions.Delete(token);
            ctx.Response.Cookies.Delete(Sessions.Cookie);
            return Results.NoContent();
        });

        g.MapPut("/me", (MeRequest req, HttpContext ctx, UserStore users) =>
        {
            var me = ctx.Account()!;
            if (req.DisplayName is not null) users.UpdateDisplayName(me.Id, UserRules.DisplayName(req.DisplayName));
            if (req.Theme is not null || req.Lang is not null || req.Accent is not null || req.Look is not null)
                users.UpdatePrefs(me.Id,
                    req.Theme is null ? null : UserRules.Theme(req.Theme),
                    req.Lang is null ? null : UserRules.Lang(req.Lang),
                    req.Accent is null ? null : UserRules.Accent(req.Accent),
                    req.Look is null ? null : UserRules.Look(req.Look));
            return new { User = users.Get(me.Id)!.ToSelf() };
        }).RequireSignedIn();

        // also the way out of a start password: allowed before it has been replaced
        g.MapPut("/me/password", (PasswordRequest req, HttpContext ctx, UserStore users, Sessions sessions) =>
        {
            var me = ctx.Account()!;
            if (!Passwords.Verify(req.Current ?? "", me.PasswordHash)) throw ApiException.BadRequest("password_wrong");
            var next = UserRules.Password(req.New);
            if (next == req.Current) throw ApiException.BadRequest("password_same");
            users.SetPassword(me.Id, Passwords.Hash(next), mustChange: false);
            sessions.DeleteForUser(me.Id, keepToken: ctx.SessionToken());
            return new { User = users.Get(me.Id)!.ToSelf() };
        }).RequireSignedIn();
    }

    /// <summary>Signed in, but the start password may still be pending (the account's own basics).</summary>
    private static RouteHandlerBuilder RequireSignedIn(this RouteHandlerBuilder b) =>
        b.AddEndpointFilter(async (ic, next) =>
            ic.HttpContext.Account() is null
                ? ApiException.Result(StatusCodes.Status401Unauthorized, "unauthenticated")
                : await next(ic));
}

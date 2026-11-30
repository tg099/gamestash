using Gamestash.Auth;
using Gamestash.Web;

namespace Gamestash.Users;

/// <summary>Admins manage everyone who can sign in. The server makes up start passwords; they are shown once.</summary>
public static class AdminUserEndpoints
{
    public sealed record CreateRequest(string? DisplayName, string? Username, bool IsAdmin);
    public sealed record UpdateRequest(string? DisplayName, string? Username);
    public sealed record AdminRequest(bool IsAdmin);

    public static void MapAdminUsers(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/users").RequireAccount(admin: true);

        g.MapGet("", (UserStore users) => users.List().Select(u => u.ToAdmin()));

        g.MapPost("", (CreateRequest req, UserStore users) =>
        {
            var password = Passwords.NewStartPassword();
            var user = users.Create(
                UserRules.Username(req.Username),
                UserRules.DisplayName(req.DisplayName),
                Passwords.Hash(password),
                req.IsAdmin,
                mustChangePassword: true);
            return new { user.Id, Password = password };
        });

        g.MapPut("/{id:long}", (long id, UpdateRequest req, UserStore users) =>
        {
            var user = users.Get(id) ?? throw ApiException.NotFound();
            users.UpdateProfile(user.Id, UserRules.DisplayName(req.DisplayName), UserRules.Username(req.Username));
            return users.Get(id)!.ToAdmin();
        });

        g.MapPut("/{id:long}/admin", (long id, AdminRequest req, HttpContext ctx, UserStore users) =>
        {
            var user = users.Get(id) ?? throw ApiException.NotFound();
            if (user.Id == ctx.Account()!.Id) throw ApiException.Forbidden("self");
            users.SetAdmin(user.Id, req.IsAdmin);
            return users.Get(id)!.ToAdmin();
        });

        // a new start password: the person signs in with it and has to replace it; their sessions end
        g.MapPost("/{id:long}/password", (long id, HttpContext ctx, UserStore users, Sessions sessions) =>
        {
            var user = users.Get(id) ?? throw ApiException.NotFound();
            if (user.Id == ctx.Account()!.Id) throw ApiException.Forbidden("self");
            var password = Passwords.NewStartPassword();
            users.SetPassword(user.Id, Passwords.Hash(password), mustChange: true);
            sessions.DeleteForUser(user.Id);
            return new { Password = password };
        });

        g.MapDelete("/{id:long}", async (long id, HttpContext ctx, UserStore users, Sessions sessions, IEnumerable<IUserCleanup> cleanups) =>
        {
            var user = users.Get(id) ?? throw ApiException.NotFound();
            if (user.Id == ctx.Account()!.Id) throw ApiException.Forbidden("self");
            users.Delete(user.Id);
            sessions.DeleteForUser(user.Id);
            // their linked accounts went with them: connections in memory stop, libraries forget them
            foreach (var c in cleanups) await c.UserDeletedAsync(user.Id);
            return Results.NoContent();
        });
    }
}

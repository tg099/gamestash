using Gamestash.Auth;
using Gamestash.Data;

namespace Gamestash.Users;

/// <summary>
/// Account rescue from the shell, for when nobody can sign in as admin any more:
///   docker exec gamestash dotnet Gamestash.dll list-users
///   docker exec gamestash dotnet Gamestash.dll reset-password &lt;username&gt;
/// Works next to the running server: the database is in WAL mode, and sessions are checked against it
/// on every request, so signing the person out takes effect at once.
/// </summary>
public static class UserCli
{
    public static bool Handles(string[] args) => args is ["list-users"] or ["reset-password", ..];

    /// <returns>the exit code: 0 done, 1 failed, 2 wrong usage</returns>
    public static int Run(string[] args, GamestashConfig config, TextWriter output, TextWriter error, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        // opening a missing database would create an empty one in the wrong place
        var file = Path.Combine(config.DataDir, "gamestash.db");
        if (!File.Exists(file))
        {
            error.WriteLine($"No Gamestash database at {file}. Is GAMESTASH_DATA_DIR right, and has Gamestash started here before?");
            return 1;
        }
        var db = new Db(config);
        db.Migrate();
        var users = new UserStore(db, time);
        try
        {
            return args switch
            {
                ["list-users"] => List(users, output),
                ["reset-password", var name] => Reset(name, users, new Sessions(db, time), output, error),
                _ => Usage(error),
            };
        }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
        {
            error.WriteLine("No accounts yet: open the web UI and create the first one with the setup code from the log.");
            return 1;
        }
    }

    private static int Usage(TextWriter error)
    {
        error.WriteLine("Usage: dotnet Gamestash.dll list-users");
        error.WriteLine("       dotnet Gamestash.dll reset-password <username>");
        return 2;
    }

    private static int List(UserStore users, TextWriter output)
    {
        var all = users.List();
        if (all.Count == 0)
        {
            output.WriteLine("No accounts yet.");
            return 0;
        }
        var width = Math.Max(8, all.Max(u => u.Username.Length));
        output.WriteLine($"{"USERNAME".PadRight(width)}  {"ROLE",-5}  {"LAST SEEN (UTC)",-16}  NAME");
        foreach (var u in all.OrderBy(u => u.Username, StringComparer.Ordinal))
        {
            var seen = u.LastSeenAt is { } s ? DateTimeOffset.FromUnixTimeSeconds(s).ToString("yyyy-MM-dd HH:mm") : "never";
            var role = u.IsAdmin ? "admin" : "user";
            output.WriteLine($"{u.Username.PadRight(width)}  {role,-5}  {seen,-16}  {u.DisplayName}{(u.MustChangePassword ? " (start password pending)" : "")}");
        }
        return 0;
    }

    private static int Reset(string name, UserStore users, Sessions sessions, TextWriter output, TextWriter error)
    {
        // user names are stored in lower case
        var user = users.FindByUsername(name.Trim().ToLowerInvariant());
        if (user is null)
        {
            error.WriteLine($"No account named \"{name}\". list-users shows them all.");
            return 1;
        }
        // the same as an admin's reset in the UI: a start password that has to be replaced at sign-in
        var password = Passwords.NewStartPassword();
        users.SetPassword(user.Id, Passwords.Hash(password), mustChange: true);
        sessions.DeleteForUser(user.Id);
        output.WriteLine($"New start password for {user.Username} ({user.DisplayName}): {password}");
        output.WriteLine("Sign in with it; Gamestash then asks for a new password. All sessions of this account were signed out.");
        return 0;
    }
}

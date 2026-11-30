using System.Text.RegularExpressions;
using Gamestash.Web;

namespace Gamestash.Users;

/// <summary>Input checks shared by setup, the account and user management.</summary>
public static partial class UserRules
{
    public const int MinPassword = 8;
    public const int MaxPassword = 256;
    public static readonly string[] Themes = ["system", "light", "dark"];
    public static readonly string[] Langs = ["system", "de", "en"];

    /// <summary>a theme id; the web app knows which exist and falls back to "standard"</summary>
    [GeneratedRegex("^[a-z0-9]{2,24}$")]
    private static partial Regex LookPattern();

    [GeneratedRegex("^#[0-9a-f]{6}$")]
    private static partial Regex AccentPattern();

    [GeneratedRegex("^[A-Za-z0-9._-]{2,32}$")]
    private static partial Regex UsernamePattern();

    public static string Username(string? value)
    {
        var u = value?.Trim() ?? "";
        if (!UsernamePattern().IsMatch(u)) throw ApiException.BadRequest("username_invalid");
        return u;
    }

    public static string DisplayName(string? value)
    {
        var n = value?.Trim() ?? "";
        if (n.Length is 0 or > 60) throw ApiException.BadRequest("name_invalid");
        return n;
    }

    public static string Password(string? value)
    {
        if (value is null || value.Length < MinPassword) throw ApiException.BadRequest("password_short");
        if (value.Length > MaxPassword) throw ApiException.BadRequest("password_long");
        return value;
    }

    public static string Theme(string value) =>
        Themes.Contains(value) ? value : throw ApiException.BadRequest("theme_invalid");

    public static string Look(string value) =>
        LookPattern().IsMatch(value) ? value : throw ApiException.BadRequest("look_invalid");

    /// <summary>#rrggbb, or empty for the default</summary>
    public static string Accent(string value)
    {
        var a = value.Trim().ToLowerInvariant();
        return a.Length == 0 || AccentPattern().IsMatch(a) ? a : throw ApiException.BadRequest("accent_invalid");
    }

    public static string Lang(string value) =>
        Langs.Contains(value) ? value : throw ApiException.BadRequest("lang_invalid");
}

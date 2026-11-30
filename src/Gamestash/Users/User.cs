namespace Gamestash.Users;

public class User
{
    public long Id { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public bool IsAdmin { get; set; }
    public bool MustChangePassword { get; set; }
    public string Theme { get; set; } = "system";
    public string Lang { get; set; } = "system";
    /// <summary>#rrggbb, empty = the default accent</summary>
    public string Accent { get; set; } = "";
    /// <summary>the theme: "standard" or a themed look with its own colours</summary>
    public string Look { get; set; } = "standard";
    public long CreatedAt { get; set; }
    public long? LastSeenAt { get; set; }

    /// <summary>What the signed-in user learns about themselves.</summary>
    public object ToSelf() => new
    {
        Id,
        Username,
        DisplayName,
        IsAdmin,
        MustChangePassword,
        Theme,
        Lang,
        Accent,
        Look,
    };

    /// <summary>What an admin sees in the user list.</summary>
    public object ToAdmin() => new
    {
        Id,
        Username,
        DisplayName,
        IsAdmin,
        MustChangePassword,
        CreatedAt,
        LastSeenAt,
    };
}

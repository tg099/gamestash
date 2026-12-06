using System.Text.Json;
using Dapper;

namespace Gamestash.Data;

/// <summary>Small values that outlive a restart (last update check, later the admin's settings).</summary>
public sealed class Settings(Db db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The stored value, or the type's default when there is none. A value that no longer reads (written by a
    /// version whose settings had another shape) counts as not set: the next save replaces it.
    /// </summary>
    public T? Get<T>(string key)
    {
        using var c = db.Open();
        var raw = c.ExecuteScalar<string?>("SELECT value FROM settings WHERE key = @key", new { key });
        if (raw is null) return default;
        try
        {
            return JsonSerializer.Deserialize<T>(raw, Json);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    public void Set<T>(string key, T value)
    {
        using var c = db.Open();
        c.Execute(
            "INSERT INTO settings (key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            new { key, value = JsonSerializer.Serialize(value, Json) });
    }
}

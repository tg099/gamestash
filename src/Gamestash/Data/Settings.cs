using System.Text.Json;
using Dapper;

namespace Gamestash.Data;

/// <summary>Small values that outlive a restart (last update check, later the admin's settings).</summary>
public sealed class Settings(Db db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public T? Get<T>(string key)
    {
        using var c = db.Open();
        var raw = c.ExecuteScalar<string?>("SELECT value FROM settings WHERE key = @key", new { key });
        return raw is null ? default : JsonSerializer.Deserialize<T>(raw, Json);
    }

    public void Set<T>(string key, T value)
    {
        using var c = db.Open();
        c.Execute(
            "INSERT INTO settings (key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            new { key, value = JsonSerializer.Serialize(value, Json) });
    }
}

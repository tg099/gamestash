using Dapper;
using Gamestash.Data;

namespace Gamestash.Health;

/// <summary>
/// Can Gamestash still do its job: database readable, data and cache folders writable. Docker's
/// HEALTHCHECK asks /api/health, so a cache disk that went away (array stopped, share unmounted) turns
/// the container unhealthy instead of failing every download quietly. Kept for a few seconds: the
/// endpoint needs no sign-in.
/// </summary>
public sealed class HealthProbe(GamestashConfig config, Db db, TimeProvider time)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(10);
    private readonly Lock _lock = new();
    private (DateTimeOffset At, Result Result)? _last;

    /// <param name="Database">"ok" or "error"</param>
    /// <param name="DataDir">"ok", "missing" or "not_writable"</param>
    /// <param name="CacheDir">"ok", "missing" or "not_writable"</param>
    public sealed record Result(string Database, string DataDir, string CacheDir)
    {
        public bool Ok => Database == "ok" && DataDir == "ok" && CacheDir == "ok";
    }

    public Result Check()
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            if (_last is { } l && now - l.At < Fresh) return l.Result;
            var result = new Result(Database(), Folder(config.DataDir), Folder(config.CacheDir));
            _last = (now, result);
            return result;
        }
    }

    private string Database()
    {
        try
        {
            using var c = db.Open();
            c.ExecuteScalar<long>("SELECT COUNT(*) FROM schema_migrations");
            return "ok";
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return "error";
        }
    }

    /// <summary>"ok" if a file can be created in the folder; an empty one, so a full disk still counts as fine.</summary>
    internal static string Folder(string dir)
    {
        if (!Directory.Exists(dir)) return "missing";
        var probe = Path.Combine(dir, $".gamestash-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return "ok";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "not_writable";
        }
    }
}

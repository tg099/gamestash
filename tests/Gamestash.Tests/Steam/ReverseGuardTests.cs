using Gamestash.Proxy;
using Gamestash.Steam;
using Microsoft.Extensions.DependencyInjection;

namespace Gamestash.Tests.Steam;

public sealed class ReverseGuardTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    [Fact]
    public void A_rebuilt_chunk_asked_for_twice_by_the_same_pc_counts_as_rejected()
    {
        _ = _app.CreateClient();
        var guard = _app.Services.GetRequiredService<ReverseGuard>();
        guard.Imported("/depot/1/chunk/aa", 10, 1);
        guard.Imported("/depot/1/chunk/bb", 10, 1);
        var a = new ObjectKey("steam", "/depot/1/chunk/aa", "steam", "x");
        var b = new ObjectKey("steam", "/depot/1/chunk/bb", "steam", "x");

        Assert.False(guard.Refetch(a, "192.168.1.5")); // first download: served from the cache
        Assert.False(guard.Refetch(b, "192.168.1.5"));
        Assert.False(guard.Refetch(b, "192.168.1.6")); // another PC: no sign of trouble
        Assert.True(guard.Refetch(a, "192.168.1.5")); // the same PC again at once: Steam didn't take it
        Assert.False(guard.Refetch(a, "192.168.1.5")); // from now on a normal file

        var s = guard.Stats(10);
        Assert.Equal(2, s.Imported);
        Assert.Equal(2, s.Served);
        Assert.Equal(1, s.Rejected);

        Assert.Equal(["/depot/1/chunk/bb"], guard.Forget(10));
        Assert.Equal(0, guard.Stats(10).Imported);
        Assert.False(guard.Refetch(new ObjectKey("other", "/depot/1/chunk/bb", "x", "x"), "1"));
    }
}

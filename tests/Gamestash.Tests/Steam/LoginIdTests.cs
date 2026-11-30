using Gamestash.Proxy;
using Gamestash.Steam;
using Gamestash.Tests.Extras;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gamestash.Tests.Steam;

/// <summary>Two installations with the same Steam account must not push each other out.</summary>
public sealed class LoginIdTests
{
    [Fact]
    public void Each_installation_keeps_its_own_login_id()
    {
        using var a = new TempData();
        using var b = new TempData();
        var first = new SteamKitNet(new DnsUpstreamResolver(a.Config), NullLoggerFactory.Instance, a.Settings).LoginId;
        Assert.NotEqual(0u, first);
        Assert.Equal(first, new SteamKitNet(new DnsUpstreamResolver(a.Config), NullLoggerFactory.Instance, a.Settings).LoginId);
        Assert.NotEqual(first, new SteamKitNet(new DnsUpstreamResolver(b.Config), NullLoggerFactory.Instance, b.Settings).LoginId);
    }
}

using Gamestash.Auth;
using Gamestash.Updates;

namespace Gamestash.Tests;

public sealed class UnitTests
{
    [Theory]
    [InlineData("1.2.0", "1.1.9")]
    [InlineData("v1.10.0", "1.9.0")]
    [InlineData("1.2.0", "1.2.0-rc.1")]
    [InlineData("1.2.0-rc.2", "1.2.0-rc.1")]
    [InlineData("1.2.0-rc.10", "1.2.0-rc.9")]
    [InlineData("1.2.0-rc.1", "1.2.0-beta.3")]
    [InlineData("2.0.0", "1.99.99")]
    public void Newer_versions_compare_greater(string newer, string older)
    {
        Assert.True(SemVer.TryParse(newer, out var a));
        Assert.True(SemVer.TryParse(older, out var b));
        Assert.True(a > b);
        Assert.True(b < a);
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("")]
    [InlineData("1.2")]
    [InlineData("x.y.z")]
    public void Non_versions_are_rejected(string text) => Assert.False(SemVer.TryParse(text, out _));

    [Fact]
    public void Passwords_verify_only_themselves()
    {
        var hash = Passwords.Hash("geheim123");
        Assert.StartsWith("pbkdf2-sha512$", hash);
        Assert.True(Passwords.Verify("geheim123", hash));
        Assert.False(Passwords.Verify("Geheim123", hash));
        Assert.False(Passwords.Verify("geheim123", null));
        Assert.False(Passwords.Verify("geheim123", "garbage"));
        Assert.NotEqual(hash, Passwords.Hash("geheim123"));
    }
}

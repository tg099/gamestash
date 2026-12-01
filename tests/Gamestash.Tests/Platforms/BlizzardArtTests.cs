using Gamestash.Blizzard;

namespace Gamestash.Tests.Platforms;

public sealed class BlizzardArtTests
{
    private static readonly Uri Page = new("https://diablo4.blizzard.com/de-de/");

    [Fact]
    public void The_preview_picture_of_a_page_is_its_art()
    {
        Assert.Equal("https://blz-contentstack-images.akamaized.net/v3/assets/x/d4-open-graph.jpg",
            BlizzardPlatform.OgImage("""<head><meta property="og:image" content="https://blz-contentstack-images.akamaized.net/v3/assets/x/d4-open-graph.jpg"/></head>""", Page));
        // attributes the other way round, single quotes, a relative path, an entity
        Assert.Equal("https://diablo4.blizzard.com/static/og.png?a=1&b=2",
            BlizzardPlatform.OgImage("<meta content='/static/og.png?a=1&amp;b=2' property='og:image'>", Page));
        Assert.Null(BlizzardPlatform.OgImage("""<meta property="og:title" content="Diablo IV">""", Page));
        Assert.Null(BlizzardPlatform.OgImage("""<meta property="og:image" content="http://insecure/og.png">""", Page));
    }

    [Fact]
    public void Known_games_are_always_listed_added_ones_too()
    {
        Assert.True(BlizzardPlatform.IsKnown("wow"));
        Assert.False(BlizzardPlatform.IsKnown("zeus"));
        Assert.All(BlizzardPlatform.Known, k => Assert.True(k.Page is null || k.Page.StartsWith("https://", StringComparison.Ordinal)));
    }
}

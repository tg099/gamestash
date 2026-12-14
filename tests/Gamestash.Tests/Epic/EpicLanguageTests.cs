using System.Text.Json;
using Gamestash.Epic;
using Gamestash.Platforms;

namespace Gamestash.Tests.Epic;

public sealed class EpicLanguageTests
{
    [Theory]
    [InlineData("de", "de")]
    [InlineData("es_mx", "es-MX")]
    [InlineData("es-ES", "es-ES")]
    [InlineData("pt_br", "pt-BR")]
    [InlineData("zh-Hans", "zh-CN")]
    [InlineData("zh_hant", "zh-TW")]
    [InlineData("cn", "zh-CN")]
    [InlineData("cr", "cs")]
    [InlineData("hd_textures", null)]
    [InlineData("epic_assets", null)]
    [InlineData("stw", null)]
    public void Definition_keys_are_read_as_languages(string key, string? expected) => Assert.Equal(expected, EpicSdl.LanguageOf(key));

    [Fact]
    public void A_definition_is_read()
    {
        using var doc = JsonDocument.Parse("""
            {"__required":{"name":"Core","tags":["","base"]},
             "de":{"name":"(Language Pack) Deutsch","tags":["voice_de_de"]},
             "hd_textures":{"name":"HD Textures","tags":["hd"],"description":"x"}}
            """);
        var defs = EpicSdl.Parse(doc.RootElement);
        Assert.Equal(["__required", "de", "hd_textures"], defs.Select(d => d.Key));
        Assert.Equal("Deutsch", defs[1].Name);
        Assert.Equal("de", defs[1].Id);
        Assert.Equal("hd_textures", defs[2].Id);
        Assert.Null(defs[0].Language);
    }

    private static EpicManifest Manifest(string app, params (string Name, string[] Tags, string Chunk, long Size)[] files) => new(app, "1", 20,
        files.ToDictionary(f => f.Chunk, f => new EpicChunk(f.Chunk, 1, 0, f.Size)),
        files.Select(f => new EpicFile(f.Name, f.Tags, [f.Chunk], f.Size)).ToList());

    private static readonly EpicManifest Ginger = Manifest("Ginger",
        ("game.exe", [], "A", 1000), ("base.archive", ["base"], "B", 500), ("de.archive", ["voice_de_de"], "C", 300),
        ("fr.archive", ["voice_fr_fr"], "D", 200), ("hd.archive", ["hd"], "E", 4000), ("misc.archive", ["unknown_tag"], "F", 10));

    private static readonly List<SdlEntry> Defs =
    [
        new("__required", "Core", ["", "base"], null),
        new("de", "Deutsch", ["voice_de_de"], "de"),
        new("fr", "français", ["voice_fr_fr"], "fr"),
        new("hd_textures", "HD Textures", ["hd"], null),
        new("ko", "한국어", ["voice_ko_kr"], "ko"),
    ];

    private static List<string> Chunks(IReadOnlySet<string>? tags) => Ginger.ChunksFor(tags).Select(c => c.Guid).Order().ToList();

    [Fact]
    public void With_a_definition_languages_and_optional_content_can_be_chosen()
    {
        var (options, selectedOf) = EpicPlatform.Choices("Ginger", [("Ginger", Ginger)], null, Defs);
        // Korean isn't in this build; German is chosen by default, optional content isn't
        Assert.Equal(["de", "fr", "hd_textures"], options.Select(o => o.Id));
        Assert.Equal(["de"], options.Where(o => o.Default).Select(o => o.Id));
        Assert.Equal(300, options.Single(o => o.Id == "de").Size);
        // required, untagged and unmentioned files always, plus German
        Assert.Equal(["A", "B", "C", "F"], Chunks(selectedOf("Ginger")));

        // a default language from the settings ("fr-FR") matches the definition's "fr"; HD on top
        var (_, chosen) = EpicPlatform.Choices("Ginger", [("Ginger", Ginger)], ["fr-FR", "hd_textures"], Defs);
        Assert.Equal(["A", "B", "D", "E", "F"], Chunks(chosen("Ginger")));
        // DLC uses the same tags (Phantom Liberty's voice packs): the same choice
        Assert.Equal(chosen("Ginger"), chosen("SomeDlc"));
    }

    [Fact]
    public void Without_a_definition_the_install_tags_are_the_choice()
    {
        var (options, all) = EpicPlatform.Choices("Ginger", [("Ginger", Ginger)], null, null);
        Assert.All(options, o => Assert.True(o.Default));
        Assert.Null(all("Ginger"));
        // only default languages chosen, which aren't tags here: everything, as without a choice
        var (_, lang) = EpicPlatform.Choices("Ginger", [("Ginger", Ginger)], ["de-DE"], null);
        Assert.Null(lang("Ginger"));
        var (_, some) = EpicPlatform.Choices("Ginger", [("Ginger", Ginger)], ["hd"], null);
        Assert.Equal(["A", "E"], Chunks(some("Ginger")));
    }

    [Theory]
    [InlineData("de", "de-DE", true)]
    [InlineData("deDE", "de_DE", true)]
    [InlineData("de-DE", "de", true)]
    [InlineData("en-US", "en_GB", false)]
    [InlineData("de", "fr", false)]
    public void Language_codes_match_across_spellings(string a, string b, bool same) => Assert.Equal(same, LanguageCodes.Same(a, b));

    [Fact]
    public void A_choice_picks_the_exact_spelling_first()
    {
        Assert.Equal(["en_US"], LanguageCodes.Pick(["en-US"], ["en_GB", "en_US"]));
        Assert.Equal(["en_GB", "en_US"], LanguageCodes.Pick(["en"], ["en_GB", "en_US"]));
        Assert.Empty(LanguageCodes.Pick(["ko-KR"], ["de_DE"]));
    }

    [Fact]
    public void The_sheet_shows_what_the_plan_loads()
    {
        var options = new List<PlanOption> { new("de", "Deutsch", 1, true), new("fr", "Französisch", 1, false) };
        string Sel(IReadOnlyList<string>? c) => string.Join(",", PlatformFeature.Selection(options, c)!.Select(o => JsonSerializer.Serialize(o)).Where(j => j.Contains("\"Selected\":true")).Select(j => JsonDocument.Parse(j).RootElement.GetProperty("Id").GetString()));
        Assert.Equal("de", Sel(null));
        Assert.Equal("fr", Sel(["fr-FR"]));
        // only languages this game doesn't have: its default
        Assert.Equal("de", Sel(["ko-KR"]));
        Assert.Equal("", Sel([]));
    }

    [Fact]
    public void Sdl_falls_back_to_english_when_german_is_missing_and_falls_back_on_unmatched_choices()
    {
        var manifest = Manifest("OnlyEnFr",
            ("game.exe", [], "A", 1000), ("en.archive", ["voice_en_us"], "B", 300), ("fr.archive", ["voice_fr_fr"], "C", 200));
        List<SdlEntry> defs =
        [
            new("__required", "Core", [""], null),
            new("fr", "français", ["voice_fr_fr"], "fr"),
            new("en", "English", ["voice_en_us"], "en"),
        ];

        var (options, selectedOf) = EpicPlatform.Choices("OnlyEnFr", [("OnlyEnFr", manifest)], null, defs);
        Assert.Equal(["en"], options.Where(o => o.Default).Select(o => o.Id));
        Assert.Equal(["A", "B"], manifest.ChunksFor(selectedOf("OnlyEnFr")).Select(c => c.Guid).Order().ToList());

        // Unmatched choices fall back to the default (en) rather than loading zero languages
        var (_, unmatched) = EpicPlatform.Choices("OnlyEnFr", [("OnlyEnFr", manifest)], ["ko-KR"], defs);
        Assert.Equal(["A", "B"], manifest.ChunksFor(unmatched("OnlyEnFr")).Select(c => c.Guid).Order().ToList());
    }

    [Fact]
    public void Sdl_does_not_match_non_language_entries_with_language_codes()
    {
        var manifest = Manifest("Game",
            ("game.exe", [], "A", 1000), ("de.archive", ["voice_de_de"], "B", 300), ("pack.archive", ["de_pack"], "C", 400));
        List<SdlEntry> defs =
        [
            new("__required", "Core", [""], null),
            new("de", "Deutsch", ["voice_de_de"], "de"),
            new("de-pack", "Extra Pack", ["de_pack"], null),
        ];

        // "de-DE" matches "de" (Language != null), NOT "de-pack" (Language == null)
        var (_, selectedOf) = EpicPlatform.Choices("Game", [("Game", manifest)], ["de-DE"], defs);
        Assert.Equal(["A", "B"], manifest.ChunksFor(selectedOf("Game")).Select(c => c.Guid).Order().ToList());
    }
}

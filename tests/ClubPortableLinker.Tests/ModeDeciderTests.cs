using ClubPortableLinker;
using Xunit;

public class ModeDeciderTests
{
    private static readonly KnownLauncher Wgc = LauncherCatalog.All.Single(l => l.Id == "wargaming");
    private static readonly KnownLauncher Ubi = LauncherCatalog.All.Single(l => l.Id == "ubisoft");
    private static readonly KnownLauncher Steam = LauncherCatalog.All.Single(l => l.Name == "Steam");

    private const string Folder = @"C:\Launchers\X";

    private static Func<string?, LauncherPlacement> At(LauncherPlacement p) => _ => p;

    private static string Recipe(string id, string mode, string allowed, string verified = "null", string extra = "") => $$"""
        {
          // комментарии и висячие запятые — как в профилях оператора
          "SchemaVersion": 2,
          "Id": "{{id}}",
          "Name": "{{id}} name",
          "Mode": "{{mode}}",
          "ModeReason": "причина из рецепта",
          "AllowedModes": [{{allowed}}],
          "Verified": { "Mode": {{verified}}, "ToVerify": "прогнать откат" },
          "Launcher": { "Exe": ["wgc.exe"] },
          {{extra}}
        }
        """;

    private static LauncherRecipeInfo Parse(string json, string id) =>
        ModeDecider.ParseRecipe(json, id, "тест", null) ?? throw new Xunit.Sdk.XunitException("рецепт не прочитан");

    [Fact]
    public void Recipe_beats_fallback()
    {
        // Встроенная таблица говорит Ubisoft = reg; рецепт оператора сказал full — побеждает рецепт.
        var recipe = Parse(Recipe("ubisoft", "full", "\"full\""), "ubisoft");
        var v = ModeDecider.Decide(Ubi, InImageAnswer.Yes, [recipe], Folder, At(LauncherPlacement.SystemDrive));
        Assert.Equal(LauncherMode.Full, v.Effective);
        Assert.Equal("причина из рецепта", v.Reason);
        Assert.StartsWith("рецепт", v.Source);
    }

    [Fact]
    public void Broken_recipe_falls_back_to_builtin_rule()
    {
        var log = new List<string>();
        Assert.Null(ModeDecider.ParseRecipe("{ не json", "ubisoft", "битый.json", log.Add));
        Assert.Contains(log, l => l.Contains("битый JSON"));

        var v = ModeDecider.Decide(Ubi, InImageAnswer.Yes, [], Folder, At(LauncherPlacement.SystemDrive));
        Assert.Equal(LauncherMode.Reg, v.Effective);
        Assert.Contains("встроенное правило", v.Source);
    }

    [Theory]
    [InlineData("{ \"Id\": \"x\", \"Mode\": \"none\" }", "x", "SchemaVersion")]            // старый формат
    [InlineData("{ \"SchemaVersion\": 2, \"Id\": \"y\", \"Mode\": \"none\" }", "x", "Id")]  // Id ≠ имя файла
    [InlineData("{ \"SchemaVersion\": 2, \"Id\": \"x\", \"Mode\": \"half\" }", "x", "Mode")]
    [InlineData("{ \"SchemaVersion\": 2, \"Id\": \"x\", \"Mode\": \"none\", \"AllowedModes\": [\"full\"] }", "x", "AllowedModes")]
    public void Invalid_recipe_is_skipped_with_reason(string json, string fileId, string expected)
    {
        var log = new List<string>();
        Assert.Null(ModeDecider.ParseRecipe(json, fileId, "r.json", log.Add));
        Assert.Contains(log, l => l.Contains(expected));
    }

    [Fact]
    public void Unknown_launcher_is_full_from_snapshot()
    {
        var v = ModeDecider.Unknown("Какой-то лаунчер", InImageAnswer.Yes);
        Assert.Equal(LauncherMode.Full, v.Effective);
        Assert.Equal("нет данных", v.Source);
        Assert.Contains(v.Advice, a => a.Contains("снимком"));
    }

    [Fact]
    public void Catalog_launcher_without_rule_is_full_without_warnings()
    {
        var v = ModeDecider.Decide(Steam, InImageAnswer.Unknown, [], Folder, At(LauncherPlacement.SystemDrive));
        Assert.Equal(LauncherMode.Full, v.Effective);
        Assert.Empty(v.Warnings);
        Assert.False(v.NeedsConfirm);
    }

    [Fact]
    public void None_in_image_gives_shortcut_advice_and_needs_confirm_when_unverified()
    {
        var recipe = Parse(Recipe("wargaming", "none", "\"none\", \"full\""), "wargaming");
        var v = ModeDecider.Decide(Wgc, InImageAnswer.Yes, [recipe], Folder, At(LauncherPlacement.SystemDrive));
        Assert.Equal(LauncherMode.None, v.Effective);
        Assert.True(v.NeedsConfirm);
        Assert.Contains(v.Advice, a => a.Contains("Пакет не нужен") && a.Contains(@"C:\Launchers\X\wgc.exe"));
        Assert.Contains(v.Warnings, w => w.Contains("не проверен") && w.Contains("прогнать откат"));
    }

    [Fact]
    public void Verified_none_does_not_need_confirm()
    {
        var recipe = Parse(Recipe("wargaming", "none", "\"none\", \"full\"", "\"2026-12-20 rollback-drill\""), "wargaming");
        var v = ModeDecider.Decide(Wgc, InImageAnswer.Yes, [recipe], Folder, At(LauncherPlacement.SystemDrive));
        Assert.Equal(LauncherMode.None, v.Effective);
        Assert.False(v.NeedsConfirm);
    }

    [Theory]
    [InlineData(InImageAnswer.Yes, LauncherPlacement.SystemDrive, LauncherMode.Reg)]
    [InlineData(InImageAnswer.No, LauncherPlacement.SystemDrive, LauncherMode.Full)]
    [InlineData(InImageAnswer.Unknown, LauncherPlacement.SystemDrive, LauncherMode.Full)]   // не знаем — full
    [InlineData(InImageAnswer.No, LauncherPlacement.GameDisk, LauncherMode.Reg)]            // на D: откат не тронет
    [InlineData(InImageAnswer.Yes, LauncherPlacement.PortableLink, LauncherMode.Full)]      // уже портабл
    public void Effective_mode_depends_on_image_and_placement(InImageAnswer inImage, LauncherPlacement placement, LauncherMode expected)
    {
        var v = ModeDecider.Decide(Ubi, inImage, [], Folder, At(placement));
        Assert.Equal(LauncherMode.Reg, v.Recommended);
        Assert.Equal(expected, v.Effective);
    }

    [Fact]
    public void Unknown_image_warns_and_shows_both_variants()
    {
        var v = ModeDecider.Decide(Ubi, InImageAnswer.Unknown, [], Folder, At(LauncherPlacement.SystemDrive));
        Assert.Contains(v.Warnings, w => w.Contains("--in-image"));
        var text = string.Join("\n", ModeDecider.Describe(v));
        Assert.Contains("в образе — только reg", text);
        Assert.Contains("не в образе — полный", text);
    }

    [Fact]
    public void Portable_now_suggests_transition_without_changing_anything()
    {
        var v = ModeDecider.Decide(Ubi, InImageAnswer.Yes, [], Folder, At(LauncherPlacement.PortableLink));
        Assert.True(v.IsPortableNow);
        Assert.Equal("сейчас портабл", v.Pill);
        Assert.Contains(v.Warnings, w => w.Contains("переход возможен") && w.Contains("ничего не меняет"));
    }

    [Fact]
    public void Not_in_image_respects_allowed_modes_without_full()
    {
        var recipe = Parse(Recipe("wargaming", "none", "\"none\""), "wargaming");
        var v = ModeDecider.Decide(Wgc, InImageAnswer.No, [recipe], Folder, At(LauncherPlacement.SystemDrive));
        Assert.Equal(LauncherMode.None, v.Effective);
    }

    [Fact]
    public void Unmatched_variant_means_unknown_version()
    {
        var dir = Directory.CreateTempSubdirectory("cpl-variant-").FullName;
        try
        {
            var recipe = Parse(Recipe("wargaming", "none", "\"none\", \"full\"", "\"ok\"",
                "\"Variants\": [ { \"Id\": \"new\", \"Label\": \"новый\", \"When\": { \"File\": \"{root}\\\\new.exe\" } } ],"), "wargaming");
            var unknown = ModeDecider.Decide(Wgc, InImageAnswer.Yes, [recipe], dir, At(LauncherPlacement.SystemDrive));
            Assert.True(unknown.UnknownVersion);
            Assert.False(unknown.Verified);
            Assert.Contains(unknown.Warnings, w => w.Contains("Неизвестная версия"));

            File.WriteAllText(Path.Combine(dir, "new.exe"), "");
            var known = ModeDecider.Decide(Wgc, InImageAnswer.Yes, [recipe], dir, At(LauncherPlacement.SystemDrive));
            Assert.False(known.UnknownVersion);
            Assert.Equal("новый", known.VariantLabel);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Resolve_finds_by_id_alias_and_refuses_ambiguous()
    {
        var recipes = new[] { Parse(Recipe("wargaming", "none", "\"none\", \"full\"", extra: "\"Aliases\": [\"WGC\"],"), "wargaming") };
        Assert.Equal("Wargaming Game Center", ModeDecider.Resolve("WGC", LauncherCatalog.All, recipes).Launcher?.Name);
        Assert.Equal("Ubisoft Connect", ModeDecider.Resolve("ubisoft", LauncherCatalog.All, recipes).Launcher?.Name);
        var (launcher, recipe, candidates) = ModeDecider.Resolve("Game Center", LauncherCatalog.All, recipes);
        Assert.Null(launcher);
        Assert.Null(recipe);
        Assert.True(candidates.Count > 1);
    }

    [Fact]
    public void Operator_recipe_overrides_embedded()
    {
        var dir = Directory.CreateTempSubdirectory("cpl-recipes-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "wargaming.json"), Recipe("wargaming", "full", "\"full\""));
            File.WriteAllText(Path.Combine(dir, "old.json"), "{ \"Name\": \"старый манифест\" }");
            var log = new List<string>();
            var recipes = ModeDecider.LoadRecipes(log.Add, dir);
            var wgc = Assert.Single(recipes, r => r.Id == "wargaming");
            Assert.Equal(LauncherMode.Full, wgc.Mode);
            Assert.Contains(log, l => l.Contains("перекрывает встроенный"));
            Assert.Contains(log, l => l.Contains("SchemaVersion"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // War Thunder и Delta Force целиком живут в своей папке: пакет не нужен, что бы ни стояло в образе.
    [Theory]
    [InlineData("gaijinnet", "launcher.exe")]
    [InlineData("deltaforce", "df_launcher_global.exe")]
    public void Self_contained_program_needs_no_package(string id, string exe)
    {
        var recipes = ModeDecider.LoadRecipes(null, Path.Combine(Path.GetTempPath(), "cpl-no-such-folder"));
        var launcher = LauncherCatalog.All.Single(l => l.Id == id);
        foreach (var inImage in Enum.GetValues<InImageAnswer>())
        {
            foreach (var place in new[] { LauncherPlacement.SystemDrive, LauncherPlacement.NotFound, LauncherPlacement.GameDisk })
            {
                var v = ModeDecider.Decide(launcher, inImage, recipes, Folder, At(place));
                Assert.Equal(LauncherMode.None, v.Effective);
                Assert.False(v.NeedsConfirm);
                Assert.Empty(v.Warnings);
                Assert.Contains(v.Advice, a => a.Contains("Пакет не нужен") && a.Contains(exe));
            }
        }

        var packed = ModeDecider.Decide(launcher, InImageAnswer.No, recipes, Folder, At(LauncherPlacement.PortableLink));
        Assert.Contains(packed.Warnings, w => w.Contains("он не нужен"));
    }

    [Fact]
    public void Unverified_recipe_cannot_claim_no_package()
    {
        var recipe = Parse(Recipe("wargaming", "none", "\"none\", \"full\"", extra: "\"WithoutPackage\": \"ярлык\","), "wargaming");
        var v = ModeDecider.Decide(Wgc, InImageAnswer.No, [recipe], Folder, At(LauncherPlacement.SystemDrive));
        Assert.Equal(LauncherMode.Full, v.Effective);
    }

    [Fact]
    public void Embedded_recipes_are_valid_v2()
    {
        // Каждый встроенный рецепт v2 читается без ошибок (старые манифесты молча пропускаются).
        var log = new List<string>();
        var recipes = ModeDecider.LoadRecipes(log.Add, Path.Combine(Path.GetTempPath(), "cpl-no-such-folder"));
        // Wargaming проверен живьём 20.12: после отката WGC игру сам не находит — reg, не none.
        var wgc = Assert.Single(recipes, r => r.Id == "wargaming");
        Assert.Equal(LauncherMode.Reg, wgc.Mode);
        Assert.True(wgc.Verified);
        Assert.DoesNotContain(log, l => l.Contains("не прочитан"));
    }

    [Fact]
    public void Catalog_ids_are_unique_slugs()
    {
        var ids = LauncherCatalog.All.Select(l => l.Id).ToList();
        Assert.All(ids, id => Assert.Matches("^[a-z0-9]+$", id));
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }
}

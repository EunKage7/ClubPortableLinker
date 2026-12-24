using ClubPortableLinker;
using Xunit;

namespace ClubPortableLinker.Tests;

public class LestaRecipeTests
{
    // Обычная установка лежит в ProgramData: раньше каталог искал только в Program Files и Lesta не находил.
    [Fact]
    public void Catalog_looks_in_program_data_first()
    {
        var lesta = LauncherCatalog.All.Single(l => l.Id == "lesta");
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Lesta", "GameCenter");
        Assert.Equal(expected, lesta.DefaultDirs[0], ignoreCase: true);
        Assert.Equal("lgc.exe", lesta.MarkerFile);
    }

    // Проверено живьём 24.12.2026 на Tanks Blitz: после отката игру сам не находит.
    [Fact]
    public void Mode_is_verified_reg()
    {
        var lesta = Assert.Single(ModeDecider.LoadRecipes(null, Path.Combine(Path.GetTempPath(), "cpl-no-such-folder")), r => r.Id == "lesta");
        Assert.Equal(LauncherMode.Reg, lesta.Mode);
        Assert.True(lesta.Verified);
    }

    [Theory]
    [InlineData("lesta", "MK.RU.PRODUCTION", "lesta")]
    [InlineData("wargaming", "WOT.EU.PRODUCTION", "wargaming")]
    [InlineData("someone", "X.PRODUCTION", null)]
    public void Game_folder_is_told_apart_by_publisher(string publisher, string id, string? recipe)
    {
        var dir = Directory.CreateTempSubdirectory("cpl-lesta-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "game_info.xml"),
                $"<protocol name=\"game_info\" version=\"2.16\" wgc_publisher_id=\"{publisher}\"><game><id>{id}</id></game></protocol>");
            Assert.Equal(recipe, RecipeGameScanner.Identify(dir, RecipeStore.BuiltIn)?.RecipeId);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("Lesta Game Center", @"D:\x", true)]
    [InlineData("Мир танков", @"D:\x", true)]
    [InlineData("Pack", @"C:\ProgramData\Lesta\GameCenter", true)]
    [InlineData("Pack", @"D:\Games\Celesta", false)]
    [InlineData("Wargaming Game Center", @"C:\ProgramData\Wargaming.net\GameCenter", false)]
    public void Detects_only_lesta(string name, string path, bool expected) =>
        Assert.Equal(expected, AutoPortableBuilder.RecipeDetects(RecipeStore.Require("lesta"), new AppProfile { Name = name }, [path]));
}
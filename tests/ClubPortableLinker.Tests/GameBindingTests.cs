using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Чья это игра: пакет платформы забирает только СВОИ игры. Для платформ с рецептом привязка по
// ID рецепта (тем же правилом Detect, что при сборке), а не по отображаемому имени — раньше
// одна и та же платформа звалась «Epic» в одном сканере и «Epic Games» в другом.
public class GameBindingTests
{
    private static AppProfile Package(string name, params string[] linkSources)
    {
        var profile = new AppProfile { Name = name, PortableRoot = @"D:\Programs\" + name };
        foreach (var source in linkSources)
        {
            profile.Links.Add(new LinkRule { Name = Path.GetFileName(source), Source = source, Target = @"D:\Programs\" + name + @"\Data" });
        }

        return profile;
    }

    [Theory]
    [InlineData("Ubisoft Connect", "ubisoft", true)]
    [InlineData("Ubisoft Connect", "battlenet", false)]
    [InlineData("BattleNet", "battlenet", false)]   // имя без точки и без ссылок — рецепт не узнаёт, см. ниже
    [InlineData("Epic", "epic", true)]
    [InlineData("Epic", "ea", false)]
    [InlineData("EA", "ea", true)]
    public void Disk_game_goes_to_the_package_of_its_recipe(string package, string recipeId, bool expected)
    {
        var recipe = RecipeStore.BuiltIn.Single(r => r.Id == recipeId);
        var game = new DiscoveredGame(recipe.Name, "Игра", @"D:\Games\Игра", null, "тест", [], recipeId);
        var result = GameRegistrar.BelongsToPackage(Package(package), game, RecipeStore.BuiltIn);

        if (package == "BattleNet")
        {
            // Рецепт Battle.net пакет «BattleNet» без ссылок не узнаёт — тогда работает прежнее
            // сравнение по имени платформы, и игра всё равно его.
            Assert.True(result);
            return;
        }

        Assert.Equal(expected, result);
    }

    [Fact]
    public void Package_detected_by_links_takes_games_of_that_recipe_only()
    {
        var battlenet = Package("BattleNet", @"C:\Program Files (x86)\Battle.net", @"C:\ProgramData\Blizzard Entertainment");
        var games = new[]
        {
            new InstalledGame("Battle.net", "StarCraft II", @"D:\Games\StarCraft II", [], "тест", "battlenet"),
            new InstalledGame("Ubisoft Connect", "AC Syndicate", @"D:\Games\ACS", [], "тест", "ubisoft"),
            new InstalledGame("Epic", "Epic Battle Fantasy", @"D:\Games\Epic Battle Fantasy", [], "тест", "epic")
        };

        var ours = PlatformGameScanner.FilterForProfile(battlenet, games, RecipeStore.BuiltIn);

        Assert.Equal("StarCraft II", Assert.Single(ours).Name);
    }

    [Fact]
    public void Ea_game_is_not_taken_by_package_with_appdata_link()
    {
        // Найдено сверкой старого и нового exe на живых пакетах (20.12): прежнее сравнение по
        // словам брало из «EA App» слово «App» и находило его в «AppData» ссылок пакета, так что
        // Apex Legends считалась игрой пакетов Ubisoft, Battle.net и Epic. С --apply её ветка
        // Respawn\Apex уехала бы в чужой пакет.
        var ubisoft = Package("Ubisoft",
            @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher",
            @"%LOCALAPPDATA%\Ubisoft Game Launcher");
        var apex = new DiscoveredGame("EA App", "Apex Legends", @"D:\Games\Apex", "194908", "тест", [], "ea");

        Assert.False(GameRegistrar.BelongsToPackage(ubisoft, apex, RecipeStore.BuiltIn));
    }

    [Fact]
    public void Epic_game_found_on_disk_counts_as_file_based()
    {
        // Раньше это держалось на строке «Epic Games» в списке FileBasedPlatforms.
        var game = new DiscoveredGame("Epic", "rocketleague", @"D:\Games\rocketleague", "Sugar", "тест", [], "epic");
        Assert.True(GameRegistrar.IsFileBased(game));
        Assert.False(GameRegistrar.IsFileBased(game with { Platform = "Ubisoft Connect", RecipeId = "ubisoft" }));
        Assert.True(GameRegistrar.IsFileBased(new DiscoveredGame("Steam", "x", @"D:\x", null, "тест", [])));
    }
}

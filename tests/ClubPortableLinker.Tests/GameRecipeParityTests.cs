using System.Text;
using ClubPortableLinker;
using ClubPortableLinker.Tests.Legacy;

namespace ClubPortableLinker.Tests;

// Игры Ubisoft, EA, Battle.net и Epic теперь ищутся по секции Games рецепта, а не отдельным
// методом на платформу. Переезд обязан быть незаметным: на одном и том же реестре и одних и
// тех же папках рецепт даёт те же игры, пути, ветки для пакета и записи для регистрации, что
// прежний код (GameScannersLegacy — его дословная копия).
//
// Единственное намеренное отличие: игра Epic, найденная на диске, раньше звалась «Epic Games»,
// а в списке платформы — «Epic». Теперь везде имя рецепта («Epic») и привязка по RecipeId.
public class GameRecipeParityTests
{
    private const string Hklm = @"HKEY_LOCAL_MACHINE\SOFTWARE";

    private static LauncherRecipe Recipe(string id) => RecipeStore.BuiltIn.Single(r => r.Id == id);

    // Реестр «как на живой машине»: всё, на чём старые сканеры когда-то спотыкались.
    private static FakeRegistryView LiveLikeRegistry()
    {
        var uninstall = Hklm + @"\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
        return new FakeRegistryView()
            // Ubisoft: путь с прямыми слешами и завершающим «/», плюс запись без пути (не игра).
            .Set(Hklm + @"\WOW6432Node\Ubisoft\Launcher\Installs\1875", "InstallDir", "D:/Games/Assassin's Creed Syndicate/")
            .Set(Hklm + @"\WOW6432Node\Ubisoft\Launcher\Installs\635", "InstallDir", @"D:\Games\Rayman Origins\")
            .Key(Hklm + @"\WOW6432Node\Ubisoft\Launcher\Installs\4311")
            // EA: обе ветки, «Install Dir» и запасное «InstallDir», запись без пути.
            .Set(Hklm + @"\WOW6432Node\EA Games\Apex", "Install Dir", @"D:\Games\Apex\")
            .Set(Hklm + @"\EA Games\Battlefield 1", "InstallDir", @"D:\Games\Battlefield 1")
            .Key(Hklm + @"\WOW6432Node\EA Games\Broken")
            // Battle.net: сам клиент и Agent — не игры; путь SC2 только в Uninstall (по DisplayName).
            .Key(Hklm + @"\WOW6432Node\Blizzard Entertainment\Battle.net\Capabilities")
            .Key(Hklm + @"\WOW6432Node\Blizzard Entertainment\Agent")
            .Key(Hklm + @"\WOW6432Node\Blizzard Entertainment\StarCraft II\Capabilities")
            .Set(Hklm + @"\WOW6432Node\Blizzard Entertainment\Hearthstone", "InstallPath", @"D:\Games\Hearthstone")
            .Set(uninstall + @"\StarCraft II", "DisplayName", "StarCraft II")
            .Set(uninstall + @"\StarCraft II", "InstallLocation", @"D:\Games\StarCraft II\")
            .Set(uninstall + @"\Hearthstone", "InstallLocation", @"E:\Elsewhere\Hearthstone")
            // Чужое рядом — ни один сканер его брать не должен.
            .Set(Hklm + @"\WOW6432Node\GOG.com\Games\1207658924", "path", @"D:\Games\Witcher");
    }

    private static string Describe(InstalledGame game) =>
        $"{game.Platform} | {game.Name} | {game.InstallDir} | {string.Join(" + ", game.RegistryKeys)} | {game.Source}";

    [Theory]
    [InlineData("ubisoft")]
    [InlineData("ea")]
    [InlineData("battlenet")]
    public void Registry_scan_matches_old_code(string id)
    {
        var registry = LiveLikeRegistry();
        var legacy = id switch
        {
            "ubisoft" => GameScannersLegacy.ScanUbisoft(registry),
            "ea" => GameScannersLegacy.ScanEa(registry),
            _ => GameScannersLegacy.ScanBattleNet(registry)
        };

        var log = new List<string>();
        var recipe = RecipeGameScanner.ScanInstalled(Recipe(id), registry, log.Add);

        Assert.NotEmpty(legacy);
        Assert.Equal(legacy.Select(Describe).OrderBy(x => x), recipe.Select(Describe).OrderBy(x => x));
        Assert.All(recipe, game => Assert.Equal(id, game.RecipeId));
        Assert.Empty(log);
    }

    [Fact]
    public void Epic_manifest_scan_matches_old_code()
    {
        var manifests = TempDir();
        File.WriteAllText(Path.Combine(manifests, "A.item"), """{ "DisplayName": "Rocket League", "InstallLocation": "C:\\Program Files\\Epic Games\\rocketleague\\" }""");
        File.WriteAllText(Path.Combine(manifests, "B.item"), """{ "InstallLocation": "D:\\Games\\NoName" }""");
        File.WriteAllText(Path.Combine(manifests, "C.item"), "{ битый json");
        File.WriteAllText(Path.Combine(manifests, "D.txt"), """{ "DisplayName": "не манифест" }""");

        var epic = RecipeStore.Parse("epic.json", RecipeStore.BuiltInText("epic.json")!, builtIn: true, null)!;
        epic.Games!.Files!.Dir = manifests;

        var legacy = GameScannersLegacy.ScanEpic(manifests);
        var recipe = RecipeGameScanner.ScanInstalled(epic, new FakeRegistryView());

        Assert.Single(legacy);
        Assert.Equal(legacy.Select(Describe), recipe.Select(Describe));
    }

    [Fact]
    public void Scan_all_lists_every_recipe_platform_and_keeps_gog()
    {
        var games = PlatformGameScanner.ScanAll(RecipeStore.BuiltIn, LiveLikeRegistry(), null);

        Assert.Equal(2, games.Count(g => g.RecipeId == "ubisoft"));
        Assert.Contains(games, g => g.RecipeId == "ea");
        Assert.Contains(games, g => g.RecipeId == "battlenet" && g.Name == "StarCraft II");
        // GOG рецепта не имеет — его игры по-прежнему находит сканер из кода (на Windows — из
        // настоящего реестра, поэтому здесь только проверяем, что рецептные игры не потерялись).
        Assert.DoesNotContain(games, g => g.Platform == "GOG Galaxy" && g.RecipeId is not null);
    }

    // ── Папка игры на диске ───────────────────────────────────────────────────────

    private static readonly byte[] SyndicateState =
    [
        0xd8, 0x01, 0xd9, 0x11,   // поле 27 = 2265 (DLC)
        0xd8, 0x01, 0xda, 0x11,   // поле 27 = 2266 (DLC)
        0xe0, 0x01, 0xd3, 0x0e,   // поле 28 = 1875 — номер установки
        0xe8, 0x01, 0x01
    ];

    public static IEnumerable<object[]> Folders()
    {
        yield return ["ubisoft-registry"];   // номер знает реестр (папку там уже видели)
        yield return ["ubisoft-state"];      // реестр пуст — номер из uplay_install.state
        yield return ["ubisoft-no-id"];      // номер не определить — записи нет
        yield return ["battlenet-known"];    // sc2 → «StarCraft II»
        yield return ["battlenet-unknown"];  // неизвестный код — имя папки
        yield return ["battlenet-no-cdn"];   // кода нет вовсе — всё равно пишем по имени папки
        yield return ["ea-apex"];            // installerdata.xml просит Respawn\Apex
        yield return ["ea-no-key"];          // без ветки Install Dir — записи нет
        yield return ["epic"];
        yield return ["epic-no-mancpn"];
    }

    [Theory]
    [MemberData(nameof(Folders))]
    public void Disk_identification_matches_old_code(string scenario)
    {
        var root = TempDir();
        var registry = new FakeRegistryView();
        string folder;
        Func<string, DiscoveredGame?> legacy;

        switch (scenario)
        {
            case "ubisoft-registry":
                folder = Dir(root, "Assassin's Creed Syndicate");
                File.WriteAllBytes(Path.Combine(folder, "uplay_install.state"), [0x0a, 0x01, 0x41]);
                registry.Set(Hklm + @"\WOW6432Node\Ubisoft\Launcher\Installs\1875", "InstallDir", folder.Replace('\\', '/') + "/");
                legacy = f => GameScannersLegacy.IdentifyUbisoft(f, registry);
                break;
            case "ubisoft-state":
                folder = Dir(root, "Assassin's Creed Syndicate");
                File.WriteAllBytes(Path.Combine(folder, "uplay_install.state"), SyndicateState);
                legacy = f => GameScannersLegacy.IdentifyUbisoft(f, registry);
                break;
            case "ubisoft-no-id":
                folder = Dir(root, "Some Ubisoft Game");
                File.WriteAllBytes(Path.Combine(folder, "uplay_install.state"), [0x08, 0x01]);
                legacy = f => GameScannersLegacy.IdentifyUbisoft(f, registry);
                break;
            case "battlenet-known":
            case "battlenet-unknown":
            case "battlenet-no-cdn":
                folder = Dir(root, "SC2 Folder");
                var code = scenario == "battlenet-known" ? "tpr/sc2" : scenario == "battlenet-unknown" ? "tpr/zzz" : "";
                File.WriteAllLines(Path.Combine(folder, ".build.info"),
                [
                    "Branch!STRING:0|Active!DEC:1|CDN Path!STRING:0",
                    $"eu|1|{code}"
                ]);
                legacy = GameScannersLegacy.IdentifyBattleNet;
                break;
            case "ea-apex":
            case "ea-no-key":
                folder = Dir(root, "Apex");
                Directory.CreateDirectory(Path.Combine(folder, "__Installer"));
                var key = scenario == "ea-apex"
                    ? """<runtime><launcher><filePath>[HKEY_LOCAL_MACHINE\SOFTWARE\Respawn\Apex\Install Dir]r5apex.exe</filePath></launcher></runtime>"""
                      + """<uninstall>[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{0D5C7F2B-1111-2222-3333-444455556666}]</uninstall>"""
                    : "";
                File.WriteAllText(Path.Combine(folder, "__Installer", "installerdata.xml"),
                    $"""<DiPManifest><contentIDs><contentID>Origin.SFT.50.0000001</contentID></contentIDs><gameTitles><gameTitle locale="en_US">Apex Legends</gameTitle></gameTitles>{key}</DiPManifest>""");
                legacy = GameScannersLegacy.IdentifyEa;
                break;
            default:
                folder = Dir(root, "rocketleague");
                Directory.CreateDirectory(Path.Combine(folder, ".egstore"));
                if (scenario == "epic")
                {
                    File.WriteAllText(Path.Combine(folder, ".egstore", "x.mancpn"), """{ "AppName": "Sugar", "CatalogItemId": "abc" }""");
                }

                legacy = GameScannersLegacy.IdentifyEpic;
                break;
        }

        var log = new List<string>();
        var expected = legacy(folder)!;
        var actual = RecipeGameScanner.Identify(folder, RecipeStore.BuiltIn, registry, log.Add)!;

        if (scenario == "ubisoft-registry" && !OperatingSystem.IsWindows())
        {
            // Старый код сравнивал путь из реестра, переведя в нём «/» в «\», с папкой как есть —
            // на Windows это одно и то же, вне Windows путь «/tmp/…» ломается. Проверяем суть.
            Assert.Equal("1875", actual.GameId);
            return;
        }

        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(expected.Platform == "Epic Games" ? "Epic" : expected.Platform, actual.Platform);
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.InstallDir, actual.InstallDir);
        Assert.Equal(expected.GameId, actual.GameId);
        Assert.Equal(expected.Evidence, actual.Evidence);
        Assert.Equal(
            expected.RegistryPlan.Select(v => $"{v.Key} | {v.Name} = {v.Value}"),
            actual.RegistryPlan.Select(v => $"{v.Key} | {v.Name} = {v.Value}"));
        Assert.NotNull(actual.RecipeId);
        Assert.Empty(log);
    }

    [Fact]
    public void Blizzard_product_names_moved_to_recipe_without_loss()
    {
        var names = Recipe("battlenet").Games!.OnDisk!.IdNames;
        Assert.Equal(GameScannersLegacy.BlizzardProductNames.OrderBy(p => p.Key), names.OrderBy(p => p.Key));
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cpl-games-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Dir(string root, string name)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }
}

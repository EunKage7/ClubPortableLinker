using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Игры Ubisoft, EA, Battle.net и Epic по секции Games рецепта: в реестре и в папке на диске.
// Ожидания сняты 24.12.2026, когда рецепты давали ровно то же, что прежние сканеры в коде.
public class GameRecipeTests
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

    private const string Wow = Hklm + @"\WOW6432Node";
    private const string Uninstall = Wow + @"\Microsoft\Windows\CurrentVersion\Uninstall";

    [Theory]
    [InlineData("ubisoft",
        @"Ubisoft Connect | Assassin's Creed Syndicate | D:\Games\Assassin's Creed Syndicate | " + Wow + @"\Ubisoft\Launcher\Installs\1875 | реестр Ubisoft Launcher\Installs",
        @"Ubisoft Connect | Rayman Origins | D:\Games\Rayman Origins | " + Wow + @"\Ubisoft\Launcher\Installs\635 | реестр Ubisoft Launcher\Installs")]
    [InlineData("ea",
        @"EA App | Apex | D:\Games\Apex | " + Wow + @"\EA Games\Apex | реестр EA Games",
        @"EA App | Battlefield 1 | D:\Games\Battlefield 1 | " + Hklm + @"\EA Games\Battlefield 1 | реестр EA Games",
        @"EA App | Broken |  | " + Wow + @"\EA Games\Broken | реестр EA Games")]
    [InlineData("battlenet",
        @"Battle.net | Hearthstone | D:\Games\Hearthstone | " + Wow + @"\Blizzard Entertainment\Hearthstone + " + Uninstall + @"\Hearthstone | реестр Blizzard Entertainment + запись Uninstall",
        @"Battle.net | StarCraft II | D:\Games\StarCraft II | " + Wow + @"\Blizzard Entertainment\StarCraft II + " + Uninstall + @"\StarCraft II | реестр Blizzard Entertainment + запись Uninstall")]
    public void Registry_scan_finds_games(string id, params string[] expected)
    {
        var log = new List<string>();
        var games = RecipeGameScanner.ScanInstalled(Recipe(id), LiveLikeRegistry(), log.Add);

        Assert.Equal(expected, games.Select(Describe).OrderBy(x => x, StringComparer.Ordinal));
        Assert.All(games, game => Assert.Equal(id, game.RecipeId));
        Assert.Empty(log);
    }

    [Fact]
    public void Epic_manifest_scan_skips_broken_and_nameless()
    {
        var manifests = TempDir();
        File.WriteAllText(Path.Combine(manifests, "A.item"), """{ "DisplayName": "Rocket League", "InstallLocation": "C:\\Program Files\\Epic Games\\rocketleague\\" }""");
        File.WriteAllText(Path.Combine(manifests, "B.item"), """{ "InstallLocation": "D:\\Games\\NoName" }""");
        File.WriteAllText(Path.Combine(manifests, "C.item"), "{ битый json");
        File.WriteAllText(Path.Combine(manifests, "D.txt"), """{ "DisplayName": "не манифест" }""");

        var epic = RecipeStore.Parse("epic.json", RecipeStore.BuiltInText("epic.json")!, builtIn: true, null)!;
        epic.Games!.Files!.Dir = manifests;

        Assert.Equal([@"Epic | Rocket League | C:\Program Files\Epic Games\rocketleague |  | манифест A.item"],
            RecipeGameScanner.ScanInstalled(epic, new FakeRegistryView()).Select(Describe));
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
    public void Folder_on_disk_is_identified(string scenario)
    {
        var root = TempDir();
        var registry = new FakeRegistryView();
        string folder;

        switch (scenario)
        {
            case "ubisoft-registry":
                folder = Dir(root, "Assassin's Creed Syndicate");
                File.WriteAllBytes(Path.Combine(folder, "uplay_install.state"), [0x0a, 0x01, 0x41]);
                registry.Set(Hklm + @"\WOW6432Node\Ubisoft\Launcher\Installs\1875", "InstallDir", folder.Replace('\\', '/') + "/");
                break;
            case "ubisoft-state":
                folder = Dir(root, "Assassin's Creed Syndicate");
                File.WriteAllBytes(Path.Combine(folder, "uplay_install.state"), SyndicateState);
                break;
            case "ubisoft-no-id":
                folder = Dir(root, "Some Ubisoft Game");
                File.WriteAllBytes(Path.Combine(folder, "uplay_install.state"), [0x08, 0x01]);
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
                break;
            default:
                folder = Dir(root, "rocketleague");
                Directory.CreateDirectory(Path.Combine(folder, ".egstore"));
                if (scenario == "epic")
                {
                    File.WriteAllText(Path.Combine(folder, ".egstore", "x.mancpn"), """{ "AppName": "Sugar", "CatalogItemId": "abc" }""");
                }

                break;
        }

        var log = new List<string>();
        var actual = RecipeGameScanner.Identify(folder, RecipeStore.BuiltIn, registry, log.Add)!;
        Assert.NotNull(actual);

        const string blizzard = Wow + @"\Blizzard Entertainment\", apex = Hklm + @"\Respawn\Apex";
        var ubisoft = Wow + @"\Ubisoft\Launcher\Installs\1875 | InstallDir = " + folder.Replace('\\', '/') + "/";
        (string Game, string[] Registry) expected = scenario switch
        {
            "ubisoft-registry" or "ubisoft-state" => ("Ubisoft Connect | Assassin's Creed Syndicate | 1875 | uplay_install.state, ID 1875", [ubisoft]),
            "ubisoft-no-id" => ("Ubisoft Connect | Some Ubisoft Game |  | uplay_install.state (ID не определён)", []),
            "battlenet-known" => ("Battle.net | StarCraft II | sc2 | .build.info, продукт sc2", [blizzard + "StarCraft II | InstallPath = " + folder]),
            "battlenet-unknown" => ("Battle.net | SC2 Folder | zzz | .build.info, продукт zzz", [blizzard + "SC2 Folder | InstallPath = " + folder]),
            "battlenet-no-cdn" => ("Battle.net | SC2 Folder |  | .build.info", [blizzard + "SC2 Folder | InstallPath = " + folder]),
            "ea-apex" => ("EA App | Apex Legends | Origin.SFT.50.0000001 | installerdata.xml, contentID Origin.SFT.50.0000001",
                [$"{apex} | Install Dir = {folder}\\", $"{apex} | DisplayName = Apex Legends", $"{apex} | Product GUID = {{0D5C7F2B-1111-2222-3333-444455556666}}"]),
            "ea-no-key" => ("EA App | Apex Legends | Origin.SFT.50.0000001 | installerdata.xml, contentID Origin.SFT.50.0000001", []),
            "epic" => ("Epic | rocketleague | Sugar | .egstore, AppName Sugar", []),
            _ => ("Epic | rocketleague |  | .egstore", [])
        };

        Assert.Equal(expected.Game, $"{actual.Platform} | {actual.Name} | {actual.GameId} | {actual.Evidence}");
        Assert.Equal(folder, actual.InstallDir);
        Assert.Equal(expected.Registry, actual.RegistryPlan.Select(v => $"{v.Key} | {v.Name} = {v.Value}"));
        Assert.NotNull(actual.RecipeId);
        Assert.Empty(log);
    }

    [Theory]
    [InlineData("sc2", "StarCraft II")]
    [InlineData("w3", "Warcraft III")]
    [InlineData("fenris", "Diablo IV")]
    [InlineData("viper", "Call of Duty Black Ops 4")]
    public void Blizzard_product_codes_have_names(string code, string name)
    {
        var names = Recipe("battlenet").Games!.OnDisk!.IdNames;
        Assert.Equal(16, names.Count);
        Assert.Equal(name, names[code]);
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

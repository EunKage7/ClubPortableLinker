using ClubPortableLinker;
using Xunit;

namespace ClubPortableLinker.Tests;

// Рецепты Ubisoft, EA, Battle.net и Epic: что узнаётся, что нет, какие папки, ветки и запускатель.
// Ожидания сняты 24.12.2026, когда рецепты давали ровно то же, что прежние правила в коде.
public class RecipeLauncherTests
{
    // Имена, пути и ссылки, на которых старые Is* уже ошибались (или могли): «Assassin's Creed
    // Origins» ≠ EA, «Battlefield» ≠ Battle.net, «Epic Battle Fantasy» ≠ Epic, «Steam» ≠ EA…
    private static readonly string[] Names =
    [
        "Epic", "epic", "Epic Games", "Epic Games Launcher", "EpicLoot", "Epic Battle Fantasy", "Epica",
        "Battle.net", "BattleNet", "Battlefield 2042", "Blizzard", "Blizzard Arcade", "Battlestate",
        "EA", "ea", "EA App", "EA Desktop", "EADesktop", "Origin", "Assassin's Creed Origins", "Electronic Arts",
        "Steam", "Team", "Sea of Thieves", "Ubisoft", "Ubisoft Connect", "Uplay", "UbisoftConnect", "Far Cry 6",
        "GOG Galaxy", "Wargaming", "", "Pack"
    ];

    private static readonly string[] Paths =
    [
        @"C:\Program Files\Epic Games", @"C:\Program Files (x86)\Epic Games\Launcher",
        @"C:\Users\u\AppData\Local\EpicGamesLauncher", @"C:\Users\u\AppData\Local\com.epicgames.eglv2", @"D:\Games\Epic Battle Fantasy 5",
        @"C:\Program Files (x86)\Battle.net", @"C:\ProgramData\Blizzard Entertainment", @"D:\Games\Battlefield 2042",
        @"C:\Program Files\Electronic Arts\EA Desktop", @"C:\ProgramData\Electronic Arts", @"D:\Games\Electronic Arts Games",
        @"C:\Program Files\EA Games\Apex", @"D:\Games\Assassin's Creed Origins",
        @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher", @"D:\Games\Ubisoft\Far Cry 6",
        @"C:\Program Files (x86)\Steam", @"D:\Programs\Pack"
    ];

    // «путь» узнаётся и как папка сборки, и как источник ссылки; «цель» — ещё и как цель ссылки.
    [Theory]
    [InlineData("epic", "Epic|epic|Epic Games|Epic Games Launcher",
        @"C:\Program Files\Epic Games|C:\Program Files (x86)\Epic Games\Launcher|C:\Users\u\AppData\Local\EpicGamesLauncher|C:\Users\u\AppData\Local\com.epicgames.eglv2", "")]
    [InlineData("battlenet", "Battle.net|Blizzard|Blizzard Arcade",
        @"C:\Program Files (x86)\Battle.net|C:\ProgramData\Blizzard Entertainment", "")]
    [InlineData("ea", "EA|ea|EA App|EA Desktop|Origin|Electronic Arts",
        @"C:\Program Files\Electronic Arts\EA Desktop|C:\ProgramData\Electronic Arts", "")]
    [InlineData("ubisoft", "Ubisoft|Ubisoft Connect|Uplay|UbisoftConnect",
        @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher|D:\Games\Ubisoft\Far Cry 6",
        @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher|D:\Games\Ubisoft\Far Cry 6")]
    public void Recipe_recognizes_only_its_launcher(string id, string names, string paths, string targets)
    {
        var recipe = RecipeStore.Require(id);
        string[] Split(string value) => value.Split('|', StringSplitOptions.RemoveEmptyEntries);
        AppProfile Linked(string source, string target)
        {
            var profile = new AppProfile { Name = "Pack" };
            profile.Links.Add(new LinkRule { Name = "x", Source = source, Target = target });
            return profile;
        }

        Assert.Equal(Split(names), Names.Where(n => AutoPortableBuilder.RecipeDetects(recipe, new AppProfile { Name = n }, [])));
        Assert.Equal(Split(paths), Paths.Where(p => AutoPortableBuilder.RecipeDetects(recipe, new AppProfile { Name = "Pack" }, [p])));
        Assert.Equal(Split(paths), Paths.Where(p => AutoPortableBuilder.RecipeDetects(recipe, Linked(p, @"{portableRoot}\Data\x"), [])));
        Assert.Equal(Split(targets), Paths.Where(p => AutoPortableBuilder.RecipeDetects(recipe, Linked(@"C:\Some\Where", p), [])));
    }

    // exe лежит в поддельной установке. Папки данных зависят от ПК (есть — попадут в пакет),
    // поэтому проверяем, что лишних среди них нет.
    [Theory]
    [InlineData("epic", @"Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe", "Epic Games", "Epic",
        "Epic|EpicGamesLauncher|UnrealEngine|com.epicgames.eglv2")]
    [InlineData("epic", @"Epic Games\Launcher\EpicGamesLauncher.exe", "Epic Games", "Epic",
        "Epic|EpicGamesLauncher|UnrealEngine|com.epicgames.eglv2")]
    [InlineData("battlenet", @"Battle.net\Battle.net.exe", "Battle.net", "Battle.net", "Battle.net|Blizzard Entertainment")]
    [InlineData("ea", @"Electronic Arts\EA Desktop\EA Desktop\EADesktop.exe", @"Electronic Arts\EA Desktop\EA Desktop", "EA",
        "EA Desktop|Electronic Arts")]
    [InlineData("ubisoft", @"Ubisoft\Ubisoft Game Launcher\UbisoftConnect.exe", @"Ubisoft\Ubisoft Game Launcher", "Ubisoft Connect",
        "Ubisoft|Ubisoft Game Launcher")]
    public void Recipe_takes_program_folder_and_its_own_data(string id, string exeRelative, string program, string batchName, string data)
    {
        var temp = Path.Combine(Path.GetTempPath(), "cpl-recipe-" + Guid.NewGuid().ToString("N"));
        try
        {
            var exe = Path.Combine(temp, exeRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
            File.WriteAllBytes(exe, [0x4D, 0x5A]);

            var profile = new AppProfile { Name = "Pack", PortableRoot = @"D:\Programs\Pack" };
            Assert.True(AutoPortableBuilder.AddRecipeRules(RecipeStore.Require(id), profile, [Path.Combine(temp, exeRelative.Split('\\')[0])], _ => { }));

            Assert.Equal(Path.Combine(temp, program), profile.Links[0].Source);
            Assert.All(profile.Links.Skip(1), link =>
            {
                Assert.Contains(Path.GetFileName(link.Source), data.Split('|'));
                Assert.Equal(PackageLayout.TargetToken(link.Source), link.Target);
            });
            var batch = Assert.Single(profile.Batches);
            Assert.Equal((batchName, @"{portableRoot}\Run.bat", exe, "%*", Path.GetDirectoryName(exe)),
                (batch.Name, batch.Path, batch.TargetExe, batch.Arguments, batch.WorkingDirectory));
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { /* временная папка */ }
        }
    }

    [Fact]
    public void Registry_export_is_only_the_launchers_own_branches()
    {
        void Check(string id, params string[] keys) => Assert.Equal(keys, RecipeStore.Require(id).Registry.Export);
        const string user = @"HKEY_CURRENT_USER\SOFTWARE\", machine = @"HKEY_LOCAL_MACHINE\SOFTWARE\", wow = machine + @"WOW6432Node\";
        Check("epic", user + "Epic Games", user + "EpicGames", machine + "Epic Games", wow + "Epic Games");
        Check("battlenet", user + "Blizzard Entertainment", machine + "Blizzard Entertainment", wow + "Blizzard Entertainment");
        Check("ea", user + "Electronic Arts", machine + "Electronic Arts", wow + "Electronic Arts", wow + "EA Games", wow + "Origin");
        Check("ubisoft", user + "Ubisoft", machine + "Ubisoft", wow + "Ubisoft");
    }

    // Порядок спецификаций = порядок блоков в PreRun.
    [Fact]
    public void Library_blocks_keep_their_order() =>
        Assert.Equal(["Ubisoft", "BattleNet", "EA", "Epic", "EVE"], AutoPortableBuilder.LibrarySpecs.Select(s => s.Id));

    [Theory]
    [InlineData("Ubisoft", "Ubisoft")]
    [InlineData("BattleNet", "battlenet")]
    [InlineData("EA", "ea")]
    [InlineData("Epic", "epic")]
    public void Library_applies_to_the_same_confirmed_platform(string specId, string recipeId)
    {
        var spec = AutoPortableBuilder.LibrarySpecs.Single(s => s.Id == specId);
        var confirmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { recipeId };
        Assert.True(spec.Applies(new AppProfile(), [], confirmed));
        Assert.False(spec.Applies(new AppProfile(), [], new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Steam" }));
    }

    [Fact]
    public void Catalog_lists_launchers_with_default_folders()
    {
        string PF(params string[] p) => Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), .. p]);
        string PFx86(params string[] p) => Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), .. p]);
        var expected = new[]
        {
            new KnownLauncher("Epic", "Epic Games Launcher", [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Epic Games", "Launcher"), PF("Epic Games"), PFx86("Epic Games")]),
            new KnownLauncher("Battle.net", "Blizzard Battle.net", [PFx86("Battle.net"), PF("Battle.net")]),
            new KnownLauncher("EA App", "EA Desktop (бывш. Origin)", [PF("Electronic Arts", "EA Desktop"), PFx86("Electronic Arts", "EA Desktop")]),
            new KnownLauncher("Ubisoft Connect", "Ubisoft Connect (Uplay)", [PFx86("Ubisoft", "Ubisoft Game Launcher"), PF("Ubisoft", "Ubisoft Game Launcher")])
        };

        var names = LauncherCatalog.All.Select(l => l.Name).ToList();
        Assert.Equal(1, names.IndexOf("Epic"));
        foreach (var want in expected)
        {
            var got = LauncherCatalog.All.Single(l => l.Name == want.Name);
            Assert.Equal(want.Hint, got.Hint);
            Assert.Equal(want.DefaultDirs, got.DefaultDirs);
            Assert.Equal(want.Notes, got.Notes);
            Assert.Equal(want.MarkerFile, got.MarkerFile);
        }

        Assert.Equal(["Epic", "Battle.net", "EA App", "Ubisoft Connect"], names.Skip(1).Take(4));
    }
}

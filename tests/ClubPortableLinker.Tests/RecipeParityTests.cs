using System.Text;
using ClubPortableLinker;
using Xunit;

namespace ClubPortableLinker.Tests;

// Golden-тесты миграции Ubisoft/EA/Battle.net/Epic в рецепты: рецепт обязан давать ровно то же,
// что прежние захардкоженные правила (AutoPortableBuilder.Legacy.cs). Когда паритет подтверждён
// на живом ПК, Legacy и этот файл удаляются вместе.
public class RecipeParityTests
{
    public static IEnumerable<object[]> Launchers() =>
    [
        ["epic"], ["battlenet"], ["ea"], ["ubisoft"]
    ];

    private static Func<AppProfile, IEnumerable<string>, bool> LegacyDetect(string id) => id switch
    {
        "epic" => AutoPortableBuilder.LegacyIsEpic,
        "battlenet" => AutoPortableBuilder.LegacyIsBattleNet,
        "ea" => AutoPortableBuilder.LegacyIsEa,
        "ubisoft" => AutoPortableBuilder.LegacyIsUbisoft,
        _ => throw new ArgumentException(id)
    };

    private static Func<AppProfile, IReadOnlyCollection<string>, Action<string>, bool> LegacyRules(string id) => id switch
    {
        "epic" => AutoPortableBuilder.LegacyAddEpicRules,
        "battlenet" => AutoPortableBuilder.LegacyAddBattleNetRules,
        "ea" => AutoPortableBuilder.LegacyAddEaRules,
        "ubisoft" => AutoPortableBuilder.LegacyAddUbisoftRules,
        _ => throw new ArgumentException(id)
    };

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
        @"C:\Users\u\AppData\Local\EpicGamesLauncher", @"D:\Games\Epic Battle Fantasy 5",
        @"C:\Program Files (x86)\Battle.net", @"C:\ProgramData\Blizzard Entertainment", @"D:\Games\Battlefield 2042",
        @"C:\Program Files\Electronic Arts\EA Desktop", @"C:\ProgramData\Electronic Arts", @"D:\Games\Electronic Arts Games",
        @"C:\Program Files\EA Games\Apex", @"D:\Games\Assassin's Creed Origins",
        @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher", @"D:\Games\Ubisoft\Far Cry 6",
        @"C:\Program Files (x86)\Steam", @"D:\Programs\Pack"
    ];

    [Theory]
    [MemberData(nameof(Launchers))]
    public void Detection_matches_legacy(string id)
    {
        var recipe = RecipeStore.Require(id);
        var legacy = LegacyDetect(id);
        var mismatches = new List<string>();

        void Check(AppProfile profile, string[] paths, string what)
        {
            var expected = legacy(profile, paths);
            var actual = AutoPortableBuilder.RecipeDetects(recipe, profile, paths);
            if (expected != actual)
            {
                mismatches.Add($"{what}: legacy={expected}, recipe={actual}");
            }
        }

        foreach (var name in Names)
        {
            Check(new AppProfile { Name = name }, [], $"name «{name}»");
        }

        foreach (var path in Paths)
        {
            Check(new AppProfile { Name = "Pack" }, [path], $"path «{path}»");

            var linked = new AppProfile { Name = "Pack" };
            linked.Links.Add(new LinkRule { Name = "x", Source = path, Target = @"{portableRoot}\Data\x" });
            Check(linked, [], $"link source «{path}»");

            var targeted = new AppProfile { Name = "Pack" };
            targeted.Links.Add(new LinkRule { Name = "x", Source = @"C:\Some\Where", Target = path });
            Check(targeted, [], $"link target «{path}»");
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }

    // exe лаунчера лежит в поддельной установке во временной папке (FindNamedExe ищет в paths
    // первым делом), остальные папки — реальные на этом ПК: обе реализации видят одно и то же.
    [Theory]
    [InlineData("epic", @"Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe")]
    [InlineData("battlenet", @"Battle.net\Battle.net.exe")]
    [InlineData("ea", @"Electronic Arts\EA Desktop\EA Desktop\EADesktop.exe")]
    [InlineData("ubisoft", @"Ubisoft\Ubisoft Game Launcher\UbisoftConnect.exe")]
    [InlineData("ubisoft", @"Ubisoft\Ubisoft Game Launcher\upc.exe")]
    public void Rules_match_legacy(string id, string exeRelative)
    {
        var temp = Path.Combine(Path.GetTempPath(), "cpl-parity-" + Guid.NewGuid().ToString("N"));
        try
        {
            var exe = Path.Combine(temp, exeRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
            File.WriteAllBytes(exe, [0x4D, 0x5A]);
            var top = Path.Combine(temp, exeRelative.Split('\\')[0]);
            string[] paths = [top];

            var legacyProfile = new AppProfile { Name = "Pack", PortableRoot = @"D:\Programs\Pack" };
            var legacyLog = new List<string>();
            var legacyOk = LegacyRules(id)(legacyProfile, paths, legacyLog.Add);

            var recipeProfile = new AppProfile { Name = "Pack", PortableRoot = @"D:\Programs\Pack" };
            var recipeOk = AutoPortableBuilder.AddRecipeRules(RecipeStore.Require(id), recipeProfile, paths, _ => { });

            Assert.True(legacyOk);
            Assert.Equal(legacyOk, recipeOk);
            Assert.Equal(Describe(legacyProfile), Describe(recipeProfile));
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { /* временная папка */ }
        }
    }

    [Theory]
    [MemberData(nameof(Launchers))]
    public void Rules_do_nothing_when_exe_is_missing_like_legacy(string id)
    {
        var temp = Path.Combine(Path.GetTempPath(), "cpl-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            // На ПК лаунчер может стоять — тогда обе реализации найдут его в Program Files.
            var legacyProfile = new AppProfile { Name = "Pack" };
            var recipeProfile = new AppProfile { Name = "Pack" };
            var legacyOk = LegacyRules(id)(legacyProfile, [temp], _ => { });
            var recipeOk = AutoPortableBuilder.AddRecipeRules(RecipeStore.Require(id), recipeProfile, [temp], _ => { });
            Assert.Equal(legacyOk, recipeOk);
            Assert.Equal(Describe(legacyProfile), Describe(recipeProfile));
        }
        finally
        {
            Directory.Delete(temp, true);
        }
    }

    private static string Describe(AppProfile profile)
    {
        var sb = new StringBuilder();
        foreach (var link in profile.Links)
        {
            sb.AppendLine($"link {link.Name} | {link.Source} -> {link.Target} | {link.Kind} | {link.OverwriteEmptySource} | {link.ExistingSourceAction}");
        }

        foreach (var batch in profile.Batches)
        {
            sb.AppendLine($"batch {batch.Name} | {batch.Path} | {batch.TargetExe} | {batch.Arguments} | {batch.WorkingDirectory}");
        }

        return sb.ToString();
    }

    [Fact]
    public void Registry_export_matches_legacy()
    {
        Assert.Equal(AutoPortableBuilder.LegacyEpicRegistry, RecipeStore.Require("epic").Registry.Export);
        Assert.Equal(AutoPortableBuilder.LegacyBattleNetRegistry, RecipeStore.Require("battlenet").Registry.Export);
        Assert.Equal(AutoPortableBuilder.LegacyEaRegistry, RecipeStore.Require("ea").Registry.Export);
        Assert.Equal(AutoPortableBuilder.LegacyUbisoftRegistry, RecipeStore.Require("ubisoft").Registry.Export);
    }

    [Fact]
    public void Library_specs_match_legacy_byte_for_byte()
    {
        foreach (var legacy in AutoPortableBuilder.LegacyLibrarySpecs)
        {
            var current = AutoPortableBuilder.LibrarySpecs.Single(s => s.Id == legacy.Id);
            Assert.Equal(legacy.OwnFolders, current.OwnFolders);
            Assert.Equal(Normalize(legacy.Script), Normalize(current.Script));
            Assert.Equal(AutoPortableBuilder.LibraryBlockLines(legacy), AutoPortableBuilder.LibraryBlockLines(current));
            Assert.Equal(AutoPortableBuilder.LibraryScriptName(legacy), AutoPortableBuilder.LibraryScriptName(current));
        }

        // Порядок спецификаций = порядок блоков в PreRun.
        Assert.Equal(["Ubisoft", "BattleNet", "EA", "Epic", "EVE"], AutoPortableBuilder.LibrarySpecs.Select(s => s.Id));
    }

    [Theory]
    [InlineData("Ubisoft", "Ubisoft")]
    [InlineData("BattleNet", "battlenet")]
    [InlineData("EA", "ea")]
    [InlineData("Epic", "epic")]
    public void Library_applies_to_the_same_confirmed_platform(string specId, string recipeId)
    {
        var spec = AutoPortableBuilder.LibrarySpecs.Single(s => s.Id == specId);
        var legacy = AutoPortableBuilder.LegacyLibrarySpecs.Single(s => s.Id == specId);
        var confirmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { recipeId };
        Assert.True(spec.Applies(new AppProfile(), [], confirmed));
        Assert.True(legacy.Applies(new AppProfile(), [], confirmed));
        Assert.False(spec.Applies(new AppProfile(), [], new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Steam" }));
    }

    private static string Normalize(string script) => script.Replace("\r\n", "\n");

    [Fact]
    public void Catalog_matches_legacy()
    {
        string PF(params string[] p) => Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), .. p]);
        string PFx86(params string[] p) => Path.Combine([Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), .. p]);
        var expected = new[]
        {
            new KnownLauncher("Epic", "Epic Games Launcher", [PF("Epic Games"), PFx86("Epic Games")]),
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

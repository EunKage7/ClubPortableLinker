using System.Diagnostics;
using System.Text;
using ClubPortableLinker;
using Xunit;

namespace ClubPortableLinker.Tests;

// Запись игр в файл лаунчера (Games.Write с File). На этом ПК пишет C#, на клиенте — скрипт
// Games-<id>.ps1 в Windows PowerShell 5.1; результат обязан совпасть.
public class GameFileWriterTests
{
    private static LauncherRecipe Recipe(string id) => RecipeStore.BuiltIn.Single(r => r.Id == id);

    private static RecipeRegistryWrite Write(string id) => GameFileWriter.FileWrite(Recipe(id))!;

    private const string Settings =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<protocol version=\"3.26\" name=\"preferences\">\r\n    <application>\r\n" +
        "        <games_manager>\r\n            <games>\r\n                <game>\r\n                    <working_dir>D:\\Games\\Old</working_dir>\r\n" +
        "                    <auto_update>true</auto_update>\r\n                </game>\r\n            </games>\r\n" +
        "            <default_install_path>D:\\Games</default_install_path>\r\n        </games_manager>\r\n    </application>\r\n</protocol>\r\n";

    [Fact]
    public void Only_launchers_with_file_write_are_supported() =>
        Assert.Equal(["lesta", "wargaming"], RecipeStore.BuiltIn.Where(GameFileWriter.Supports).Select(r => r.Id).Order());

    [Fact]
    public void Adds_missing_game_and_keeps_the_rest()
    {
        var (text, added) = GameFileWriter.Insert(Settings, Write("lesta"), [@"D:\Games\old\", @"D:\Games\Tom & Jerry", @"D:/Games/Tom & Jerry/"]);

        Assert.Equal([@"D:\Games\Tom & Jerry"], added);
        Assert.Equal([@"D:\Games\Old", @"D:\Games\Tom & Jerry"], GameFileWriter.Read(text, Write("lesta")));
        Assert.Contains("<auto_update>true</auto_update>", text);
        Assert.Contains(@"<default_install_path>D:\Games</default_install_path>", text);
    }

    // Живой случай 24.12.2026: корень «D:\» терял слеш, и лаунчеру уходил путь «D:Games\…».
    [Fact]
    public void Path_without_full_root_is_never_written() =>
        Assert.Empty(GameFileWriter.Insert(Settings, Write("lesta"), [@"D:Games\X", @"Games\X", ""]).Added);

    [Fact]
    public void Scan_of_a_drive_root_gives_full_paths()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.All(DiskGameScanner.Scan([root]), g => Assert.True(Path.IsPathFullyQualified(g.InstallDir), g.InstallDir));
    }

    [Fact]
    public void Nothing_to_add_leaves_text_untouched() =>
        Assert.Same(Settings, GameFileWriter.Insert(Settings, Write("lesta"), [@"D:\Games\Old"]).Text);

    [Theory]
    [InlineData("<other/>")]
    [InlineData("<!DOCTYPE protocol [<!ENTITY x SYSTEM \"file:///c:/x\">]><protocol/>")]
    [InlineData("не xml")]
    public void Unknown_file_is_refused(string text) =>
        Assert.Throws<System.Xml.XmlException>(() => GameFileWriter.Insert(text, Write("lesta"), [@"D:\Games\X"]));

    [Theory]
    [InlineData("AppendUnder", "games")]
    [InlineData("AppendUnder", "/protocol/x[1]")]
    [InlineData("UniqueBy", "a or b")]
    [InlineData("Element", "<game/>")]
    [InlineData("Element", "<game><working_dir>{dir}</game>")]
    [InlineData("Create", "<other/>")]
    [InlineData("Format", "ini")]
    public void Bad_file_write_is_a_problem(string field, string value)
    {
        var good = Write("lesta");
        var write = new RecipeRegistryWrite
        {
            File = good.File, Format = good.Format, AppendUnder = good.AppendUnder, Element = good.Element, UniqueBy = good.UniqueBy, Create = good.Create
        };
        Assert.Null(GameFileWriter.Problem(write));
        typeof(RecipeRegistryWrite).GetProperty(field)!.SetValue(write, value);
        Assert.NotNull(GameFileWriter.Problem(write));
    }

    // Общая площадка: «игровой диск» с играми двух издателей и «ProgramData» лаунчера.
    private static void WithPc(string id, string? settings, Action<string, string, string> body)
    {
        var root = Directory.CreateTempSubdirectory("cpl-gamefile-").FullName;
        try
        {
            var data = Path.Combine(root, "ProgramData");
            var file = Write(id).File!.Replace("%ProgramData%", data);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (settings is not null)
            {
                File.WriteAllText(file, settings, new UTF8Encoding(false));
            }

            var disk = Path.Combine(root, "disk");
            foreach (var (folder, publisher) in new[]
                     {
                         (@"Games\Танки O'Neil & Co", "lesta"), (@"Games\WoT", "wargaming"), ("Blitz", "lesta"), (@"Games\Tools\Deep\Copy", "lesta"), (@"Backup\.old", "lesta")
                     })
            {
                Directory.CreateDirectory(Path.Combine(disk, folder));
                File.WriteAllText(Path.Combine(disk, folder, "game_info.xml"), $"<protocol name=\"game_info\" wgc_publisher_id=\"{publisher}\"/>");
            }

            body(disk, data, file);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static string RunClient(string id, string disk, string programData)
    {
        var script = Path.Combine(programData, "client.ps1");
        // Настоящий лаунчер на ПК разработчика может быть открыт — в тесте его имя подменяем.
        var text = GameFileWriter.ClientScript(Recipe(id)).Replace("$Processes = @('", "$Processes = @('cpl-none-");
        File.WriteAllText(script, text, new UTF8Encoding(true));
        var start = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" \"{disk}\"")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true
        };
        start.Environment["ProgramData"] = programData;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit(60000);
        Assert.Equal(0, process.ExitCode);
        return output.Result + errors;
    }

    [Theory]
    [InlineData("lesta", Settings)]
    [InlineData("lesta", null)]
    [InlineData("wargaming", Settings)]
    public void Client_script_writes_the_same_file_as_linker(string id, string? settings) => WithPc(id, settings, (disk, data, file) =>
    {
        var found = DiskGameScanner.Scan([disk]).Where(g => g.RecipeId == id).Select(g => g.InstallDir).ToList();
        Assert.Equal(id == "lesta" ? 2 : 1, found.Count);
        var expected = GameFileWriter.Insert(settings ?? Write(id).Create!, Write(id), found).Text;

        Assert.Equal("", RunClient(id, disk, data).Trim());
        var first = File.ReadAllBytes(file);
        var games = GameFileWriter.Read(File.ReadAllText(file), Write(id));
        Assert.Equal(GameFileWriter.Read(expected, Write(id)).Order(), games.Order());
        if (found.Count == 1)
        {
            Assert.Equal(expected, File.ReadAllText(file));
        }

        // Второй запуск ничего не меняет.
        RunClient(id, disk, data);
        Assert.Equal(first, File.ReadAllBytes(file));
    });

    [Fact]
    public void Client_script_does_not_invent_wargaming_settings() => WithPc("wargaming", null, (disk, data, file) =>
    {
        RunClient("wargaming", disk, data);
        Assert.False(File.Exists(file));
    });

    [Fact]
    public void Client_script_leaves_broken_settings_alone() => WithPc("lesta", "<protocol><oops>", (disk, data, file) =>
    {
        RunClient("lesta", disk, data);
        Assert.Equal("<protocol><oops>", File.ReadAllText(file));
    });

    [Fact]
    public void Rollback_removes_games_only()
    {
        var text = GameFileWriter.RemoveAll(Settings, Write("lesta"));
        Assert.Empty(GameFileWriter.Read(text, Write("lesta")));
        Assert.Contains(@"<default_install_path>D:\Games</default_install_path>", text);
    }

    [Fact]
    public void Light_package_has_no_links_and_calls_the_script()
    {
        var root = Directory.CreateTempSubdirectory("cpl-light-").FullName;
        try
        {
            var launcher = Directory.CreateDirectory(Path.Combine(root, "launcher")).FullName;
            File.WriteAllText(Path.Combine(launcher, "lgc.exe"), "x");
            var package = Path.Combine(root, "package");
            var built = GameFileWriter.BuildLightPackage(Recipe("lesta"), package, launcher, apply: true, _ => { });

            Assert.Empty(built.Profile.AllLinks());
            Assert.Empty(built.Profile.AllRegistryFiles());
            Assert.Contains("PortablePreRun.bat", File.ReadAllText(Path.Combine(package, "Run.bat")));
            Assert.Contains("Games-lesta.ps1", File.ReadAllText(Path.Combine(package, ".portable", "PortablePreRun.bat")));
            Assert.Equal(["lesta"], GameFileWriter.RecipesOfPackage(package).Select(r => r.Id));
            Assert.Empty(PackageIntegrity.Verify(package, _ => { }));
            Assert.Equal(PackageState.Ok, PackageVerifier.Verify(package).State);

            // Свой лёгкий пакет пересобирается, чужую папку не трогаем.
            GameFileWriter.BuildLightPackage(Recipe("lesta"), package, launcher, apply: true, _ => { });
            Assert.Throws<InvalidOperationException>(() => GameFileWriter.BuildLightPackage(Recipe("lesta"), launcher, launcher, apply: true, _ => { }));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Reg_verdict_offers_the_light_package()
    {
        var recipes = ModeDecider.LoadRecipes(null, Path.Combine(Path.GetTempPath(), "cpl-no-such-folder"));
        var verdict = ModeDecider.Decide(recipes.Single(r => r.Id == "lesta"), InImageAnswer.Yes, null, _ => LauncherPlacement.SystemDrive);
        Assert.Equal(LauncherMode.Reg, verdict.Effective);
        Assert.Contains(verdict.Advice, a => a.Contains("--light-package --launcher lesta"));
    }
}
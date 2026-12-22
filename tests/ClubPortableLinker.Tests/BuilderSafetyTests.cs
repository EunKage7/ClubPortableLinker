using System.Text;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Полная проверка 22.12, вторая половина: сборщик, мастер, захват реестра.
public class BuilderSafetyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cpl-builder-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* временная папка */ }
    }

    public static IEnumerable<object[]> SharedFolders()
    {
        static string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        yield return [F(Environment.SpecialFolder.CommonProgramFiles)];
        yield return [F(Environment.SpecialFolder.CommonProgramFilesX86)];
        yield return [F(Environment.SpecialFolder.CommonApplicationData)];
        yield return [F(Environment.SpecialFolder.LocalApplicationData)];
        yield return [F(Environment.SpecialFolder.ApplicationData)];
        yield return [Path.Combine(F(Environment.SpecialFolder.LocalApplicationData), "Programs")];
        yield return [Path.Combine(F(Environment.SpecialFolder.LocalApplicationData), "Microsoft")];
        yield return [Path.Combine(F(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow")];
    }

    [Theory]
    [MemberData(nameof(SharedFolders))]
    public void Folders_shared_by_all_programs_are_never_linked(string path)
    {
        Assert.True(PortableEngine.IsDangerousRoot(path), path);
        Assert.False(PortableEngine.IsDangerousRoot(Path.Combine(path, "OneProgram")));
    }

    // Пересборка из готового пакета: Data\Program Files\Common Files\X давала ссылку на весь Common Files.
    [Theory]
    [InlineData("Epic.cpl-check", true)]
    [InlineData("Epic.cpl-check-new-20261222-113459", true)]
    [InlineData("Epic", false)]
    public void Leftovers_of_a_launcher_check_are_not_program_data(string folder, bool skipped) =>
        Assert.Equal(skipped, AutoPortableBuilder.IsSystemComponentFolder(folder));

    [Fact]
    public void Layout_links_go_inside_shared_folders()
    {
        Directory.CreateDirectory(Path.Combine(_root, @"Data\Program Files\Common Files\CplVendorService"));
        Directory.CreateDirectory(Path.Combine(_root, @"Data\Program Files\CplVendor"));
        Directory.CreateDirectory(Path.Combine(_root, @"Data\AppData\Local\Programs\cpl-electron"));
        File.WriteAllText(Path.Combine(_root, "Run.bat"), "@echo off\r\n");

        var built = AutoPortableBuilder.BuildFromInstalledFolder(new AutoBuildRequest
        {
            AppName = "CplVendor", MainFolder = _root, PortableRoot = _root, ApplyAfterBuild = false
        }, _ => { });

        var sources = built.Profile.Links.Select(l => PathTokens.Expand(l.Source, built.Profile)).ToList();
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.Contains(Path.Combine(pf, "Common Files", "CplVendorService"), sources);
        Assert.Contains(Path.Combine(pf, "CplVendor"), sources);
        Assert.Contains(Path.Combine(local, "Programs", "cpl-electron"), sources);
        Assert.DoesNotContain(sources, PortableEngine.IsDangerousRoot);
    }

    [Theory]
    [InlineData(@"C:\Users\Someone\Desktop\Foo", @"C:\Users\Someone\Desktop\Foo")]
    [InlineData(@"D:\Games\Foo\bin\x64", @"D:\Games\Foo")]
    [InlineData(@"D:\Programs\X\sub", @"D:\Programs\X")]
    [InlineData(@"C:\RAGEMP", @"C:\RAGEMP")]
    [InlineData(@"D:\Клуб\Foo\bin", @"D:\Клуб\Foo")]
    [InlineData(@"D:\Клуб\Bar", @"D:\Клуб\Bar")]
    [InlineData(@"C:\Foo\bin", @"C:\Foo")]               // exe только в bin, рядом data
    [InlineData(@"C:\Foo\Binaries\Win64", @"C:\Foo")]
    [InlineData(@"C:\Solo\Inner", @"C:\Solo")]
    public void Wizard_takes_the_program_folder_not_the_whole_disk_level(string start, string expected)
    {
        Assert.Equal(expected, WizardBackend.ProgramFolderOutsideRoots(start, _ => false, f => f == @"D:\Клуб" ? 2 : 1));
        Assert.False(WizardBackend.IsSharedContainer(expected));
    }

    [Theory]
    [InlineData(@"C:\Users\Someone\Desktop")]
    [InlineData(@"C:\Users\Someone")]
    [InlineData(@"D:\Games")]
    [InlineData(@"D:\")]
    public void Wizard_recognises_shared_folders(string folder) => Assert.True(WizardBackend.IsSharedContainer(folder));

    // Пересборка пакета не должна терять игры, добавленные --sync-games / --reg-capture.
    [Fact]
    public void Rebuild_keeps_games_and_other_profiles()
    {
        AppProfile Make(string name, string folder) => new()
        {
            Name = name,
            PortableRoot = "{configDir}",
            ConfigDirectory = _root,
            Links = [new LinkRule { Name = name, Source = @"C:\Program Files\" + folder, Target = @"{portableRoot}\Data\" + folder }]
        };
        var old = Make("Launcher", "CplLauncher");
        old.Games.Add(new GameModule { Name = "Game A", Enabled = false, RegistryFiles = [@"{portableRoot}\.portable\Registry\Games\A\a.reg"] });
        ConfigStore.SavePackage(_root, new PortableConfig { Profiles = [old, Make("Second", "CplSecond"), Make("Launcher old", "CplLauncher")] });

        var fresh = Make("Launcher", "CplLauncher");
        var others = AutoPortableBuilder.CarryOverPreviousLinks(fresh, _root, _ => { });

        var game = Assert.Single(fresh.Games);
        Assert.Equal("Game A", game.Name);
        Assert.False(game.Enabled);
        Assert.Equal("Second", Assert.Single(others).Name);
    }

    [Fact]
    public void Rebuild_drops_old_links_to_shared_folders()
    {
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
        Directory.CreateDirectory(Path.Combine(_root, "Data", "Common"));
        AppProfile Make(params LinkRule[] links) => new() { Name = "App", PortableRoot = "{configDir}", ConfigDirectory = _root, Links = [.. links] };
        ConfigStore.SavePackage(_root, new PortableConfig { Profiles = [Make(new LinkRule { Name = "Common", Source = common, Target = @"{portableRoot}\Data\Common" })] });

        var fresh = Make();
        AutoPortableBuilder.CarryOverPreviousLinks(fresh, _root, _ => { });
        Assert.Empty(fresh.Links);
    }

    [Fact]
    public void Changed_profile_lines_are_not_cut_in_half()
    {
        var file = Path.Combine(_root, ".portable", "PortablePreRun.bat");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllLines(file, ["@echo off", "rem --- Foo (профиль из файла) ---", "echo a", "echo old", "exit /b 0"]);
        var log = new List<string>();

        AutoPortableBuilder.AppendPreRunLines(_root, ["echo a", "echo new"], "Foo", log.Add);

        var lines = File.ReadAllLines(file);
        Assert.Contains("rem --- Foo (профиль из файла) ---", lines);
        Assert.Contains("echo old", lines);
        Assert.Contains("echo new", lines);
        Assert.Contains(log, l => l.Contains("ВНИМАНИЕ"));
    }

    [Fact]
    public void Profile_pre_run_lines_do_not_multiply_on_rebuild()
    {
        var file = Path.Combine(_root, ".portable", "PortablePreRun.bat");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        // Так его оставила старая сборка: две копии без маркеров.
        File.WriteAllLines(file, ["@echo off", "echo mine",
            "", "rem --- Foo (профиль из файла) ---", "start helper.exe",
            "", "rem --- Foo (профиль из файла) ---", "start helper.exe", "exit /b 0"]);

        for (var i = 0; i < 3; i++)
        {
            AutoPortableBuilder.AppendPreRunLines(_root, ["start helper.exe"], "Foo", _ => { });
        }

        var lines = File.ReadAllLines(file);
        Assert.Single(lines, l => l == "start helper.exe");
        Assert.Contains("echo mine", lines);
        Assert.Equal("exit /b 0", lines[^1]);
    }

    // Обновление .reg игры не возвращает вырезанные чужие подключи общей ветки лаунчера.
    [Fact]
    public void Registry_refresh_does_not_bring_back_other_games()
    {
        const string h = "Windows Registry Editor Version 5.00\r\n\r\n";
        var dropped = new List<string>();
        const string installs = @"HKEY_LOCAL_MACHINE\SOFTWARE\Ubi\Installs";
        var old = h + $"[{installs}]\r\n\r\n[{installs}\\80]\r\n\"InstallDir\"=\"D:\\\\Old\"\r\n\r\n";
        var fresh = h + $"[{installs}]\r\n\r\n[{installs}\\1875]\r\n\"InstallDir\"=\"D:\\\\Foreign\"\r\n\r\n" +
                    $"[{installs}\\80]\r\n\"InstallDir\"=\"D:\\\\New\"\r\n\r\n[{installs}\\80\\Dlc]\r\n\"x\"=\"1\"\r\n\r\n";

        var text = RegistryGameCollector.DropNewSiblings(fresh, old, _ => false, dropped.Add);

        Assert.StartsWith(h, text);
        Assert.Contains(@"D:\\New", text);
        Assert.Contains(@"\80\Dlc]", text);
        Assert.DoesNotContain("1875", text);
        Assert.DoesNotContain("Foreign", text);
        Assert.EndsWith("1875", Assert.Single(dropped));
        // Подключ, названный по самой игре, остаётся.
        Assert.Contains("1875", RegistryGameCollector.DropNewSiblings(fresh, old, k => k.EndsWith("1875"), _ => { }));
    }

    [Fact]
    public void Audit_finds_cyrillic_profile_path_in_ansi_and_escaped_json()
    {
        const string profile = @"C:\Users\Администратор";
        var ansi = CodePagesEncodingProvider.Instance.GetEncoding(1251)!.GetBytes($"path={profile}\\Games");
        Assert.True(ReadinessAudit.ContainsPath(ReadinessAudit.DecodeText(ansi), profile));
        Assert.True(ReadinessAudit.ContainsPath(ReadinessAudit.DecodeText(Encoding.UTF8.GetBytes(profile)), profile));
        Assert.True(ReadinessAudit.ContainsPath(ReadinessAudit.DecodeText([0xFF, 0xFE, .. Encoding.Unicode.GetBytes(profile)]), profile));
        var json = System.Text.Json.JsonSerializer.Serialize(new { dir = profile + @"\Games" });
        Assert.Contains("\\u0410", json);
        Assert.True(ReadinessAudit.ContainsPath(json, profile));
    }

    // Игру принесли папкой: Steam о ней не знает, и говорить «всё в порядке» нельзя.
    [Fact]
    public void File_based_launcher_is_asked_whether_it_knows_the_game()
    {
        var dir = Path.Combine(_root, "steamapps", "common", "Foo");
        Directory.CreateDirectory(dir);
        var game = DiskGameScannerGame(dir);
        Assert.False(GameRegistrar.KnownToLauncher(game));

        File.WriteAllText(Path.Combine(_root, "steamapps", "appmanifest_1.acf"), "\"AppState\"\n{\n\t\"installdir\"\t\t\"Foo\"\n}");
        Assert.True(GameRegistrar.KnownToLauncher(game));
    }

    private static DiscoveredGame DiskGameScannerGame(string dir) =>
        new("Steam", "Foo", dir, null, "", []);
}

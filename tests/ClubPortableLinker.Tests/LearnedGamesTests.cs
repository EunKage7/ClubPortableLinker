using ClubPortableLinker;
using Xunit;

namespace ClubPortableLinker.Tests;

public class LearnedGamesTests
{
    private static IReadOnlyList<LearnedGames.RegBlock> Reg(string text) => LearnedGames.ParseReg(text);

    private const string GameA = """
        Windows Registry Editor Version 5.00

        [HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Neo Launcher\Games\Alpha Strike]
        "InstallPath"="D:\\Games\\Alpha Strike"
        "Version"="1.2"
        @="default"
        """;

    private const string GameB = """
        [HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Neo Launcher\Games\Beta Run]
        "InstallPath"="D:\\Games\\Beta Run"
        "Quote"="a \"b\" c"
        """;

    [Fact]
    public void Reg_file_is_parsed_with_escapes()
    {
        var blocks = Reg(GameB);
        var block = Assert.Single(blocks);
        Assert.Equal(@"D:\Games\Beta Run", block.Values["InstallPath"]);
        Assert.Equal("a \"b\" c", block.Values["Quote"]);
        Assert.Equal("default", Reg(GameA)[0].Values[""]);
    }

    [Fact]
    public void Two_games_under_one_root_give_a_confirmed_registry_scheme()
    {
        var notes = new List<string>();
        var learned = LearnedGames.Infer("Neo Launcher",
            [("Alpha Strike", Reg(GameA)), ("Beta Run", Reg(GameB))], [], notes);

        Assert.NotNull(learned);
        Assert.True(learned!.Confirmed);
        Assert.Equal(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Neo Launcher\Games", learned.Games.Registry!.Root);
        Assert.Equal("InstallPath", learned.Games.Registry.InstallDirValue);
        Assert.Equal("subkey", learned.Games.Registry.Name);
        Assert.Equal(new[] { @"SOFTWARE\Neo Launcher\Games" }, learned.OwnsPrefixes);

        // Схема как рецепт проходит те же проверки, что и встроенные рецепты.
        Assert.Empty(RecipeStore.Validate(LearnedGames.AsRecipe(learned), null));
    }

    [Fact]
    public void Learned_scheme_finds_new_games_on_the_machine()
    {
        var learned = LearnedGames.Infer("Neo Launcher", [("Alpha Strike", Reg(GameA))], [], [])!;
        Assert.False(learned.Confirmed);

        var registry = new FakeRegistryView()
            .Set(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Neo Launcher\Games\Alpha Strike", "InstallPath", @"D:\Games\Alpha Strike")
            .Set(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Neo Launcher\Games\Gamma", "InstallPath", @"D:\Games\Gamma")
            .Set(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Neo Launcher\Games\Broken", "Other", "x");

        var games = RecipeGameScanner.ScanInstalled(LearnedGames.AsRecipe(learned), registry);

        Assert.Equal(new[] { "Alpha Strike", "Gamma" }, games.Select(g => g.Name).OrderBy(n => n));
        Assert.All(games, g => Assert.Single(g.RegistryKeys));
    }

    [Fact]
    public void Whole_vendor_root_needs_two_games()
    {
        const string single = """
            [HKEY_LOCAL_MACHINE\SOFTWARE\Respawn\Apex]
            "Install Dir"="D:\\Games\\Apex"
            """;
        var notes = new List<string>();
        Assert.Null(LearnedGames.Infer("Neo", [("Apex", Reg(single))], [], notes));
        Assert.Contains(notes, n => n.Contains("ещё одну игру"));
    }

    [Fact]
    public void System_and_foreign_platform_roots_are_refused()
    {
        const string uninstall = """
            [HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Alpha]
            "InstallLocation"="D:\\Games\\Alpha"
            """;
        var notes = new List<string>();
        Assert.Null(LearnedGames.Infer("Neo", [("Alpha", Reg(uninstall))], [], notes));
        Assert.Contains(notes, n => n.Contains("нет пути"));

        const string ubi = """
            [HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\80]
            "InstallDir"="D:/Games/Rayman Origins/"
            """;
        notes.Clear();
        Assert.Null(LearnedGames.Infer("Neo", [("Rayman Origins", Reg(ubi))], [RecipeStore.Require("ubisoft")], notes));
        Assert.Contains(notes, n => n.Contains("Ubisoft"));
    }

    [Fact]
    public void Odd_game_stays_on_manual_capture()
    {
        const string odd = """
            [HKEY_CURRENT_USER\SOFTWARE\Other Studio\Delta]
            "Path"="E:\\Delta"
            """;
        var notes = new List<string>();
        var learned = LearnedGames.Infer("Neo",
            [("Alpha Strike", Reg(GameA)), ("Beta Run", Reg(GameB)), ("Delta", Reg(odd))], [], notes);
        Assert.NotNull(learned);
        Assert.Equal(2, learned!.FromGames.Count);
        Assert.Contains(notes, n => n.Contains("«Delta»"));
    }
}

public class PortableAppsImportTests
{
    private const string Ini = """
        [Launch]
        ProgramExecutable=Foo\foo.exe

        [Activate]
        Registry=true

        [DirectoriesMove]
        settings=%APPDATA%\Foo
        cache=%LOCALAPPDATA%\Foo
        -=%APPDATA%\Foo\Temp
        all=%ALLUSERSAPPDATA%\Foo Shared
        data=%PAL:DataDir%\x
        root=%APPDATA%

        [RegistryKeys]
        foo=HKCU\Software\Foo
        -=HKCU\Software\Foo\Volatile
        bad=HKCU\Software\Microsoft\Windows\CurrentVersion\Run
        cls=HKCU\Software\Classes

        [FilesMove]
        settings\foo.ini=%PAL:AppDir%\Foo
        """;

    [Fact]
    public void Launcher_ini_becomes_profile_with_only_safe_parts()
    {
        var path = Path.Combine(Path.GetTempPath(), "cpl-paf-" + Guid.NewGuid(), "FooPortable.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Ini);
        try
        {
            var import = PortableAppsImport.Convert(path, @"C:\Program Files\Foo");
            var p = import.Profile;

            Assert.Equal("Foo", p.Name);
            Assert.Equal(new[] { @"%APPDATA%\Foo", @"%LOCALAPPDATA%\Foo", @"%ProgramData%\Foo Shared" }, p.Folders);
            Assert.Equal(new[] { @"HKEY_CURRENT_USER\Software\Foo" }, p.RegistryKeys);
            Assert.Equal(@"C:\Program Files\Foo\foo.exe", p.LauncherExe);
            Assert.Contains(import.Notes, n => n.Contains("FilesMove"));
            Assert.Contains(import.Notes, n => n.Contains("«-»"));
            Assert.Contains(@"C:\Program Files\Foo", p.DetectPaths);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Theory]
    [InlineData(@"HKCU\Software\Foo", @"HKEY_CURRENT_USER\Software\Foo")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Foo", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Foo")]
    [InlineData(@"HKCU\Software\Classes\foo", @"HKEY_CURRENT_USER\Software\Classes\foo")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\x", null)]
    [InlineData(@"HKCU\Software\Policies\Foo", null)]
    public void Registry_keys_are_limited_to_software(string key, string? expected) =>
        Assert.Equal(expected, PortableAppsImport.FullKey(key));
}

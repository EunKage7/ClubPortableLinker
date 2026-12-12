using System.Text;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Главный вопрос всей программы: увидит ли клубный ПК игру после отката образа C:.
// Ошибка здесь стоит дороже всех остальных — оператор увозит пакет в клуб, а там пустая
// библиотека и предложение скачать 60 ГБ заново. Поэтому логика вердикта проверяется
// отдельно от реестра и установленных платформ.
public class GameVisibilityTests
{
    private static InstalledGame RegistryGame(string name, string dir, params string[] keys)
        => new("Ubisoft Connect", name, dir, keys, "тест");

    private static InstalledGame FileGame(string name, string dir)
        => new("Epic", name, dir, [], "манифест");

    [Fact]
    public void Registry_game_without_captured_branch_is_invisible_on_client()
    {
        var games = new[] { RegistryGame("Far Cry 5", @"D:\Games\FC5", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\46") };

        var coverage = GameSync.Analyze(games, manifestGameNames: [], coveredRegistryKeys: [], systemRoot: @"C:\").Single();

        Assert.False(coverage.VisibleOnClient);
        Assert.Contains("нет reg", coverage.Verdict);
    }

    [Fact]
    public void Registry_game_is_visible_when_branch_is_covered_and_listed_in_manifest()
    {
        var key = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\46";
        var games = new[] { RegistryGame("Far Cry 5", @"D:\Games\FC5", key) };

        var coverage = GameSync.Analyze(games, ["Far Cry 5"], [key], @"C:\").Single();

        Assert.True(coverage.VisibleOnClient);
        Assert.Equal("видна на клиенте", coverage.Verdict);
    }

    [Fact]
    public void Parent_branch_in_package_covers_nested_game_key()
    {
        // reg-файл платформы часто экспортируется целиком (…\Launcher\Installs), и ветки
        // отдельных игр лежат внутри него. Требовать точного совпадения было бы неверно:
        // пакет их уже везёт.
        var games = new[] { RegistryGame("Far Cry 5", @"D:\Games\FC5", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\46") };

        var coverage = GameSync.Analyze(games, ["Far Cry 5"], [@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs"], @"C:\").Single();

        Assert.True(coverage.VisibleOnClient);
    }

    [Fact]
    public void Registry_game_in_manifest_but_without_branch_stays_invisible()
    {
        // Запись в манифесте сама по себе ничего не даёт: на клиенте ветку реестра
        // восстанавливает только .reg из пакета.
        var games = new[] { RegistryGame("Far Cry 5", @"D:\Games\FC5", @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\46") };

        var coverage = GameSync.Analyze(games, ["Far Cry 5"], [@"HKEY_LOCAL_MACHINE\SOFTWARE\Something\Else"], @"C:\").Single();

        Assert.False(coverage.VisibleOnClient);
    }

    [Fact]
    public void File_based_platform_needs_no_registry_but_needs_game_disk()
    {
        // Epic и Steam помнят игры файлами. Реестр им не нужен — зато игра обязана лежать
        // не на системном диске, иначе её снесёт откатом образа.
        var onGameDisk = GameSync.Analyze([FileGame("Fortnite", @"D:\Games\Fortnite")], [], [], @"C:\").Single();
        var onSystemDisk = GameSync.Analyze([FileGame("Fortnite", @"C:\Games\Fortnite")], [], [], @"C:\").Single();

        Assert.True(onGameDisk.VisibleOnClient);
        Assert.False(onSystemDisk.VisibleOnClient);
        Assert.Contains("откатятся с образом", onSystemDisk.Verdict);
    }

    [Fact]
    public void Registry_game_on_system_drive_is_reported_even_when_branch_is_captured()
    {
        // Ветку захватили, но файлы игры лежат на C: — после отката образа reg будет
        // указывать в пустоту. Для оператора это такая же «невидимая» игра.
        var key = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\EA Games\Apex";
        var games = new[] { new InstalledGame("EA App", "Apex Legends", @"C:\Program Files\EA Games\Apex", [key], "тест") };

        var coverage = GameSync.Analyze(games, ["Apex Legends"], [key], @"C:\").Single();

        Assert.True(coverage.DataOnSystemDrive);
        // Главное: такая игра НЕ видна на клиенте. Раньше здесь проверялся только флаг,
        // и тест спокойно проходил, пока вердикт врал «видна на клиенте» — ветка-то
        // захвачена. После отката образа reg вернётся и будет указывать в стёртую папку.
        Assert.False(coverage.VisibleOnClient);
        Assert.Contains("откатятся с образом", coverage.Verdict);
    }

    [Fact]
    public void Covered_branch_must_match_by_key_boundary_not_by_prefix()
    {
        // «…\Installs\4» не покрывает «…\Installs\46»: это разные игры. Голое сравнение
        // префикса объявляло вторую игру приехавшей в клуб, хотя её ветки в пакете нет.
        var game = new InstalledGame("Ubisoft Connect", "Far Cry 5", @"D:\Games\FC5",
            [@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\46"], "тест");

        var neighbour = GameSync.Analyze([game], ["Far Cry 5"],
            [@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\4"], @"C:\").Single();
        var exact = GameSync.Analyze([game], ["Far Cry 5"],
            [@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\46"], @"C:\").Single();

        Assert.False(neighbour.VisibleOnClient);
        Assert.True(exact.VisibleOnClient);
    }

    [Theory]
    // Разные игры с похожими именами — частый случай у Blizzard и EA.
    [InlineData(@"HKLM\SOFTWARE\Blizzard Entertainment\World of Warcraft",
                @"HKLM\SOFTWARE\Blizzard Entertainment\World of Warcraft Classic", false)]
    [InlineData(@"HKLM\SOFTWARE\Blizzard Entertainment",
                @"HKLM\SOFTWARE\Blizzard Entertainment\StarCraft II", true)]
    [InlineData(@"HKLM\SOFTWARE\EA Games\Apex",
                @"HKLM\SOFTWARE\EA Games\Apex Legends", false)]
    public void Key_coverage_respects_registry_path_boundary(string covered, string key, bool expected)
    {
        Assert.Equal(expected, GameSync.KeyCoveredBy(key, covered));
    }

    [Fact]
    public void Game_with_two_registry_branches_needs_both_of_them_captured()
    {
        // Blizzard раскладывает игру по двум веткам: «Blizzard Entertainment\<игра>» говорит
        // лаунчеру, что игра зарегистрирована, а запись Uninstall — где она лежит. Захватить
        // одну и забыть вторую значит привезти в клуб полурабочую регистрацию.
        var branding = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Blizzard Entertainment\StarCraft II";
        var uninstall = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\StarCraft II";
        var game = new InstalledGame("Battle.net", "StarCraft II", @"D:\Games\StarCraft II", [branding, uninstall], "тест");

        var onlyOne = GameSync.Analyze([game], ["StarCraft II"], [branding], @"C:\").Single();
        var both = GameSync.Analyze([game], ["StarCraft II"], [branding, uninstall], @"C:\").Single();

        Assert.False(onlyOne.VisibleOnClient);
        Assert.True(both.VisibleOnClient);
    }

    [Fact]
    public void Covered_keys_are_read_from_real_reg_files_of_the_package()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-gamesync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, ".portable", "Registry"));
        try
        {
            var regPath = Path.Combine(root, ".portable", "Registry", "platform.reg");
            File.WriteAllText(regPath,
                "Windows Registry Editor Version 5.00\r\n\r\n" +
                "[HKEY_LOCAL_MACHINE\\SOFTWARE\\WOW6432Node\\Ubisoft\\Launcher\\Installs\\46]\r\n" +
                "\"InstallDir\"=\"D:\\\\Games\\\\FC5\"\r\n\r\n" +
                "[-HKEY_LOCAL_MACHINE\\SOFTWARE\\WOW6432Node\\Ubisoft\\Stale]\r\n",
                new UTF8Encoding(false));

            var profile = new AppProfile
            {
                Name = "Ubisoft",
                PortableRoot = root,
                RegistryFiles = { regPath }
            };

            var keys = GameSync.ReadCoveredRegistryKeys(profile);

            Assert.Contains(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\46", keys);
            // Ветка на удаление («[-…]») тоже считается упомянутой: минус — это команда
            // reg-файла, а не часть имени ключа.
            Assert.Contains(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Stale", keys);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* уборка не критична */ }
        }
    }
}

using System.Text;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Предохранители, на которых держится «не потерять данные» и «не выполнить чужую команду».
public class SafetyGuardTests
{
    private static string Sys => Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\');
    private static string Docs => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    [Fact]
    public void System_roots_are_dangerous_for_both_source_and_target()
    {
        foreach (var path in new[]
                 {
                     Sys + "\\",
                     Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32"),
                     Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
                 })
        {
            Assert.True(PortableEngine.IsDangerousRoot(path), $"должен быть опасным: {path}");
        }
    }

    [Fact]
    public void Normal_package_folder_is_allowed_as_target()
    {
        // Именно этот кейс ломал сборку в папку на рабочем столе: цель считалась «системной».
        var desktopPackage = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "MyPack", "Local", "app");
        Assert.False(PortableEngine.IsDangerousRoot(desktopPackage));
        Assert.False(PortableEngine.IsDangerousRoot(@"D:\Programs\Steam\ProgramFiles\Steam"));
    }

    [Fact]
    public void Personal_folders_are_protected_as_source_but_my_games_is_allowed()
    {
        // Личные папки как ИСТОЧНИК ссылки — нельзя (утащили бы документы пользователя).
        Assert.True(PortableEngine.IsDangerousSourceRoot(Path.Combine(Docs, "Мои отчёты")));
        Assert.True(PortableEngine.IsDangerousSourceRoot(Docs));

        // Documents\My Games\<игра> — исключение: там сейвы игр, их надо переносить.
        Assert.False(PortableEngine.IsDangerousSourceRoot(Path.Combine(Docs, "My Games", "Skyrim")));
        // Но сам «My Games» junction'ить незачем.
        Assert.True(PortableEngine.IsDangerousSourceRoot(Path.Combine(Docs, "My Games")));
    }

    // Папка игры прямо в «Документах» — второе исключение, и оно опаснее первого: под
    // Documents лежат личные файлы пользователя. Пропуск разрешён ТОЛЬКО когда имя папки
    // совпадает с именем пакета, то есть чтобы увезти «Документы\Отчёты», пакет пришлось
    // бы так и назвать.
    [Fact]
    public void Game_folder_in_documents_is_allowed_only_for_its_own_package()
    {
        var gameConfig = Path.Combine(Docs, "Assassin's Creed Syndicate");

        // Своему пакету — можно: там AC.ini и настройки графики, без них игра на клубной
        // машине стартует с чужими настройками после каждого отката образа.
        Assert.False(PortableEngine.IsDangerousSourceRoot(gameConfig, "Assassin's Creed Syndicate"));
        // Пунктуация и пробелы значения не имеют — это та же папка.
        Assert.False(PortableEngine.IsDangerousSourceRoot(gameConfig, "Assassins Creed Syndicate"));

        // ЧУЖОМУ пакету — нельзя, даже если он тоже игра.
        Assert.True(PortableEngine.IsDangerousSourceRoot(gameConfig, "Rocket League"));
        // Без имени пакета правило не применяется вовсе.
        Assert.True(PortableEngine.IsDangerousSourceRoot(gameConfig));
    }

    [Fact]
    public void Personal_documents_stay_protected_even_with_matching_package_name()
    {
        // Личная папка не становится разрешённой от того, что рядом собирают игру.
        Assert.True(PortableEngine.IsDangerousSourceRoot(Path.Combine(Docs, "Мои отчёты"), "Assassin's Creed Syndicate"));

        // Сам Documents — никогда, как бы ни назывался пакет.
        Assert.True(PortableEngine.IsDangerousSourceRoot(Docs, Path.GetFileName(Docs)));

        // Глубже первого уровня не разрешаем: «Документы\Игра\Личное» — уже не конфиг игры.
        Assert.True(PortableEngine.IsDangerousSourceRoot(
            Path.Combine(Docs, "Assassin's Creed Syndicate", "Личное"), "Личное"));

        // Рабочий стол и картинки исключений не имеют вовсе.
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        Assert.True(PortableEngine.IsDangerousSourceRoot(Path.Combine(desktop, "Игра"), "Игра"));
    }

    [Fact]
    public void Saved_games_subfolder_is_allowed_but_root_is_not()
    {
        var savedGames = PortableEngine.SavedGamesRoot();

        // %USERPROFILE%\Saved Games\<игра> — вторая стандартная папка сейвов (Ubisoft,
        // Cyberpunk, Fallout 76). Без переноса они пропадают при откате образа.
        Assert.False(PortableEngine.IsDangerousSourceRoot(Path.Combine(savedGames, "Cyberpunk 2077")));
        Assert.False(PortableEngine.IsDangerousSourceRoot(
            Path.Combine(savedGames, "Assassin's Creed Valhalla", "sub")));

        // Сам корень — нельзя: под ним сейвы ВСЕХ игр, а не только той, что в пакете.
        Assert.True(PortableEngine.IsDangerousSourceRoot(savedGames));
        Assert.True(PortableEngine.IsDangerousSourceRoot(savedGames + "\\"));
    }

    [Fact]
    public void AppData_is_allowed_as_source()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.False(PortableEngine.IsDangerousSourceRoot(Path.Combine(local, "SomeApp")));
    }

    [Theory]
    // В путях Windows эти символы невозможны → их наличие = попытка инъекции в cmd.
    [InlineData("C:\\tmp\\zzA\" & echo pwned & rem ")]
    [InlineData("C:\\tmp\\a|b")]
    [InlineData("C:\\tmp\\a<b")]
    [InlineData("C:\\tmp\\a>b")]
    [InlineData("C:\\tmp\\a\r\nb")]
    public void Manifest_with_command_injection_is_rejected(string evilSource)
    {
        var dir = NewTempDir();
        try
        {
            WriteManifest(dir, $"{{\"Profiles\":[{{\"Name\":\"T\",\"PortableRoot\":\"{{configDir}}\",\"Links\":[{{\"Name\":\"x\",\"Source\":{Json(evilSource)},\"Target\":\"{{portableRoot}}\\\\Data\"}}],\"Batches\":[],\"RegistryFiles\":[],\"Games\":[]}}]}}");
            var ex = Assert.Throws<InvalidOperationException>(() => ConfigStore.Load(dir));
            Assert.Contains("отклонён", ex.Message);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void Manifest_with_legit_ampersand_path_is_accepted()
    {
        // «&», «^», «%» в именах папок ЛЕГАЛЬНЫ («Tom & Jerry») — блокировать их нельзя.
        var dir = NewTempDir();
        try
        {
            WriteManifest(dir, "{\"Profiles\":[{\"Name\":\"T\",\"PortableRoot\":\"{configDir}\",\"Links\":[{\"Name\":\"x\",\"Source\":\"C:\\\\Games\\\\Tom & Jerry\",\"Target\":\"{portableRoot}\\\\Data\"}],\"Batches\":[],\"RegistryFiles\":[],\"Games\":[]}]}");
            var config = ConfigStore.Load(dir);
            Assert.Single(config.Profiles);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void Relative_portable_root_is_rejected()
    {
        // Иначе данные уезжали в текущий каталог процесса (напр. System32 под админом).
        var dir = NewTempDir();
        try
        {
            WriteManifest(dir, "{\"Profiles\":[{\"Name\":\"T\",\"PortableRoot\":\"portable\",\"Links\":[],\"Batches\":[],\"RegistryFiles\":[],\"Games\":[]}]}");
            var ex = Assert.Throws<InvalidOperationException>(() => ConfigStore.Load(dir));
            Assert.Contains("относительный", ex.Message);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void Console_exe_is_detected_by_pe_subsystem()
    {
        // На этом держится выбор GUI-лаунчера вместо CLI (7zFM.exe вместо 7z.exe).
        var sys = Environment.SystemDirectory;
        Assert.True(AutoPortableBuilder.IsConsoleSubsystem(Path.Combine(sys, "where.exe")));
        Assert.False(AutoPortableBuilder.IsConsoleSubsystem(Path.Combine(sys, "notepad.exe")));
    }

    private static string Json(string value) => System.Text.Json.JsonSerializer.Serialize(value);

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cpltests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, ConfigStore.PortableDirectoryName));
        return dir;
    }

    private static void WriteManifest(string dir, string json)
    {
        File.WriteAllText(
            Path.Combine(dir, ConfigStore.PortableDirectoryName, ConfigStore.ManifestFileName),
            json,
            new UTF8Encoding(false));
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* временная папка */ }
    }

    [Theory]
    // Токен «net» из «Battle.net» честно совпадает с «Microsoft.NET» — точка считается
    // границей слова. Без чёрного списка системная папка .NET уезжала на игровой диск,
    // а на C: оставался junction: это ломает уже не игру, а Windows. Поймано живьём
    // на плане сборки Battle.net.
    [InlineData("Microsoft.NET")]
    [InlineData("Common Files")]
    [InlineData("WindowsApps")]
    [InlineData("Windows Defender")]
    [InlineData("Microsoft Office")]
    [InlineData("dotnet")]
    public void System_component_folders_are_never_taken_into_package(string folder)
    {
        Assert.True(AutoPortableBuilder.IsSystemComponentFolder(folder));
    }

    [Theory]
    // А вот настоящие папки приложений блокировать нельзя — иначе пакет соберётся пустым.
    [InlineData("Battle.net")]
    [InlineData("Battle.net_components")]
    [InlineData("Epic Games")]
    [InlineData("Ubisoft")]
    [InlineData("Electronic Arts")]
    public void Application_folders_are_not_blocked(string folder)
    {
        Assert.False(AutoPortableBuilder.IsSystemComponentFolder(folder));
    }

    // Санитайзер аргументов экранировал ВСЕ проценты, и «%*» превращалось в «%%*»: Run.bat
    // передавал программе literal «%*» вместо аргументов оператора. Сломано было во всех
    // собранных пакетах и никак не проявлялось, пока профилю BlueStacks не понадобилось
    // передать имя инстанса через %BS_INSTANCE%. Здесь закрепляем обе стороны: легальные
    // конструкции batch живут, литеральный процент из данных остаётся обезвреженным.
    [Fact]
    public void Batch_arguments_keep_percent_star_and_env_vars_but_escape_literal_percent()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-args-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var profile = new AppProfile { Name = "ArgsPack", PortableRoot = root, ConfigDirectory = root };
            profile.Batches.Add(new BatchRule
            {
                Name = "ArgsPack",
                Path = @"{portableRoot}\Run.bat",
                TargetExe = Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                Arguments = "--instance %BS_INSTANCE% %* 100%скидка %CD%"
            });

            PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), _ => { });

            var launch = File.ReadAllLines(Path.Combine(root, "Run.bat"))
                .First(line => line.TrimStart().StartsWith("start ", StringComparison.OrdinalIgnoreCase));

            Assert.Contains("%BS_INSTANCE%", launch);
            Assert.DoesNotContain("%%BS_INSTANCE%%", launch);
            Assert.Contains(" %* ", launch);
            Assert.DoesNotContain("%%*", launch);
            Assert.Contains("100%%", launch);   // литеральный процент — по-прежнему «%%»

            // Произвольная переменная НЕ раскрывается. cmd подставляет её значение до разбора
            // строки на команды, поэтому «%CD%» плюс папка пакета с «&» в имени дали бы
            // выполнение чужой команды под админом. Разрешены только наши собственные.
            Assert.Contains("%%CD%%", launch);
            Assert.DoesNotContain(" %CD% ", launch);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* временная папка */ }
        }
    }
}

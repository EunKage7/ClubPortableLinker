using System.Diagnostics;
using System.Security.Principal;
using ClubPortableLinker;
using Xunit;

// Раскладка как на клубном образе (2026-12-14): Data\<тот же путь, что на C:>,
// в Run.bat — один столбец путей Windows.
public class PackageLayoutTests
{
    private static string Sys(string rest) => Path.Combine((Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + "\\", rest);

    [Fact]
    public void Windows_paths_map_to_the_same_path_inside_Data()
    {
        var x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Assert.Equal(@"Program Files (x86)\Battle.net", PackageLayout.RelativeFor(Path.Combine(x86, "Battle.net")));
        Assert.Equal(@"AppData\Local\Battle.net", PackageLayout.RelativeFor(Path.Combine(local, "Battle.net")));
        Assert.Equal(@"ProgramData\Battle.net", PackageLayout.RelativeFor(Sys(@"ProgramData\Battle.net")));
        Assert.Equal("RAGEMP", PackageLayout.RelativeFor(Sys("RAGEMP")));
        // Пакет, собранный под другим пользователем: имя пользователя в пакет не попадает.
        Assert.Equal(@"AppData\Roaming\X", PackageLayout.RelativeFor(Sys(@"Users\SomeoneElse\AppData\Roaming\X")));
        // Общие папки — обычные папки диска.
        Assert.Equal(@"Users\Public\Documents\Z", PackageLayout.RelativeFor(Sys(@"Users\Public\Documents\Z")));
        Assert.Equal(@"E\Games\X", PackageLayout.RelativeFor(@"E:\Games\X"));
        Assert.Equal(@"{portableRoot}\Data\RAGEMP", PackageLayout.TargetToken(Sys("RAGEMP")));
    }

    private static (string Root, string Pkg) LegacyPackage()
    {
        var root = Directory.CreateTempSubdirectory("cpl-layout-").FullName;
        var pkg = Path.Combine(root, "Pkg");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        Directory.CreateDirectory(Path.Combine(pkg, "Local", "App"));
        File.WriteAllText(Path.Combine(pkg, "Local", "App", "save.dat"), "progress");
        Directory.CreateDirectory(Path.Combine(pkg, "ProgramFilesX86", "App"));
        File.WriteAllText(Path.Combine(pkg, "ProgramFilesX86", "App", "app.exe"), "exe");
        File.WriteAllText(Path.Combine(pkg, "relink-errors.log"), "old\r\n");

        var config = new PortableConfig();
        config.Profiles.Add(new AppProfile
        {
            Name = "App",
            PortableRoot = "{configDir}",
            Links =
            [
                new LinkRule { Name = "App", Source = Path.Combine(local, "App"), Target = @"{portableRoot}\Local\App" },
                new LinkRule { Name = "App", Source = Path.Combine(x86, "App"), Target = @"{portableRoot}\ProgramFilesX86\App" }
            ],
            Batches = [new BatchRule { Name = "App", Path = @"{portableRoot}\Run.bat", TargetExe = Path.Combine(x86, "App", "app.exe") }]
        });
        ConfigStore.SavePackage(pkg, config);
        return (root, pkg);
    }

    [Fact]
    public void Migrate_dry_run_moves_nothing_and_apply_moves_data_into_Data()
    {
        var (root, pkg) = LegacyPackage();
        try
        {
            var log = new List<string>();
            Assert.Equal(2, PackageLayout.Migrate(pkg, apply: false, log.Add));
            Assert.True(File.Exists(Path.Combine(pkg, "Local", "App", "save.dat")));

            Assert.Equal(2, PackageLayout.Migrate(pkg, apply: true, log.Add));
            Assert.Equal("progress", File.ReadAllText(Path.Combine(pkg, "Data", "AppData", "Local", "App", "save.dat")));
            Assert.True(File.Exists(Path.Combine(pkg, "Data", "Program Files (x86)", "App", "app.exe")));
            Assert.False(Directory.Exists(Path.Combine(pkg, "Local")));
            Assert.False(Directory.Exists(Path.Combine(pkg, "ProgramFilesX86")));
            Assert.False(File.Exists(Path.Combine(pkg, "relink-errors.log")));

            var profile = ConfigStore.Load(pkg).Profiles[0];
            Assert.All(profile.Links, l => Assert.StartsWith(@"{portableRoot}\Data\", l.Target));
            Assert.False(PackageLayout.IsLegacy(profile));
            Assert.Equal(0, PackageLayout.Migrate(pkg, apply: true, log.Add));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Busy_folder_stops_migration_before_anything_moves()
    {
        var (root, pkg) = LegacyPackage();
        try
        {
            // Файл открыт без FILE_SHARE_DELETE — папку с ним переименовать нельзя (как Battle.net 18.12).
            using (File.Open(Path.Combine(pkg, "ProgramFilesX86", "App", "app.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var ex = Assert.Throws<InvalidOperationException>(() => PackageLayout.Migrate(pkg, apply: true, _ => { }));
                Assert.Contains("ничего не тронуто", ex.Message);
                Assert.Contains("ProgramFilesX86", ex.Message);
            }

            Assert.True(File.Exists(Path.Combine(pkg, "Local", "App", "save.dat")));
            Assert.False(Directory.Exists(Path.Combine(pkg, "Data")));
            Assert.True(PackageLayout.IsLegacy(ConfigStore.Load(pkg).Profiles[0]));

            // Отпустили — переезд проходит.
            Assert.Equal(2, PackageLayout.Migrate(pkg, apply: true, _ => { }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Stale_generated_Run_cmd_becomes_a_forwarder_and_hand_written_stays()
    {
        var (root, pkg) = LegacyPackage();
        try
        {
            File.WriteAllText(Path.Combine(pkg, "Run.bat"), "@echo off\r\n");
            File.WriteAllText(Path.Combine(pkg, "Stop.bat"), "@echo off\r\n");
            File.WriteAllText(Path.Combine(pkg, "Run.cmd"),
                "@echo off\r\nrem  Club Portable Linker — запуск пакета: App\r\ncall :relink \"%ProgramFiles%\\App\" \"%PORTABLE_ROOT%ProgramFiles\\App\" /J\r\n");
            File.WriteAllText(Path.Combine(pkg, "Stop.cmd"), "@echo off\r\nrem my own stop script\r\n");

            var log = new List<string>();
            Assert.Equal(1, PackageLayout.RetireStaleScripts(pkg, log.Add));

            var run = File.ReadAllText(Path.Combine(pkg, "Run.cmd"));
            Assert.Contains("call \"%~dp0Run.bat\" %*", run);
            Assert.DoesNotContain(":relink", run);
            Assert.Equal("@echo off\r\nrem my own stop script\r\n", File.ReadAllText(Path.Combine(pkg, "Stop.cmd")));
            Assert.Single(Directory.GetFiles(Path.Combine(pkg, ".portable", "BatchBackups"), "Run.cmd.*.old"));

            Assert.Equal(0, PackageLayout.RetireStaleScripts(pkg, log.Add));   // второй раз — уже переходник
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Run_cmd_that_is_the_current_launcher_is_not_touched()
    {
        var (root, pkg) = LegacyPackage();
        try
        {
            var config = ConfigStore.Load(pkg);
            config.Profiles[0].Batches[0].Path = @"{portableRoot}\Run.cmd";
            ConfigStore.SavePackage(pkg, config);
            File.WriteAllText(Path.Combine(pkg, "Run.bat"), "@echo off\r\n");
            const string body = "@echo off\r\nrem Club Portable Linker — запуск пакета: App\r\n";
            File.WriteAllText(Path.Combine(pkg, "Run.cmd"), body);

            Assert.Equal(0, PackageLayout.RetireStaleScripts(pkg, _ => { }));
            Assert.Equal(body, File.ReadAllText(Path.Combine(pkg, "Run.cmd")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Run_bat_has_one_column_of_windows_paths_and_service_below()
    {
        var (root, pkg) = LegacyPackage();
        try
        {
            PackageLayout.Migrate(pkg, apply: true, _ => { });
            var profile = ConfigStore.Load(pkg).Profiles[0];
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var text = File.ReadAllText(Path.Combine(pkg, "Run.bat"));

            var top = text[..text.IndexOf("ниже служебное", StringComparison.Ordinal)];
            Assert.Contains("call :link \"%LOCALAPPDATA%\\App\"\r\n", top);
            Assert.Contains("call :link \"%ProgramFiles(x86)%\\App\"\r\n", top);
            // Запуск — из реального места пакета, а не через ссылку на C:.
            Assert.Contains("\"%PORTABLE_ROOT%Data\\Program Files (x86)\\App\\app.exe\"", top);
            Assert.DoesNotContain("mklink", top);
            Assert.True(File.Exists(Path.Combine(pkg, "Stop.bat")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Editing_the_column_in_Run_bat_adds_and_removes_links()
    {
        var (root, pkg) = LegacyPackage();
        try
        {
            PackageLayout.Migrate(pkg, apply: true, _ => { });
            var profile = ConfigStore.Load(pkg).Profiles[0];
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var runBat = Path.Combine(pkg, "Run.bat");
            var text = File.ReadAllText(runBat)
                .Replace("call :link \"%LOCALAPPDATA%\\App\"\r\n", "")
                .Replace("call :link \"%ProgramFiles(x86)%\\App\"\r\n",
                    "call :link \"%ProgramFiles(x86)%\\App\"\r\ncall :link \"%ProgramData%\\NewApp\"\r\n");
            File.WriteAllText(runBat, text);

            var synced = ConfigStore.Load(pkg).Profiles[0];
            var sources = synced.Links.Select(l => PackageLayout.RelativeFor(PathTokens.Expand(l.Source, synced))).ToList();
            // Новая папка записана переменной, а не абсолютным путём этого пользователя.
            Assert.Equal(@"%ProgramData%\NewApp", synced.Links.Single(l => l.Source.EndsWith("NewApp")).Source);
            Assert.Contains(@"Program Files (x86)\App", sources);
            Assert.Contains(@"ProgramData\NewApp", sources);
            Assert.DoesNotContain(@"AppData\Local\App", sources);
            Assert.Equal(@"{portableRoot}\Data\ProgramData\NewApp",
                synced.Links.Single(l => l.Source.EndsWith("NewApp")).Target);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Настоящий прогон Run.bat: папку в пакете считает САМ батник — она обязана совпасть
    // с той, что считает линкер. Нужны права администратора (mklink /J в корне C:).
    [Fact]
    public void Stale_but_untouched_Run_bat_does_not_roll_back_the_manifest()
    {
        var (root, pkg) = LegacyPackage();
        try
        {
            PackageLayout.Migrate(pkg, apply: true, _ => { });
            var profile = ConfigStore.Load(pkg).Profiles[0];
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });

            // Линкер убрал ссылку (чистка чужих записей), а Run.bat пересобрать не успел.
            var config = ConfigStore.Load(pkg);
            config.Profiles[0].Links.RemoveAt(0);
            ConfigStore.SavePackage(pkg, config);

            Assert.False(RunBatLinks.IsHandEdited(Path.Combine(pkg, "Run.bat")));
            Assert.Single(ConfigStore.Load(pkg).Profiles[0].Links);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Column_target_outside_the_package_is_ignored()
    {
        var (root, pkg) = LegacyPackage();
        try
        {
            PackageLayout.Migrate(pkg, apply: true, _ => { });
            var profile = ConfigStore.Load(pkg).Profiles[0];
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var runBat = Path.Combine(pkg, "Run.bat");
            var outside = Path.Combine(root, "Elsewhere");
            var text = File.ReadAllText(runBat).Replace("call :link \"%LOCALAPPDATA%\\App\"\r\n",
                $"call :link \"%LOCALAPPDATA%\\App\"\r\ncall :link \"%ProgramData%\\Evil\" \"{outside}\"\r\n");
            File.WriteAllText(runBat, text);

            var synced = ConfigStore.Load(pkg).Profiles[0];
            Assert.DoesNotContain(synced.Links, l => l.Source.EndsWith("Evil"));
            Assert.Equal(2, synced.Links.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Column_line_with_dangerous_source_is_blocked_like_a_manifest_path()
    {
        // Путь, дописанный в столбец руками, проходит ту же IsDangerousSourceRoot, что и путь
        // из manifest: Sync переносит его в профиль, а план (применение и --verify-package)
        // отказывается линковать «Документы» с ошибкой dangerous_source.
        var (root, pkg) = LegacyPackage();
        try
        {
            PackageLayout.Migrate(pkg, apply: true, _ => { });
            var profile = ConfigStore.Load(pkg).Profiles[0];
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var runBat = Path.Combine(pkg, "Run.bat");
            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var text = File.ReadAllText(runBat).Replace("call :link \"%LOCALAPPDATA%\\App\"\r\n",
                $"call :link \"%LOCALAPPDATA%\\App\"\r\ncall :link \"{docs}\"\r\n");
            File.WriteAllText(runBat, text);

            var synced = ConfigStore.Load(pkg).Profiles[0];
            var plan = PortableEngine.CreatePlan(synced);
            Assert.True(plan.HasBlockingIssues);
            Assert.Contains(plan.Issues, i => i.Code == "dangerous_source"
                && string.Equals(i.Path?.TrimEnd('\\'), docs.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

            // Execute в тесте не зовём: он блокируется тем же планом, а на живых «Документах»
            // проверять это незачем.
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Nested_links_migrate_parent_first()
    {
        var (root, pkg) = LegacyPackage();
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Directory.CreateDirectory(Path.Combine(pkg, "Local", "App", "Cache"));
            File.WriteAllText(Path.Combine(pkg, "Local", "App", "Cache", "c.bin"), "cache");
            var config = ConfigStore.Load(pkg);
            config.Profiles[0].Links.Add(new LinkRule { Name = "Cache", Source = Path.Combine(local, "App", "Cache"), Target = @"{portableRoot}\Local\App\Cache" });
            ConfigStore.SavePackage(pkg, config);

            Assert.Equal(3, PackageLayout.Migrate(pkg, apply: true, _ => { }));
            Assert.Equal("cache", File.ReadAllText(Path.Combine(pkg, "Data", "AppData", "Local", "App", "Cache", "c.bin")));
            Assert.Equal("progress", File.ReadAllText(Path.Combine(pkg, "Data", "AppData", "Local", "App", "save.dat")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Same_package_link_is_relinked_only_when_old_place_is_gone()
    {
        var (root, pkg) = LegacyPackage();
        try
        {
            var oldPlace = Path.Combine(pkg, "Local", "App");
            var newPlace = Path.Combine(pkg, "Data", "AppData", "Local", "App");
            Directory.CreateDirectory(newPlace);
            var source = Path.Combine(root, "WinApp");
            try
            {
                Directory.CreateSymbolicLink(source, oldPlace);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return;   // без прав на ссылки проверять нечего
            }

            // Старое место живое (данные там), а цель — другая папка пакета: блок.
            Assert.NotNull(PortableEngine.FindConflictingPackage(source, newPlace));

            // Старое место уехало (переезд) — ссылка висячая: перепривязываем без блока.
            Directory.Delete(oldPlace, recursive: true);
            Assert.Null(PortableEngine.FindConflictingPackage(source, newPlace));
            Directory.Delete(source);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Link_to_a_disconnected_drive_is_not_overwritten()
    {
        var free = Enumerable.Range('G', 20).Select(c => $"{(char)c}:\\")
            .FirstOrDefault(d => !Directory.Exists(d));
        if (free is null)
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("cpl-gone-").FullName;
        try
        {
            var source = Path.Combine(root, "WinApp");
            try
            {
                Directory.CreateSymbolicLink(source, free + @"Programs\Pkg\Data\App");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return;
            }

            var owner = PortableEngine.FindConflictingPackage(source, Path.Combine(root, "Mine"));
            Assert.NotNull(owner);
            Assert.Contains("не подключён", owner);
            Directory.Delete(source);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Path_rewrite_respects_name_boundary()
    {
        var text = "set A=%PORTABLE_ROOT%ProgramData\\Battle.net\r\nset B=%PORTABLE_ROOT%ProgramData\\Battle.net_components\r\nset C=\"%PORTABLE_ROOT%ProgramData\\Battle.net\\x\"";
        var result = PackageLayout.ReplacePath(text, "%PORTABLE_ROOT%ProgramData\\Battle.net", "%PORTABLE_ROOT%Data\\ProgramData\\Battle.net");
        Assert.Contains("A=%PORTABLE_ROOT%Data\\ProgramData\\Battle.net\r\n", result);
        Assert.Contains("B=%PORTABLE_ROOT%ProgramData\\Battle.net_components", result);
        Assert.Contains("C=\"%PORTABLE_ROOT%Data\\ProgramData\\Battle.net\\x\"", result);
    }

    [Fact]
    public void Generated_Run_bat_links_the_same_folders_the_linker_expects()
    {
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("cpl-layout-run-").FullName;
        var tag = "cpl-layout-" + Guid.NewGuid().ToString("N")[..8];
        var sysSource = Sys(tag);
        var userSource = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), tag + " (x86) & co");
        try
        {
            var pkg = Path.Combine(root, "Пакет с пробелом");
            var profile = new AppProfile
            {
                Name = "Test",
                PortableRoot = pkg,
                Links =
                [
                    new LinkRule { Name = "sys", Source = sysSource, Target = PackageLayout.TargetToken(sysSource) },
                    new LinkRule { Name = "user", Source = userSource, Target = PackageLayout.TargetToken(userSource) }
                ],
                // Запускатель в версионной папке, которой уже нет: программа «обновилась».
                Batches = [new BatchRule { Name = "Test", Path = @"{portableRoot}\Run.bat", TargetExe = Path.Combine(sysSource, "Versions", "version-0000000000000000", "hostname.exe") }]
            };
            foreach (var link in profile.Links)
            {
                var target = PathTokens.Expand(link.Target, profile);
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "marker.txt"), link.Name);
            }

            var fresh = Path.Combine(PathTokens.Expand(profile.Links[0].Target, profile), "Versions", "version-1111111111111111");
            Directory.CreateDirectory(fresh);
            File.Copy(Path.Combine(Environment.SystemDirectory, "hostname.exe"), Path.Combine(fresh, "hostname.exe"));

            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });

            var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{Path.Combine(pkg, "Run.bat")}\"\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            psi.Environment["CPL_NOPAUSE"] = "1";
            using var process = Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(60_000);

            Assert.True(process.ExitCode == 0, output);
            Assert.DoesNotContain("[ОШИБКА]", output);
            Assert.Equal("sys", File.ReadAllText(Path.Combine(sysSource, "marker.txt")));
            Assert.Equal("user", File.ReadAllText(Path.Combine(userSource, "marker.txt")));
            Assert.Equal(PathTokens.Expand(profile.Links[1].Target, profile), new DirectoryInfo(userSource).LinkTarget);
        }
        finally
        {
            foreach (var link in new[] { sysSource, userSource })
            {
                if (Directory.Exists(link) && new DirectoryInfo(link).LinkTarget is not null)
                {
                    Directory.Delete(link);
                }
            }

            // hostname.exe, который запустил Run.bat, мог ещё не закрыться.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                    break;
                }
                catch (UnauthorizedAccessException) when (attempt < 20)
                {
                    Thread.Sleep(100);
                }
            }
        }
    }

    // Electron-лаунчер (Majestic) при обновлении удаляет свою папку через ссылку: пакет пустеет, новая
    // версия встаёт на C:. Run.bat забирает её; если C: уже откатился, возвращает запасную копию.
    [Fact]
    public void Self_updating_launcher_survives_update_and_rollback()
    {
        var root = Directory.CreateTempSubdirectory("cpl-spare-").FullName;
        var source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cpl-spare-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var profile = new AppProfile
            {
                Name = "Spare",
                PortableRoot = root,
                Links = [new LinkRule { Name = "app", Source = source, Target = PackageLayout.TargetToken(source) }],
                Batches = [new BatchRule { Name = "Spare", Path = @"{portableRoot}\Run.bat", TargetExe = Path.Combine(source, "app.exe") }],
                LauncherStamps = []
            };
            var target = PathTokens.Expand(profile.Links[0].Target, profile);
            void Install(string folder, string version)
            {
                Directory.CreateDirectory(Path.Combine(folder, "resources"));
                File.WriteAllText(Path.Combine(folder, "resources", "app-update.yml"), "provider: generic");
                File.WriteAllText(Path.Combine(folder, "version.txt"), version);
                File.Copy(Path.Combine(Environment.SystemDirectory, "hostname.exe"), Path.Combine(folder, "app.exe"));
            }

            void Run()
            {
                var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{Path.Combine(root, "Run.bat")}\"\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                psi.Environment["CPL_NOPAUSE"] = "1";
                using var process = Process.Start(psi)!;
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit(60_000);
                Assert.True(process.ExitCode == 0, output);
            }

            // Так удаляет обновлятор: файлы через ссылку, потом саму ссылку.
            void Wipe()
            {
                // Run.bat запускает app.exe и не ждёт: пока тот жив (или его проверяет антивирус), файл занят.
                // Настоящий обновлятор тоже сперва дожидается закрытия программы.
                foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
                {
                    for (var deadline = DateTime.UtcNow.AddSeconds(20); ;)
                    {
                        try { File.Delete(file); break; }
                        catch (UnauthorizedAccessException) when (DateTime.UtcNow < deadline) { Thread.Sleep(200); }
                    }
                }

                foreach (var folder in Directory.GetDirectories(source)) Directory.Delete(folder, true);
                Directory.Delete(source);
                Assert.Empty(Directory.GetFileSystemEntries(target));
            }

            Install(target, "1");
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            Assert.Contains(" absorb", File.ReadAllText(Path.Combine(root, "Run.bat")));
            Run();
            Assert.Equal(target, new DirectoryInfo(source).LinkTarget);

            Wipe();
            Install(source, "2");
            Run();
            Assert.Equal("2", File.ReadAllText(Path.Combine(target, "version.txt")));
            Assert.Equal(target, new DirectoryInfo(source).LinkTarget);

            Wipe();
            Run();
            Assert.Equal("1", File.ReadAllText(Path.Combine(source, "version.txt")));
            Assert.Equal(target, new DirectoryInfo(source).LinkTarget);

            // Копия идёт за версией в пакете, а пустой пакет её не затирает.
            File.WriteAllText(Path.Combine(target, "new.txt"), "x");
            SpareCopy.Refresh(profile, _ => { });
            Assert.True(File.Exists(Path.Combine(SpareCopy.PathFor(root, source), "new.txt")));
            Wipe();
            SpareCopy.Refresh(profile, _ => { });
            Assert.True(File.Exists(Path.Combine(SpareCopy.PathFor(root, source), "app.exe")));
        }
        finally
        {
            if (Directory.Exists(source)) Directory.Delete(source, recursive: new DirectoryInfo(source).LinkTarget is null);
            Directory.Delete(root, recursive: true);
        }
    }

    // Пара config.ini + Data — это и обычная игра: раньше её папку принимали за готовый пакет.
    [Fact]
    public void Game_with_config_ini_and_data_is_not_a_ready_package()
    {
        var root = Directory.CreateTempSubdirectory("cpl-layout-ini-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "config.ini"), "[Video]\r\nWidth=1920\r\n");
            Directory.CreateDirectory(Path.Combine(root, "Data", "Levels"));
            Assert.False(AutoPortableBuilder.LooksLikePortableLayout(root));
            Directory.CreateDirectory(Path.Combine(root, "Data", "Program Files"));
            Assert.True(AutoPortableBuilder.LooksLikePortableLayout(root));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

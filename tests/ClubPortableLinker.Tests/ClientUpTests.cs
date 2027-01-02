using System.Diagnostics;
using System.Security.Principal;
using ClubPortableLinker;
using Microsoft.Win32;

namespace ClubPortableLinker.Tests;

// Клиентский старт (2026-12-20): Run.bat делится на машинную часть (ссылки вне профиля,
// реестр машины, службы — нужен админ) и пользовательскую (ссылки в профиле, HKCU, запуск —
// от имени того, кто запустил). ClientUp делает машинную часть при загрузке ПК.
public class ClientUpTests
{
    private const string UpKey = @"SOFTWARE\ClubPortableLinker\Up";

    [Fact]
    public void Run_bat_has_two_parts_and_never_restarts_itself_whole_as_admin()
    {
        var root = Directory.CreateTempSubdirectory("cpl-up-text-").FullName;
        try
        {
            var profile = Profile(root, out _, out _);
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var text = File.ReadAllText(Path.Combine(root, "Run.bat"));

            Assert.Contains("if /i \"%~1\"==\"/cpl-machine\" goto :machine_only", text);
            Assert.Contains(":machine_only", text);
            Assert.Contains(":elevate", text);
            // Повышенная копия делает ТОЛЬКО машинную часть и ждётся (-Wait), запуск — в этом окне.
            Assert.Contains("-ArgumentList '/cpl-machine' -Wait -PassThru", text);
            Assert.DoesNotContain("call :admin", text);
            Assert.Contains($"set \"CPL_UP={PortableEngine.UpMarkName(profile, profile.Batches[0])}\"", text);

            // Машинная часть заканчивается до запуска программы.
            var machine = text.IndexOf(":machine_only", StringComparison.Ordinal);
            var machineEnd = text.IndexOf("goto :end", machine, StringComparison.Ordinal);
            Assert.DoesNotContain("start \"", text[machine..machineEnd]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Package_count_is_read_from_the_boot_script()
    {
        Assert.Equal(2, ClientUp.CountPackages("@echo off\r\ncall :one \"D:\\Programs\\Epic\"\r\ncall :one \"D:\\Programs\\EA\"\r\ngoto :eof\r\n:one\r\nrem call :one \"x\"\r\n"));
        Assert.Equal(0, ClientUp.CountPackages(""));
    }

    [Fact]
    public void Link_column_is_still_readable_and_not_hand_edited()
    {
        var root = Directory.CreateTempSubdirectory("cpl-up-column-").FullName;
        try
        {
            var profile = Profile(root, out var machinePath, out var userPath);
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var runBat = Path.Combine(root, "Run.bat");

            var column = RunBatLinks.Read(runBat, root);
            Assert.NotNull(column);
            Assert.Contains(column!, e => string.Equals(e.Source, machinePath, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(column!, e => string.Equals(e.Source, userPath, StringComparison.OrdinalIgnoreCase));
            Assert.False(RunBatLinks.IsHandEdited(runBat));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Up_mark_is_stable_and_changes_with_the_machine_part()
    {
        var root = Directory.CreateTempSubdirectory("cpl-up-mark-").FullName;
        try
        {
            var profile = Profile(root, out _, out _);
            var first = PortableEngine.UpMarkName(profile, profile.Batches[0]);
            Assert.Equal(first, PortableEngine.UpMarkName(profile, profile.Batches[0]));
            Assert.Matches("^[A-Za-z0-9_-]+-[0-9a-f]{12}$", first);

            profile.Links.Add(new LinkRule
            {
                Name = "more",
                Source = @"C:\ProgramData\cpl-up-more",
                Target = PackageLayout.TargetToken(@"C:\ProgramData\cpl-up-more")
            });
            Assert.NotEqual(first, PortableEngine.UpMarkName(profile, profile.Batches[0]));

            // Кириллица в имени пакета не попадает в имя значения реестра.
            profile.Name = "Лаунчер";
            Assert.StartsWith("pkg-", PortableEngine.UpMarkName(profile, profile.Batches[0]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // 22.12.2026 на живом ПК: диск появился позже ожидания — не подключился ни один пакет, а
    // пакеты с Run.cmd пропускались всегда. Скрипт исполняется по-настоящему.
    [Fact]
    public void Boot_script_connects_ready_disks_and_run_cmd_packages()
    {
        var root = Directory.CreateTempSubdirectory("cpl-up-run-").FullName;
        try
        {
            var absent = Enumerable.Range('G', 20).Select(c => (char)c + @":\").First(d => !Directory.Exists(d));
            string Package(string name, string run)
            {
                var dir = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
                File.WriteAllText(Path.Combine(dir, run), "@echo off\r\nrem /cpl-machine\r\necho %1>\"%~dp0called.txt\"\r\nexit /b 0\r\n");
                return dir;
            }

            var bat = Package("Bat", "Run.bat");
            var cmd = Package("Cmd", "Run.cmd");
            Directory.CreateDirectory(Path.Combine(root, "ClubPortableLinker"));
            var script = Path.Combine(root, "up.bat");
            File.WriteAllText(script, ClientUp.BuildScript([absent + @"Programs\Late", bat, cmd], waitSeconds: 1));

            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c \"\"{script}\"\"") { UseShellExecute = false, CreateNoWindow = true };
            psi.Environment["ProgramData"] = root;
            using var process = System.Diagnostics.Process.Start(psi)!;
            Assert.True(process.WaitForExit(60000));

            Assert.StartsWith("/cpl-machine", File.ReadAllText(Path.Combine(bat, "called.txt")));
            Assert.StartsWith("/cpl-machine", File.ReadAllText(Path.Combine(cmd, "called.txt")));
            var log = File.ReadAllText(Path.Combine(root, "ClubPortableLinker", "client-up.log"));
            Assert.Contains("Cmd code 0", log);
            Assert.Contains($"disk {absent} not ready", log);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(log, "Bat code 0"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Client_up_script_calls_only_new_run_bats_in_machine_mode()
    {
        var script = ClientUp.BuildScript([@"D:\Programs\Epic", @"E:\Programs\Mike's 100% Launcher"]);

        Assert.Contains("call :one \"D:\\Programs\\Epic\"", script);
        Assert.Contains("call :one \"E:\\Programs\\Mike's 100%% Launcher\"", script);
        Assert.Contains("if exist \"D:\\\"", script);
        Assert.Contains("if exist \"E:\\\"", script);
        // Старый Run.bat принял бы /cpl-machine за аргумент и запустил лаунчер от SYSTEM.
        Assert.Contains("findstr /c:\"/cpl-machine\"", script);
        Assert.Contains("\"%CPL_RUN%\" /cpl-machine", script);
        Assert.Contains("set \"CPL_NOPAUSE=1\"", script);
        // «code 0>>журнал» = перенаправление потока 0: код должен писаться редиректом в начале.
        Assert.Contains(">>\"%LOG%\" echo %date% %time% %~nx1 code %errorlevel%", script);
        Assert.DoesNotContain("%errorlevel%>>", script);
        Assert.DoesNotMatch("[А-Яа-яЁё]", script);
    }

    // НАСТОЯЩИЙ прогон: /cpl-machine ставит ссылку вне профиля, НЕ трогает ссылку в профиле
    // и ставит метку. Потом обычный запуск под админом доделывает профиль.
    [Fact]
    public void Machine_only_links_outside_profile_and_marks_then_full_run_links_profile()
    {
        if (!IsAdmin())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("cpl-up-run-").FullName;
        AppProfile? profile = null;
        string machinePath = "", userPath = "";
        try
        {
            profile = Profile(root, out machinePath, out userPath);
            Directory.CreateDirectory(PackageLayout.TargetFor(root, machinePath));
            Directory.CreateDirectory(PackageLayout.TargetFor(root, userPath));
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var mark = PortableEngine.UpMarkName(profile, profile.Batches[0]);

            var (code, output) = RunBat(root, "/cpl-machine");
            Assert.True(code == 0, output);
            Assert.True(IsJunction(machinePath), "машинная часть должна поставить ссылку вне профиля\n" + output);
            Assert.False(Directory.Exists(userPath), "ссылка в профиле — дело пользовательской части\n" + output);
            using (var up = Registry.LocalMachine.OpenSubKey(UpKey))
            {
                Assert.True(up?.GetValue(mark) is not null, "метка машинной части должна стоять\n" + output);
            }

            (code, output) = RunBat(root, "");
            Assert.True(code == 0, output);
            Assert.True(IsJunction(userPath), "обычный запуск под админом ставит и ссылку в профиле\n" + output);
        }
        finally
        {
            foreach (var link in new[] { machinePath, userPath })
            {
                if (link.Length > 0 && IsJunction(link))
                {
                    Directory.Delete(link);
                }
            }

            if (profile is not null)
            {
                using var up = Registry.LocalMachine.OpenSubKey(UpKey, writable: true);
                up?.DeleteValue(PortableEngine.UpMarkName(profile, profile.Batches[0]), throwOnMissingValue: false);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    private static AppProfile Profile(string root, out string machinePath, out string userPath)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        machinePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "cpl-up-" + tag);
        userPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cpl-up-" + tag);
        return new AppProfile
        {
            Name = "UpTest",
            PortableRoot = root,
            Links =
            [
                new LinkRule { Name = "machine", Source = machinePath, Target = PackageLayout.TargetToken(machinePath) },
                new LinkRule { Name = "user", Source = userPath, Target = PackageLayout.TargetToken(userPath) }
            ],
            Batches = [new BatchRule { Name = "UpTest", Path = @"{portableRoot}\Run.bat", TargetExe = Path.Combine(Environment.SystemDirectory, "hostname.exe") }]
        };
    }

    private static (int Code, string Output) RunBat(string root, string args)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{Path.Combine(root, "Run.bat")}\" {args}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        psi.Environment["CPL_NOPAUSE"] = "1";
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(60_000);
        return (process.ExitCode, output);
    }

    private static bool IsJunction(string path) =>
        Directory.Exists(path) && new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static bool IsAdmin() =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
}

// Список автоподключения без шума: рабочий стол, папка exe и отложенные копии не подключаем.
public class ClientUpEligibleTests
{
    [Fact]
    public void System_drive_and_retired_copies_are_skipped()
    {
        var skipped = new List<string>();
        var result = ClientUp.Eligible(
            [
                @"D:\Programs\Ubisoft",
                @"C:\Users\Admin\Desktop\Epic",
                @"D:\Club\_old\Epic",
                @"E:\Backup\EA",
                @"D:\Programs\Steam_old",
                @"D:\Programs\Oldenburg"          // «old» в имени — не повод
            ],
            @"C:\",
            skipped,
            liveFolder: _ => null);

        Assert.Equal([@"D:\Programs\Ubisoft", @"D:\Programs\Oldenburg"], result);
        Assert.Equal(4, skipped.Count);
        Assert.Contains(skipped, s => s.Contains("системном диске"));
        Assert.Contains(skipped, s => s.Contains("«_old»"));
    }

    // Программа живёт на C:, пакет не применён: загрузка не должна менять её на пакетную.
    [Fact]
    public void Package_with_a_live_folder_on_c_is_not_connected_at_boot()
    {
        var skipped = new List<string>();
        var result = ClientUp.Eligible([@"D:\Programs\Minecraft", @"D:\Programs\Ubisoft"], @"C:\", skipped,
            p => p.EndsWith("Minecraft") ? @"C:\Program Files (x86)\Minecraft Launcher" : null);

        Assert.Equal([@"D:\Programs\Ubisoft"], result);
        Assert.Contains("Minecraft Launcher", Assert.Single(skipped));
    }

    [Fact]
    public void Live_folder_is_a_real_folder_with_files_not_a_link_or_an_empty_one()
    {
        var root = Directory.CreateTempSubdirectory("cpl-up-live-").FullName;
        try
        {
            var live = Directory.CreateDirectory(Path.Combine(root, "live", "sub")).Parent!.FullName;
            File.WriteAllText(Path.Combine(live, "sub", "a.txt"), "x");
            var empty = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName;
            var link = Path.Combine(root, "link");
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{live}\"") { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();
            Assert.True(Directory.Exists(link));

            Assert.Null(ClientUp.LiveSource([link, empty, Path.Combine(root, "none")]));
            Assert.Equal(live, ClientUp.LiveSource([link, empty, live]));
            Directory.Delete(link);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("<Settings><DisallowStartIfOnBatteries>true</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>true</StopIfGoingOnBatteries></Settings>", true)]
    [InlineData("<Settings></Settings>", true)]
    [InlineData("<Settings><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries></Settings>", false)]
    public void Task_must_start_on_battery(string xml, bool needsFix) => Assert.Equal(needsFix, ClientUp.NeedsBatteryFix(xml));

    [Fact]
    public void Lost_disk_is_noticed_before_the_list_is_rewritten()
    {
        var script = ClientUp.BuildScript([@"D:\Programs\Epic", @"E:\Programs\EA"]);
        Assert.Equal(@"E:\", ClientUp.MissingDisk(script, d => d == @"D:\"));
        Assert.Null(ClientUp.MissingDisk(script, _ => true));
    }
}

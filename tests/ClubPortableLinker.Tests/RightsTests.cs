using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using ClubPortableLinker;
using Microsoft.Win32;

namespace ClubPortableLinker.Tests;

// Прогон пакетов на чистой Windows 24.12.2026: права служб и веток реестра терялись, COM-сервер
// Ubisoft не попадал в пакет, настройки RSI оставались на C:, Stop.bat ждал зависшую службу вечно.
public class RightsTests
{
    private const string Default = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";

    private static byte[] Descriptor(string sddl)
    {
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    [Fact]
    public void Ordinary_service_rights_need_no_extra_command()
    {
        Assert.Equal("", AutoPortableBuilder.ServiceSddl(null));
        Assert.Equal("", AutoPortableBuilder.ServiceSddl([1, 2, 3]));
        Assert.Equal("", AutoPortableBuilder.ServiceSddl(Descriptor(Default)));
    }

    [Theory]
    [InlineData("(A;;RPWP;;;BU)", "S-1-5-32-545")]                      // Steam
    [InlineData("(A;;LCRPWP;;;WD)", "S-1-1-0")]                         // BattlEye
    [InlineData("(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;IU)", "S-1-5-4")]     // BlueStacks: полный доступ
    public void Installer_may_let_users_start_the_service_but_never_change_it(string ace, string sid)
    {
        var sddl = AutoPortableBuilder.ServiceSddl(Descriptor(Default + ace));

        var given = new RawSecurityDescriptor(sddl).DiscretionaryAcl!.OfType<CommonAce>()
            .Where(a => a.SecurityIdentifier.Value == sid).Aggregate(0, (mask, a) => mask | a.AccessMask);
        Assert.Equal(0x10, given & 0x10);                 // запуск
        Assert.Equal(0, given & (0x2 | 0xD0000));         // настройка, удаление, права, владелец
    }

    // Службу от SYSTEM, чьи файлы может подменить игрок, запускать ему не даём.
    [Fact]
    public void Service_with_writable_files_keeps_ordinary_rights()
    {
        var service = new AutoPortableBuilder.PackageService("zbx", 16, 3, @"""C:\Zorblax\s.exe"" /svc", "Zorblax", "", Default + "(A;;0x30;;;S-1-5-32-545)");

        Assert.Equal(service.UserSddl, AutoPortableBuilder.UserRightsFor(new AppProfile { Name = "Zorblax" }, service, _ => null));
        Assert.Equal("", AutoPortableBuilder.UserRightsFor(new AppProfile { Name = "Zorblax" }, service, path => path == @"C:\Zorblax" ? "Пользователи" : null));
    }

    [Fact]
    public void Rights_from_recipes_are_real_descriptors_that_let_users_start_the_service()
    {
        foreach (var service in RecipeStore.BuiltIn.SelectMany(r => r.Services))
        {
            Assert.NotEqual("", AutoPortableBuilder.ServiceSddl(Descriptor(service.Sddl)));
        }
    }

    // Старый пакет уже пересоздал службу без прав: без запуска обычным пользователем Epic обновляется по кругу.
    [Fact]
    public void Epic_updater_gets_its_original_rights_even_when_this_pc_lost_them()
    {
        var service = new AutoPortableBuilder.PackageService("EpicGamesUpdater", 16, 3, @"""C:\Epic\u.exe""", "Epic", "");
        var users = new RawSecurityDescriptor(AutoPortableBuilder.UserRightsFor(new AppProfile { Name = "Zorblax" }, service, _ => null)).DiscretionaryAcl!.OfType<CommonAce>()
            .Single(a => a.SecurityIdentifier.Value == "S-1-5-32-545");

        Assert.Equal(0x20070, users.AccessMask);   // RPWPDTRC: ровно то, что дал установщик Epic
        Assert.Equal("", AutoPortableBuilder.UserRightsFor(new AppProfile { Name = "Zorblax" }, service with { Name = "Zorblax" }, _ => null));
    }

    [Fact]
    public void Rights_of_unknown_accounts_are_not_carried_to_another_pc()
    {
        Assert.Equal("", AutoPortableBuilder.ServiceSddl(Descriptor(Default + "(A;;RPWP;;;S-1-5-21-1-2-3-1001)")));
    }

    [Theory]
    [InlineData(@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs", true)]
    [InlineData(@"SOFTWARE\Zorblax", true)]
    [InlineData(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Zorblax", false)]
    [InlineData(@"SOFTWARE\WOW6432Node\Microsoft\Zorblax", false)]
    [InlineData(@"SOFTWARE\Classes\zorblax", false)]
    [InlineData(@"SOFTWARE\Policies\Zorblax", false)]
    [InlineData("SOFTWARE\\Zor\"blax", false)]
    public void Rights_are_restored_only_inside_the_vendor_branch(string key, bool expected) =>
        Assert.Equal(expected, AutoPortableBuilder.IsProgramBranch(key));

    // Живой прогон сгенерированной строки через cmd: апостроф и процент в имени ветки.
    [Fact]
    public void Registry_right_is_really_applied_by_the_batch_line()
    {
        if (!OperatingSystem.IsWindows() || !IsAdmin())
        {
            return;
        }

        var name = @"SOFTWARE\cpl-rights-" + Guid.NewGuid().ToString("N");
        var key = name + @"\Mike's 100%";
        var bat = Path.Combine(Path.GetTempPath(), "cpl-rights-" + Guid.NewGuid().ToString("N") + ".bat");
        try
        {
            using (Registry.LocalMachine.CreateSubKey(key)) { }
            var lines = AutoPortableBuilder.RegistryRightsLines([new AutoPortableBuilder.RegistryRight(key, "S-1-5-32-545", (int)RegistryRights.FullControl, 0)]);
            File.WriteAllLines(bat, ["@echo off", .. lines]);
            using (var cmd = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"\"{bat}\"\"") { UseShellExecute = false, CreateNoWindow = true })!)
            {
                Assert.True(cmd.WaitForExit(60_000));
            }

            using var opened = Registry.LocalMachine.OpenSubKey(key)!;
            Assert.Contains(opened.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).OfType<RegistryAccessRule>(),
                r => r.IdentityReference.Value == "S-1-5-32-545" && r.RegistryRights == RegistryRights.FullControl);
        }
        finally
        {
            File.Delete(bat);
            Registry.LocalMachine.DeleteSubKeyTree(name, false);
        }
    }

    [Fact]
    public void Rights_are_set_only_on_a_service_created_by_the_package()
    {
        var line = AutoPortableBuilder.ServiceCreateLine(new AutoPortableBuilder.PackageService(
            "zbx", 16, 3, @"""C:\Program Files (x86)\Zorblax\s.exe""", "Zorblax", "LocalSystem", Default));

        Assert.StartsWith("sc query \"zbx\" >nul 2>nul || sc create \"zbx\" ", line);
        Assert.EndsWith($" && sc sdset \"zbx\" \"{Default}\" >nul 2>nul", line);
        var parsed = AutoPortableBuilder.ParseServiceLine(line);
        Assert.Equal(("zbx", "Zorblax"), (parsed!.Name, parsed.DisplayName));
    }

    // cmd: «есть || создать && права» — у существующей службы права не трогаем.
    [Theory]
    [InlineData("ver", "")]
    [InlineData("cd .\\no-such-folder", "created rights")]
    public void Cmd_reads_the_line_as_intended(string query, string expected)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var cmd = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c \"{query} >nul 2>nul || echo created&& echo rights\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        })!;
        Assert.Equal(expected, string.Join(" ", cmd.StandardOutput.ReadToEnd().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    }

    // Пакет не подключён: на C: нет ни ссылки, ни службы, ни прав ветки. Пересборка не должна их потерять.
    private static (AppProfile Profile, string Script, string Windows) Unlinked(string dir)
    {
        var windows = Path.Combine(dir, "not-linked", "Zorblax");
        var data = Directory.CreateDirectory(Path.Combine(dir, "Data", "Zorblax")).FullName;
        File.WriteAllText(Path.Combine(data, "s.exe"), "");
        var registry = Directory.CreateDirectory(Path.Combine(dir, ".portable", "Registry")).FullName;
        File.WriteAllText(Path.Combine(registry, "z.reg"), "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_LOCAL_MACHINE\\SOFTWARE\\cpl-absent-zbx]\r\n");
        var profile = new AppProfile
        {
            Name = "Zorblax", PortableRoot = dir, RegistryFiles = [Path.Combine(registry, "z.reg")],
            Links = [new LinkRule { Name = "Zorblax", Source = windows, Target = data }]
        };
        return (profile, Path.Combine(dir, ".portable", AutoPortableBuilder.ServicesPreRunFile), windows);
    }

    private static AutoPortableBuilder.PackageService Service(string name, string image, string sddl = "") => new(name, 16, 2, image, name, "", sddl);

    [Fact]
    public void Rebuilding_an_unlinked_package_loses_neither_services_nor_registry_rights()
    {
        var dir = Directory.CreateTempSubdirectory("cpl-keep-").FullName;
        try
        {
            var (profile, script, windows) = Unlinked(dir);
            var right = new AutoPortableBuilder.RegistryRight(@"SOFTWARE\cpl-absent-zbx", "S-1-5-32-545", 131078, 0);
            var foreign = right with { Key = @"SOFTWARE\Other" };
            var account = right with { Sid = "S-1-5-21-1-2-3-1001" };
            File.WriteAllLines(script,
            [
                AutoPortableBuilder.ServiceCreateLine(Service("zbxsvc", "\"" + Path.Combine(windows, "s.exe") + "\" /svc")),
                AutoPortableBuilder.ServiceCreateLine(Service("zbxgone", Path.Combine(windows, "gone.exe"))),
                AutoPortableBuilder.ServiceCreateLine(Service("zbxoutside", Path.Combine(Environment.SystemDirectory, "cmd.exe"))),
                .. AutoPortableBuilder.RegistryRightsLines([right, foreign, account])
            ]);

            AutoPortableBuilder.WriteServicesPreRun(profile, dir, _ => { });

            var text = File.ReadAllText(script);
            Assert.Contains("sc create \"zbxsvc\" type= own start= auto", text);
            Assert.Contains("sc start \"zbxsvc\"", text);
            Assert.DoesNotContain("zbxgone", text);
            Assert.DoesNotContain("zbxoutside", text);
            Assert.Contains(@"S-1-5-32-545|131078|0|SOFTWARE\cpl-absent-zbx", text);
            Assert.DoesNotContain(@"SOFTWARE\Other", text);
            Assert.DoesNotContain("S-1-5-21", text);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // Старый пакет Epic на ПК, где он не подключён: живой службы нет, но она записана в скрипте пакета без прав.
    // «Починить» говорило «Готово», а Epic у игрока дальше обновлялся по кругу.
    [Fact]
    public void Missing_service_rights_are_seen_even_when_the_package_is_not_linked_here()
    {
        var dir = Directory.CreateTempSubdirectory("cpl-unlinked-").FullName;
        try
        {
            var (profile, script, windows) = Unlinked(dir);
            profile.Name = "Epic";
            File.WriteAllLines(script, [AutoPortableBuilder.ServiceCreateLine(Service("EpicGamesUpdater", "\"" + Path.Combine(windows, "s.exe") + "\""))]);

            Assert.Equal(["служба EpicGamesUpdater"], AutoPortableBuilder.MissingRights(profile, dir));
            AutoPortableBuilder.WriteServicesPreRun(profile, dir, _ => { });

            Assert.Contains("sc sdset \"EpicGamesUpdater\"", File.ReadAllText(script));
            Assert.Empty(AutoPortableBuilder.MissingRights(profile, dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // Скрипт лежит на игровом диске и исполняется под админом: подправленное в нём не должно закрепиться.
    [Fact]
    public void Tampered_script_does_not_survive_the_rebuild()
    {
        var dir = Directory.CreateTempSubdirectory("cpl-tamper-").FullName;
        try
        {
            var (profile, script, windows) = Unlinked(dir);
            var exe = Path.Combine(windows, "s.exe");
            var services = new List<AutoPortableBuilder.PackageService>();
            File.WriteAllLines(script,
            [
                AutoPortableBuilder.ServiceCreateLine(Service("zbxtail", exe, "D:(A;;GA;;;WD)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;WD)")) + " & calc.exe",
                "sc start \"zbxtail\" >nul 2>nul & calc.exe",
                AutoPortableBuilder.ServiceCreateLine(Service("zbxpath", "\"" + exe + "\" & calc.exe")),
                AutoPortableBuilder.ServiceCreateLine(Service("zbxname & calc.exe", exe))
            ]);

            AutoPortableBuilder.AddFromPreviousScript(profile, script, services);

            var kept = Assert.Single(services);
            Assert.Equal("zbxtail", kept.Name);
            Assert.DoesNotContain("calc", AutoPortableBuilder.ServiceCreateLine(kept));
            var everyone = new RawSecurityDescriptor(kept.UserSddl).DiscretionaryAcl!.OfType<CommonAce>().Where(a => a.SecurityIdentifier.Value == "S-1-1-0");
            Assert.All(everyone, a => Assert.Equal(0, a.AccessMask & ~0x201FD));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Com_server_is_found_by_its_exe_together_with_app_id()
    {
        const string main = @"C:\Program Files\Zorblax";
        const string classes = @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\";
        const string own = "{11111111-1111-1111-1111-111111111111}";
        var registry = new FakeRegistryView()
            .Set(classes + @"CLSID\" + own, "AppId", own).Set(classes + @"CLSID\" + own + @"\LocalServer32", "", main + @"\ext.exe")
            .Set(classes + @"AppID\" + own, "", "Zorblax")
            .Set(classes + @"CLSID\{2}\LocalServer32", "", @"C:\Other\o.exe")
            .Set(classes + @"CLSID\{3}\InprocServer32", "", main + @"\shell.dll");

        const string xbox = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Xbox\GamingApp\Extensions\";
        registry.Set(xbox + @"CLSID\XPOWN", "", own.Trim('{', '}')).Set(xbox + @"Data\XPOWN", "Name", "Zorblax")
            .Set(xbox + @"CLSID\XPOTHER", "", "22222222-2222-2222-2222-222222222222");

        Assert.Equal([classes + @"CLSID\" + own, classes + @"AppID\" + own, xbox + @"CLSID\XPOWN", xbox + @"Data\XPOWN"], ProgramFootprint.ComServerKeys(registry, [main]));
        Assert.Empty(ProgramFootprint.ComServerKeys(registry, []));
    }

    [Fact]
    public void Settings_folder_created_after_the_build_is_noticed()
    {
        var root = Directory.CreateTempSubdirectory("cpl-settings-").FullName;
        try
        {
            string Folder(string name, bool filled)
            {
                var path = Directory.CreateDirectory(Path.Combine(root, "AppData", name)).FullName;
                if (filled) { File.WriteAllText(Path.Combine(path, "store.json"), "{}"); }
                return path;
            }

            var settings = Folder("rsilauncher", true);
            var packed = Folder("rsilauncher-updater", true);
            var empty = Folder("empty", false);
            var program = Directory.CreateDirectory(Path.Combine(root, "Program Files", "RSI")).FullName;
            File.WriteAllText(Path.Combine(program, "a.exe"), "");

            Assert.Equal([settings], AutoPortableBuilder.SettingsFoldersToAdd(
                [settings, packed, empty, program, Path.Combine(root, "AppData", "none")], [packed], [Path.Combine(root, "AppData")]));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Stop_bat_does_not_wait_for_a_hung_service_forever()
    {
        var root = Directory.CreateTempSubdirectory("cpl-stop-wait-").FullName;
        try
        {
            var profile = new AppProfile { Name = "Zorblax", PortableRoot = root, Batches = [new BatchRule { Name = "Zorblax", Path = @"{portableRoot}\Run.bat", TargetExe = Path.Combine(root, "z.exe") }] };
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var line = File.ReadAllLines(Path.Combine(root, "Stop.bat")).Single(l => l.Contains("Stop-Service", StringComparison.Ordinal));

            Assert.Contains("-NoWait", line);
            Assert.Contains("AddSeconds(15)", line);
            Assert.DoesNotContain("%", line);
            Assert.Equal(2, line.Count(c => c == '"'));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static bool IsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

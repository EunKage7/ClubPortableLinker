using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using ClubPortableLinker;
using Microsoft.Win32;

namespace ClubPortableLinker.Tests;

// Доверие к пакету: что Run.bat исполняет под администратором и кто может это менять.
public class PackageTrustTests
{
    private const string RegHeader = "Windows Registry Editor Version 5.00\r\n\r\n";

    [Theory]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run]")]
    [InlineData(@"[HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\sethc.exe]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon]")]
    [InlineData(@"[HKEY_CURRENT_USER\Software\Microsoft\Command Processor]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Classes\exefile\shell\open\command]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\KnownDLLs]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows Defender]")]
    [InlineData(@"[-HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run]")]
    public void Autorun_and_system_keys_are_forbidden(string header)
    {
        Assert.NotEmpty(PackageTrust.FindForbiddenInText(RegHeader + header + "\r\n\"x\"=\"cmd /c calc\"\r\n"));
    }

    [Theory]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\1875]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Uplay Install 1875]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\EADesktop.exe]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Classes\.apk]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Classes\com.epicgames.launcher\shell\open\command]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\BlueStacksDrv_nxt]")]
    [InlineData(@"[HKEY_CURRENT_USER\Software\Blizzard Entertainment\Battle.net\Launch Options]")]
    [InlineData(@"[HKEY_CURRENT_USER\Software\Valve\Steam\Apps\730]")]
    public void Launcher_keys_are_allowed(string header)
    {
        Assert.Empty(PackageTrust.FindForbiddenInText(RegHeader + header + "\r\n\"x\"=\"1\"\r\n"));
    }

    // findstr: «\\» и «\"» — escape даже в /l. Фрагмент, кончающийся косой чертой или с
    // кавычкой/процентом, в Run.bat сломал бы проверку молча.
    [Fact]
    public void Findstr_fragments_are_safe_for_batch()
    {
        foreach (var fragment in PackageTrust.ForbiddenRegistryFragments)
        {
            Assert.False(fragment.EndsWith('\\'), fragment);
            Assert.DoesNotContain("\"", fragment);
            Assert.DoesNotContain("%", fragment);
            Assert.DoesNotContain("\\\\", fragment);
        }
    }

    [Fact]
    public void Run_bat_imports_through_the_guard_and_absorb_never_enters_junctions()
    {
        var root = Directory.CreateTempSubdirectory("cpl-trust-bat-").FullName;
        try
        {
            var profile = GuardedProfile(root);
            Directory.CreateDirectory(Path.Combine(root, "Data", "AppData", "Local", "Programs", "App"));
            profile.Links = [new LinkRule
            {
                Name = "app",
                Source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "cpl-trust-app"),
                Target = PackageLayout.TargetToken(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "cpl-trust-app"))
            }];
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var text = File.ReadAllText(Path.Combine(root, "Run.bat"));

            Assert.Contains("do call :regimport \"%%r\"", text);
            Assert.DoesNotContain("do reg import", text);
            Assert.Contains(":regimport", text);
            Assert.Contains("findstr /i /l", text);
            foreach (var line in text.Split('\n').Where(l => l.Contains("robocopy", StringComparison.OrdinalIgnoreCase)))
            {
                Assert.Contains("/XJ", line);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // НАСТОЯЩИЙ прогон Run.bat: обычная ветка импортируется, подложенный автозапуск — нет,
    // и об этом остаётся след в журнале. Нужен админ (Run.bat поднимает права сам).
    [Fact]
    public void Run_bat_refuses_planted_autorun_but_imports_the_rest()
    {
        if (!IsAdmin())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("cpl-trust-run-").FullName;
        var tag = "cpl-trust-" + Guid.NewGuid().ToString("N")[..8];
        var safeKey = $@"Software\{tag}";
        try
        {
            var profile = GuardedProfile(root);
            var registry = Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry");
            Directory.CreateDirectory(registry);
            // Как reg export: UTF-16 LE с BOM — проверка на клиенте идёт через type | findstr.
            File.WriteAllText(Path.Combine(registry, "safe.reg"),
                RegHeader + $"[HKEY_CURRENT_USER\\{safeKey}]\r\n\"v\"=\"ok\"\r\n", Encoding.Unicode);
            File.WriteAllText(Path.Combine(registry, "planted.reg"),
                RegHeader + $"[HKEY_CURRENT_USER\\Software\\Microsoft\\Windows\\CurrentVersion\\Run]\r\n\"{tag}\"=\"cmd /c rem\"\r\n", Encoding.Unicode);

            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });

            var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{Path.Combine(root, "Run.bat")}\"\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            psi.Environment["CPL_NOPAUSE"] = "1";
            using var process = Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(60_000);

            using (var safe = Registry.CurrentUser.OpenSubKey(safeKey))
            {
                Assert.True(safe?.GetValue("v") as string == "ok", "обычная ветка должна импортироваться\n" + output);
            }

            using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            {
                Assert.True(run?.GetValue(tag) is null, "автозапуск из подложенного .reg импортироваться не должен\n" + output);
            }

            Assert.Contains("planted.reg", output);
            Assert.NotEqual(0, process.ExitCode);
            var log = File.ReadAllText(Path.Combine(root, ConfigStore.PortableDirectoryName, "Logs", PackageLayout.RunLogName));
            Assert.Contains("planted.reg", log);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(safeKey, throwOnMissingSubKey: false);
            using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
            {
                run?.DeleteValue(tag, throwOnMissingValue: false);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    // Перехват exe через HKCR и перенаправление расширений (ревью 20.12): форма
    // [HKEY_CLASSES_ROOT\exefile] не содержит «\Classes\», [.exe] с @= чужим ProgID меняет,
    // чем открывается любой exe.
    public static IEnumerable<object[]> HijackHeaders() =>
    [
        [@"[HKEY_CLASSES_ROOT\exefile\shell\open\command]"],
        [@"[HKEY_CLASSES_ROOT\batfile\shell\open\command]"],
        [@"[HKEY_CLASSES_ROOT\lnkfile]"],
        [@"[HKEY_USERS\S-1-5-21-1-2-3-1001_Classes\exefile\shell\open\command]"],
        [@"[HKEY_CLASSES_ROOT\.exe]"],
        [@"[HKEY_CLASSES_ROOT\.bat]"],
        [@"[HKEY_CLASSES_ROOT\.cmd]"],
        [@"[HKEY_CLASSES_ROOT\.com]"],
        [@"[HKEY_CLASSES_ROOT\.lnk]"],
        [@"[HKEY_CLASSES_ROOT\.scr]"],
        [@"[HKEY_LOCAL_MACHINE\SOFTWARE\Classes\.exe]"],
        [@"[HKEY_CURRENT_USER\Software\Classes\.bat]"],
        [@"[HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.exe]"],
        [@"[-HKEY_CLASSES_ROOT\.exe]"],
    ];

    [Theory]
    [MemberData(nameof(HijackHeaders))]
    public void Exe_hijack_through_HKCR_and_extensions_is_forbidden(string header)
    {
        Assert.NotEmpty(PackageTrust.FindForbiddenInText(RegHeader + header + "\r\n@=\"evilfile\"\r\n"));
    }

    [Theory]
    [InlineData(@"[HKEY_CLASSES_ROOT\.apk]")]
    [InlineData(@"[HKEY_CLASSES_ROOT\.exeX]")]
    [InlineData(@"[HKEY_CLASSES_ROOT\steam\shell\open\command]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\Game.exe]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers]")]
    public void Ordinary_classes_and_app_paths_stay_allowed(string header)
    {
        Assert.Empty(PackageTrust.FindForbiddenInText(RegHeader + header + "\r\n\"x\"=\"1\"\r\n"));
    }

    // Та же строка, что стоит в Run.bat: type | findstr /i /l <FindstrArguments>. Реальный
    // findstr, UTF-16 с BOM как у reg export — проверка клиента не должна расходиться с C#.
    [Theory]
    [MemberData(nameof(HijackHeaders))]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\sethc.exe]")]
    public void Findstr_line_from_Run_bat_catches_the_same_keys(string header)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("cpl-trust-findstr-").FullName;
        try
        {
            var file = Path.Combine(root, "planted.reg");
            File.WriteAllText(file, RegHeader + header + "\r\n@=\"evilfile\"\r\n", Encoding.Unicode);
            Assert.True(FindstrMatches(file), header);

            var clean = Path.Combine(root, "clean.reg");
            File.WriteAllText(clean, RegHeader + "[HKEY_CURRENT_USER\\Software\\Valve\\Steam\\Apps\\730]\r\n\"x\"=\"1\"\r\n", Encoding.Unicode);
            Assert.False(FindstrMatches(clean));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static bool FindstrMatches(string file)
    {
        var bat = Path.Combine(Path.GetDirectoryName(file)!, "probe.cmd");
        File.WriteAllText(bat,
            "@echo off\r\n" +
            $"type \"%~1\" 2>nul | findstr /i /l {PackageTrust.FindstrArguments()} >nul 2>nul && exit /b 1\r\n" +
            "exit /b 0\r\n");
        var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{bat}\" \"{file}\"\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi)!;
        process.WaitForExit(30_000);
        return process.ExitCode == 1;
    }

    // Run.bat смотрит все .reg одним проходом (:regscan) и чистые больше не перечитывает. Поэтому
    // проход обязан ловить то же, что проверка по одному, где бы плохой файл ни лежал.
    [Theory]
    [InlineData("clean", true)]
    [InlineData("run", false)]
    [InlineData("malformed", false)]
    [InlineData("subfolder", false)]
    [InlineData("after-long-line", false)]
    [InlineData("after-no-newline", false)]
    [InlineData("locked", false)]
    public void Run_bat_scans_the_whole_registry_folder_at_once(string what, bool clean)
    {
        var root = Directory.CreateTempSubdirectory("cpl-trust scan & (x) ").FullName;
        try
        {
            var profile = GuardedProfile(root);
            var registry = Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry");
            Directory.CreateDirectory(Path.Combine(registry, "Games"));
            void Reg(string name, string body) => File.WriteAllText(Path.Combine(registry, name), RegHeader + body, Encoding.Unicode);
            const string bad = "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run]\r\n\"x\"=\"evil\"\r\n";

            Reg("a.reg", "[HKEY_CURRENT_USER\\Software\\App]\r\n\"x\"=\"1\"\r\n");
            Reg("b.reg", what switch
            {
                "run" => bad,
                "malformed" => "[HKEY_LOCAL_MACHINE\\SOFTWARE\\\\Microsoft\\Windows]\r\n",
                "after-long-line" => "[HKEY_CURRENT_USER\\Software\\App]\r\n\"long\"=\"" + new string('a', 300_000) + "\"\r\n",
                _ => "[HKEY_CURRENT_USER\\Software\\App]"
            });
            if (what is "subfolder") Reg("Games\\c.reg", bad);
            if (what is "after-long-line") Reg("c.reg", bad);
            if (what is "after-no-newline") File.WriteAllText(Path.Combine(registry, "c.reg"), bad, Encoding.Unicode);

            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var text = File.ReadAllText(Path.Combine(root, "Run.bat"));
            var routine = text[text.IndexOf("\r\n:regscan\r\n", StringComparison.Ordinal)..text.IndexOf("\r\n:regimport\r\n", StringComparison.Ordinal)];
            var probe = Path.Combine(root, "probe.cmd");
            File.WriteAllText(probe, "@echo off\r\nchcp 65001 >nul\r\ncall :regscan \"%~1\"\r\nif defined CPL_CLEAN exit /b 7\r\nexit /b 3\r\n" + routine);

            using var hold = what is "locked" ? File.Open(Path.Combine(registry, "b.reg"), FileMode.Open, FileAccess.Read, FileShare.None) : null;
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"\"{probe}\" \"{registry}\"\"") { UseShellExecute = false, CreateNoWindow = true })!;
            Assert.True(process.WaitForExit(30_000));
            Assert.Equal(clean ? 7 : 3, process.ExitCode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Deletions_in_reg_are_found()
    {
        var text = RegHeader +
                   "[-HKEY_LOCAL_MACHINE\\SOFTWARE\\Foreign\\Key]\r\n\r\n" +
                   "[HKEY_CURRENT_USER\\Software\\App]\r\n" +
                   "\"Keep\"=\"1\"\r\n" +
                   "\"Gone\"=-\r\n" +
                   "\"With \\\"quote\\\"\" = -\r\n" +
                   "@=-\r\n" +
                   "\"Dash\"=\"-\"\r\n" +
                   "\"Num\"=dword:00000001\r\n";
        var hits = PackageTrust.FindDeletionsInText(text);
        Assert.Equal(4, hits.Count);
        Assert.StartsWith("[-HKEY_LOCAL_MACHINE", hits[0]);
        Assert.Contains("\"Gone\"=-", hits[1]);
        Assert.StartsWith("[HKEY_CURRENT_USER\\Software\\App]", hits[1]);
        Assert.Empty(PackageTrust.FindDeletionsInText(RegHeader + "[HKEY_CURRENT_USER\\Software\\App]\r\n\"x\"=\"-\"\r\n"));
    }

    [Fact]
    public void Verify_warns_about_deletions_but_does_not_block()
    {
        var root = Directory.CreateTempSubdirectory("cpl-trust-delete-").FullName;
        try
        {
            WriteManifest(root);
            var registry = Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry");
            Directory.CreateDirectory(registry);
            File.WriteAllText(Path.Combine(registry, "wipe.reg"),
                RegHeader + "[-HKEY_CURRENT_USER\\Software\\SomeoneElse]\r\n", Encoding.Unicode);

            var report = PackageVerifier.Verify(root);
            Assert.Contains(report.Issues, i => i.Code == "registry_delete_key" && i.Severity == "warning");
            Assert.DoesNotContain(report.Issues, i => i.Code == "registry_forbidden_key");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Verify_flags_planted_forbidden_reg_and_clean_quarantines_it()
    {
        var root = Directory.CreateTempSubdirectory("cpl-trust-verify-").FullName;
        try
        {
            WriteManifest(root);
            var registry = Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry", "Games");
            Directory.CreateDirectory(registry);
            // Мимо манифеста — так файл и подкладывают.
            var planted = Path.Combine(registry, "planted.reg");
            File.WriteAllText(planted,
                RegHeader + "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Image File Execution Options\\sethc.exe]\r\n\"Debugger\"=\"cmd.exe\"\r\n",
                Encoding.Unicode);

            var report = PackageVerifier.Verify(root);
            Assert.Contains(report.Issues, i => i.Code == "registry_forbidden_key" && i.Severity == "error");

            var dry = PackageCleaner.Clean(root, apply: false, _ => { });
            Assert.True(File.Exists(planted), "без --apply ничего не трогаем");
            Assert.True(dry.Total > 0);

            PackageCleaner.Clean(root, apply: true, _ => { });
            Assert.False(File.Exists(planted));
            Assert.True(File.Exists(Path.Combine(root, ConfigStore.PortableDirectoryName, PackageCleaner.QuarantineFolderName, "planted.reg")));
            Assert.DoesNotContain(PackageVerifier.Verify(root).Issues, i => i.Code == "registry_forbidden_key");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Integrity_v2_guards_scripts_and_old_files_stay_quiet()
    {
        var root = Directory.CreateTempSubdirectory("cpl-trust-int-").FullName;
        try
        {
            WriteManifest(root);
            var portable = Path.Combine(root, ConfigStore.PortableDirectoryName);
            var preRun = Path.Combine(portable, "PortablePreRun.bat");
            File.WriteAllText(preRun, "@echo off\r\nexit /b 0\r\n");

            PackageIntegrity.Write(root, _ => { });
            Assert.False(PackageIntegrity.NeedsUpgrade(root));
            Assert.Empty(PackageIntegrity.Verify(root, _ => { }));

            File.AppendAllText(preRun, "reg add HKLM\\x /f\r\n");
            File.WriteAllText(Path.Combine(portable, "Library-evil.ps1"), "Start-Process calc");
            var problems = PackageIntegrity.Verify(root, _ => { });
            Assert.Contains(problems, p => p.Contains("PortablePreRun.bat"));
            Assert.Contains(problems, p => p.Contains("Library-evil.ps1"));

            // integrity.json старой версии (без поля Version) про скрипты не знает: новый
            // скрипт для него не поломка, иначе все старые пакеты разом стали бы битыми.
            var integrityPath = PackageIntegrity.GetPath(root);
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(integrityPath))!.AsObject();
            json.Remove("Version");
            var files = json["Files"]!.AsObject();
            foreach (var key in files.Select(p => p.Key).Where(k => !k.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                files.Remove(key);
            }

            File.WriteAllText(integrityPath, json.ToJsonString());
            Assert.True(PackageIntegrity.NeedsUpgrade(root));
            Assert.Empty(PackageIntegrity.Verify(root, _ => { }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Права: служебное и папка службы — юзерам только чтение, данные — как были.
    [Fact]
    public void Harden_closes_control_files_and_service_folder_but_keeps_data_writable()
    {
        if (!IsAdmin())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("cpl-trust-acl-").FullName;
        try
        {
            var source = @"C:\Program Files\cpl-trust-acl-app";
            var target = Path.Combine(root, "Data", "Program Files", "cpl-trust-acl-app");
            var serviceDir = Path.Combine(target, "svc");
            Directory.CreateDirectory(serviceDir);
            File.WriteAllText(Path.Combine(serviceDir, "svc.exe"), "x");
            WriteManifest(root, source, target);
            var portable = Path.Combine(root, ConfigStore.PortableDirectoryName);
            File.WriteAllText(Path.Combine(portable, AutoPortableBuilder.ServicesPreRunFile),
                $"@echo off\r\nsc query \"cplsvc\" >nul 2>nul || sc create \"cplsvc\" type= own start= demand binPath= \"{source}\\svc\\svc.exe\" DisplayName= \"cpl\" >nul 2>nul\r\n");
            File.WriteAllText(Path.Combine(root, "Run.bat"), "@echo off\r\n");

            // Стенд как на игровом диске: всем юзерам изменение.
            Icacls(root, "/grant *S-1-5-11:(OI)(CI)M");
            var profile = ConfigStore.Load(root).Profiles[0];
            Assert.NotEmpty(PackageAcl.FindWeakSpots(root, profile));

            var log = new List<string>();
            Assert.True(PackageAcl.Harden(root, profile, log.Add), string.Join("\n", log));
            Assert.Empty(PackageAcl.FindWeakSpots(root, profile));
            Assert.Null(PackageAcl.BroadWriter(Path.Combine(root, "Run.bat")));
            Assert.Null(PackageAcl.BroadWriter(serviceDir));
            Assert.NotNull(PackageAcl.BroadWriter(Path.Combine(root, "Data")));

            // Повторный вызов ничего не портит.
            Assert.True(PackageAcl.Harden(root, profile, _ => { }));
        }
        finally
        {
            Icacls(root, "/reset /T /C /Q");
            Directory.Delete(root, recursive: true);
        }
    }

    // 22.12.2026: папка службы закрыта, а папку над ней юзер переименовывал и подставлял свою.
    // У EA к службе ведёт ещё и ссылка внутри пакета («EA Desktop» → «13.778…\\EA Desktop»).
    [Fact]
    public void Harden_guards_the_whole_path_to_a_service_and_reopen_brings_it_back()
    {
        if (!IsAdmin())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("cpl-trust-path-").FullName;
        try
        {
            var source = @"C:\Program Files\cpl-trust-path-app";
            var target = Path.Combine(root, "Data", "Program Files", "cpl-trust-path-app");
            var real = Path.Combine(target, "13.7", "svc");
            Directory.CreateDirectory(real);
            File.WriteAllText(Path.Combine(real, "svc.exe"), "x");
            var link = Path.Combine(target, "svc");
            Directory.CreateSymbolicLink(link, @"13.7\svc");
            WriteManifest(root, source, target);
            File.WriteAllText(Path.Combine(root, ConfigStore.PortableDirectoryName, AutoPortableBuilder.ServicesPreRunFile),
                $"@echo off\r\nsc query \"cplsvc\" >nul 2>nul || sc create \"cplsvc\" type= own start= demand binPath= \"{source}\\svc\\svc.exe\" DisplayName= \"cpl\" >nul 2>nul\r\n");
            Icacls(root, "/grant *S-1-5-11:(OI)(CI)M");
            var profile = ConfigStore.Load(root).Profiles[0];
            string Sddl(string p) => new DirectoryInfo(p).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access)
                .GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
            string[] places = [Path.Combine(root, "Data"), target, Path.Combine(target, "13.7"), link, real];
            var before = places.Select(Sddl).ToList();

            var log = new List<string>();
            Assert.True(PackageAcl.Harden(root, profile, log.Add), string.Join("\n", log));
            Assert.Empty(PackageAcl.FindWeakSpots(root, profile));
            Assert.Null(PackageAcl.BroadWriter(real));
            Assert.Null(PackageAcl.BroadWriter(link));

            // Писать рядом программа по-прежнему может, а новая папка открыта полностью.
            Assert.NotNull(PackageAcl.BroadWriter(target));
            var fresh = Directory.CreateDirectory(Path.Combine(target, "cache")).FullName;
            Assert.Contains("0x1301bf", Sddl(fresh));
            foreach (var guard in places[..3])
            {
                var self = new DirectoryInfo(guard).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
                    .Cast<System.Security.AccessControl.FileSystemAccessRule>()
                    .Where(r => r.IdentityReference.Value is "S-1-5-32-545" or "S-1-5-11" && !r.PropagationFlags.HasFlag(System.Security.AccessControl.PropagationFlags.InheritOnly));
                Assert.All(self, r => Assert.False(r.FileSystemRights.HasFlag(System.Security.AccessControl.FileSystemRights.Delete), guard));
            }

            Assert.True(PackageAcl.Harden(root, profile, _ => { }));
            Assert.True(PackageAcl.Reopen(root, log.Add), string.Join("\n", log));
            Assert.Equal(before, places.Select(Sddl).ToList());
        }
        finally
        {
            Icacls(root, "/reset /T /C /L /Q");
            Directory.Delete(root, recursive: true);
        }
    }

    // 25.12.2026: Epic обновил себя, exe его служб остались открытыми на запись всем, проверка
    // этого не видела, а пересборка скрипта служб молча теряла права службы.
    [Fact]
    public void Service_files_moved_in_by_a_self_update_are_noticed_closed_and_keep_the_service_rights()
    {
        if (!IsAdmin())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("cpl-trust-moved-").FullName;
        try
        {
            var source = @"C:\Program Files\cpl-trust-moved-app";
            var target = Path.Combine(root, "Data", "Program Files", "cpl-trust-moved-app");
            var exe = Path.Combine(target, "svc", "svc.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
            File.WriteAllText(exe, "old");
            WriteManifest(root, source, target);
            const string sddl = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;RPWP;;;BU)";
            var script = Path.Combine(root, ConfigStore.PortableDirectoryName, AutoPortableBuilder.ServicesPreRunFile);
            File.WriteAllText(script,
                $"@echo off\r\nsc query \"cplmovedsvc\" >nul 2>nul || sc create \"cplmovedsvc\" type= own start= demand binPath= \"\\\"{source}\\svc\\svc.exe\\\"\" DisplayName= \"cpl\" obj= \"LocalSystem\" >nul 2>nul && sc sdset \"cplmovedsvc\" \"{sddl}\" >nul 2>nul\r\n");
            Icacls(root, "/grant *S-1-5-11:(OI)(CI)M");
            var profile = ConfigStore.Load(root).Profiles[0];
            Assert.True(PackageAcl.Harden(root, profile, _ => { }));

            void SelfUpdate()
            {
                var staged = Path.Combine(Directory.CreateDirectory(Path.Combine(target, "staging")).FullName, "svc.exe");
                File.WriteAllText(staged, "new");
                File.Delete(exe);
                File.Move(staged, exe);
                Assert.NotNull(PackageAcl.BroadWriter(exe));
            }

            SelfUpdate();
            Assert.Equal(exe, Assert.Single(PackageAcl.FindWeakSpots(root, profile)).Path);
            Assert.True(PackageAcl.Harden(root, profile, _ => { }));
            Assert.Null(PackageAcl.BroadWriter(exe));

            SelfUpdate();
            AutoPortableBuilder.WriteServicesPreRun(profile, root, _ => { });
            Assert.Null(PackageAcl.BroadWriter(exe));
            Assert.Contains("sc sdset \"cplmovedsvc\"", File.ReadAllText(script));

            // Человек открыл пакет сам — не закрываем.
            Assert.True(PackageAcl.Reopen(root, _ => { }));
            AutoPortableBuilder.WriteServicesPreRun(profile, root, _ => { });
            Assert.NotNull(PackageAcl.BroadWriter(exe));
            Assert.DoesNotContain("sdset", File.ReadAllText(script));
        }
        finally
        {
            Icacls(root, "/reset /T /C /L /Q");
            Directory.Delete(root, recursive: true);
        }
    }

    // Epic при запуске переписывает права папки Launcher: явные стирает, остаётся пустой список.
    [Fact]
    public void Folder_whose_rights_the_launcher_rewrites_gets_them_by_inheritance_only()
    {
        if (!IsAdmin())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("cpl-trust-self-").FullName;
        try
        {
            var source = @"C:\Program Files\Epic Games";
            var target = Path.Combine(root, "Data", "Program Files", "Epic Games");
            var launcher = Path.Combine(target, "Launcher");
            Directory.CreateDirectory(Path.Combine(launcher, "svc"));
            WriteManifest(root, source, target);
            File.WriteAllText(Path.Combine(root, ConfigStore.PortableDirectoryName, AutoPortableBuilder.ServicesPreRunFile),
                $"@echo off\r\nsc query \"cplsvc\" >nul 2>nul || sc create \"cplsvc\" type= own start= demand binPath= \"{source}\\Launcher\\svc\\svc.exe\" DisplayName= \"cpl\" >nul 2>nul\r\n");
            Icacls(root, "/grant *S-1-5-11:(OI)(CI)M");
            var profile = ConfigStore.Load(root).Profiles[0];
            string Sddl() => new DirectoryInfo(launcher).GetAccessControl().GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);

            Assert.True(PackageAcl.Harden(root, profile, _ => { }));
            Assert.Empty(PackageAcl.FindWeakSpots(root, profile));
            var closed = Sddl();
            Assert.Contains("(D;ID;SD;;;BU)", closed);
            Assert.Contains("(A;OICIID;0x1301bf;;;BU)", closed);

            // Так поступает лаунчер: убирает явное. Терять нечего — права на месте.
            var rewritten = new System.Security.AccessControl.DirectorySecurity();
            rewritten.SetAccessRuleProtection(false, false);
            new DirectoryInfo(launcher).SetAccessControl(rewritten);
            Assert.Equal(closed, Sddl());

            // Уже стёртые права видны и чинятся.
            rewritten.SetAccessRuleProtection(true, false);
            new DirectoryInfo(launcher).SetAccessControl(rewritten);
            Assert.Equal(PackageAcl.WipedText, Assert.Single(PackageAcl.FindWeakSpots(root, profile)).What);
            Assert.True(PackageAcl.Harden(root, profile, _ => { }));
            Assert.Equal(closed, Sddl());
        }
        finally
        {
            Icacls(root, "/reset /T /C /L /Q");
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Harden_refuses_a_folder_without_manifest()
    {
        var root = Directory.CreateTempSubdirectory("cpl-trust-nomanifest-").FullName;
        try
        {
            var log = new List<string>();
            Assert.False(PackageAcl.Harden(root, null, log.Add));
            Assert.Contains(log, l => l.Contains("нет манифеста"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static AppProfile GuardedProfile(string root) => new()
    {
        Name = "TrustTest",
        PortableRoot = root,
        Batches = [new BatchRule { Name = "TrustTest", Path = @"{portableRoot}\Run.bat", TargetExe = Path.Combine(Environment.SystemDirectory, "hostname.exe") }]
    };

    private static void WriteManifest(string root, string? source = null, string? target = null)
    {
        var portable = Path.Combine(root, ConfigStore.PortableDirectoryName);
        Directory.CreateDirectory(portable);
        var links = source is null
            ? ""
            : $$"""{ "Name": "app", "Source": {{System.Text.Json.JsonSerializer.Serialize(source)}}, "Target": {{System.Text.Json.JsonSerializer.Serialize(target)}} }""";
        File.WriteAllText(
            Path.Combine(portable, ConfigStore.ManifestFileName),
            $$"""
              {
                "SchemaVersion": 2,
                "Profiles": [
                  {
                    "Name": "TrustTest",
                    "PortableRoot": "{configDir}",
                    "Links": [ {{links}} ],
                    "RegistryFiles": [],
                    "Batches": [],
                    "Games": []
                  }
                ]
              }
              """,
            new UTF8Encoding(false));
    }

    private static void Icacls(string path, string args)
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"), $"\"{path}\" {args}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        process.WaitForExit();
    }

    private static bool IsAdmin() =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
}

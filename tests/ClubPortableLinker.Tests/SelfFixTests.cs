using System.Text.Json;
using Xunit;

namespace ClubPortableLinker.Tests;

// Самопочинка и запоминание: что линкер добавляет в пакет сам, а что не трогает.
public sealed class SelfFixTests : IDisposable
{
    private static readonly string Roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string Main = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Zorblax");
    private readonly string _temp = Directory.CreateTempSubdirectory("cpl-selffix-").FullName;
    private string? _cleanup;

    public void Dispose()
    {
        try { Directory.Delete(_temp, true); } catch { /* временная папка */ }
        if (_cleanup is null) return;
        try { Directory.Delete(Path.Combine(_cleanup, "Settings")); } catch { /* ссылки уже нет */ }
        try { Directory.Delete(_cleanup, true); } catch { /* временная папка */ }
    }

    private static AutoPortableBuilder.MissingFolders Find(string[] written, string[]? covered = null, bool? existed = null, string[]? links = null) =>
        AutoPortableBuilder.FindMissingFolders("Zorblax", Main, written, covered ?? [Main], _ => existed, p => links?.Contains(p) == true, [Roaming, Local]);

    // ---------- программа открыта ----------

    // 25.12.2026: у открытого Epic унесли половину настроек. Его exe лежал в другой папке, поэтому
    // проверка «кто запущен отсюда» его не видела.
    [Fact]
    public void A_folder_with_an_open_file_is_not_moved_even_partly()
    {
        // Не AppData: из упакованного приложения линкер туда не пишет.
        var work = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Path.GetFileName(_temp));
        _cleanup = work;
        var source = Path.Combine(work, "Settings");
        var package = Path.Combine(work, "Package");
        Directory.CreateDirectory(Path.Combine(source, "db"));
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(source, "a.json"), "a");
        var held = Path.Combine(source, "db", "z.lock");
        File.WriteAllText(held, "z");
        var profile = new AppProfile { Name = "Zorblax", PortableRoot = package, ConfigDirectory = package };
        profile.Links.Add(new LinkRule { Name = "Settings", Source = source, Target = @"{portableRoot}\Data\Settings", ExistingSourceAction = ExistingSourceAction.MoveToTargetOrBackup });
        var log = new List<string>();
        bool Apply() => PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Links), log.Add).Success;

        using (new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            Assert.Equal(held, LockingProcesses.FirstBusyFile(source));
            Assert.False(Apply());
        }

        Assert.Contains(log, l => l.Contains("ДО переноса"));
        Assert.True(File.Exists(Path.Combine(source, "a.json")));
        Assert.False(Directory.Exists(Path.Combine(package, "Data", "Settings")));

        Assert.Null(LockingProcesses.FirstBusyFile(source));
        Assert.True(Apply());
        Assert.Equal("a", File.ReadAllText(Path.Combine(package, "Data", "Settings", "a.json")));
        Assert.Equal("z", File.ReadAllText(held));   // через ссылку
    }

    [Fact]
    public void Only_a_folder_the_new_version_emptied_may_be_empty()
    {
        var old = Path.Combine(Local, "EpicGamesLauncher");
        var fresh = Path.Combine(Local, "Epic Games", "Launcher", "EpicGamesLauncher.exe");
        Assert.Equal(File.Exists(fresh), AutoPortableBuilder.IsReplacedFolder(old));
        Assert.False(AutoPortableBuilder.IsReplacedFolder(Path.Combine(Local, "com.epicgames.eglv2")));
    }

    // ---------- чьи файлы ----------

    [Fact]
    public void Trace_takes_only_what_the_program_itself_created()
    {
        TraceEvent[] events =
        [
            new(10, Main + @"\zorblax.exe", null),
            new(11, Main + @"\helper.exe", null),
            new(20, @"C:\Windows\explorer.exe", null),
            new(10, null, Roaming + @"\BarSoft\settings.json"),
            new(10, null, Roaming + @"\BarSoft\Profiles\a\b\c.dat"),
            new(20, null, Roaming + @"\Neighbour\x.json"),
            new(10, null, Roaming + @"\loose.txt"),
            new(10, null, @"D:\Games\save.dat"),
            // Номер 10 достался чужому процессу — дальше это уже не наша программа.
            new(10, @"C:\Other\other.exe", null),
            new(10, null, Roaming + @"\Stranger\x.json"),
            new(30, @"C:\Program Files (x86)\Microsoft\EdgeWebView\msedgewebview2.exe", null, ParentPid: 11),
            new(31, @"C:\Program Files (x86)\Microsoft\EdgeWebView\msedgewebview2.exe", null, ParentPid: 20),
            new(31, null, Local + @"\Messenger\EBWebView\Cookies"),
            new(30, null, Local + @"\BarSoft\EBWebView\Default\Cookies"),
        ];

        var folders = ProgramTrace.FoldersWrittenBy(events, [Main], [Roaming, Local]);

        Assert.Equal(new[] { Local + @"\BarSoft\EBWebView", Roaming + @"\BarSoft", Roaming + @"\BarSoft\Profiles" }.Order(StringComparer.OrdinalIgnoreCase), folders);
    }

    [Fact]
    public void Device_path_becomes_a_drive_path()
    {
        var volumes = new Dictionary<string, string> { [@"\Device\HarddiskVolume3"] = "C:" };

        Assert.Equal(@"C:\Users\a.txt", ProgramTrace.DosPath(@"\Device\HarddiskVolume3\Users\a.txt", volumes));
        Assert.Equal(@"\Device\HarddiskVolume33\a.txt", ProgramTrace.DosPath(@"\Device\HarddiskVolume33\a.txt", volumes));
    }

    // ---------- какие папки брать ----------

    [Fact]
    public void New_folder_with_a_strange_name_is_taken()
    {
        var found = Find([Roaming + @"\BarSoft", Roaming + @"\BarSoft\Profiles"], existed: false);

        Assert.Equal([Roaming + @"\BarSoft"], found.Take);
        Assert.Empty(found.Ask);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void Old_or_unknown_folder_with_a_strange_name_is_the_operators_choice(bool? existed)
    {
        var found = Find([Roaming + @"\BarSoft"], existed: existed);

        Assert.Empty(found.Take);
        Assert.Equal([Roaming + @"\BarSoft"], found.Ask);
    }

    [Fact]
    public void Own_subfolder_of_a_shared_vendor_is_taken_without_the_neighbours()
    {
        var found = Find([Roaming + @"\BarSoft\Zorblax"], existed: true);

        Assert.Equal([Roaming + @"\BarSoft\Zorblax"], found.Take);
        Assert.Empty(found.Ask);
    }

    [Theory]
    [InlineData("Temp")]
    [InlineData("Microsoft")]
    [InlineData("CrashDumps")]
    [InlineData("Packages")]
    [InlineData("D3DSCache")]
    [InlineData("NVIDIA")]
    [InlineData("Epic Games")]
    [InlineData("Discord")]
    public void System_and_foreign_folders_are_never_taken_or_offered(string name)
    {
        var found = Find([Local + "\\" + name], existed: false);

        Assert.Empty(found.Take);
        Assert.Empty(found.Ask);
    }

    [Fact]
    public void Covered_folders_and_other_packages_links_are_left_alone()
    {
        var found = Find([Roaming + @"\Zorblax\logs", Roaming + @"\BarSoft"], [Main, Roaming + @"\Zorblax"], existed: false, links: [Roaming + @"\BarSoft"]);

        Assert.Empty(found.Take);
        Assert.Empty(found.Ask);
    }

    // Живые случаи с настоящих пакетов (24.12.2026).
    [Theory]
    [InlineData("Call Of Duty Black Ops Cold War", "War Thunder", false)]
    [InlineData("WarThunder", "War Thunder", true)]
    [InlineData("Assassin's Creed Valhalla", "Assassin's Creed Syndicate", false)]
    [InlineData("rsilauncher", "RSI Launcher", true)]
    [InlineData("EpicGames", "Epic", true)]
    [InlineData("Ubisoft Game Launcher", "Ubisoft Connect", true)]
    [InlineData("Telegram Desktop", "EA Desktop", false)]
    [InlineData("EADesktop", "EA Desktop", true)]
    [InlineData("OnceHuman", "Once Human Launcher", true)]
    [InlineData("GOG.com", "GOG Galaxy", true)]
    [InlineData("Battlestate Games", "BattleState (Tarkov)", true)]
    [InlineData("Call of Duty", "Call of Duty Black Ops", false)]
    [InlineData("War", "War Thunder", false)]
    public void One_shared_word_is_not_a_name(string folder, string program, bool own)
    {
        Assert.Equal(own, AutoPortableBuilder.IsNamedAs(folder, program));
    }

    // Живой случай 24.12: «cpl-lesta-test» (папка скриптов) уехала в пакет Lesta по одному слову.
    [Theory]
    [InlineData("cpl-lesta-test", "Lesta Game Center", false)]
    [InlineData("Lesta", "Lesta Game Center", true)]
    [InlineData("Launcher Zorblax", "Zorblax", true)]
    [InlineData("BlueStacks_nxt", "BlueStacks", true)]
    [InlineData("7-Zip", "7-Zip", true)]
    [InlineData("sirus-launcher-v2-updater", "Sirus", true)]
    [InlineData("Backup of Zorblax", "Zorblax", false)]
    [InlineData("com.zorblax.app", "Zorblax", true)]
    [InlineData("com.other.zorblax", "Zorblax", false)]
    public void Folder_name_starts_with_the_programs_word(string folder, string program, bool own)
    {
        Assert.Equal(own, AutoPortableBuilder.StartsWithOwnWord(folder, AutoPortableBuilder.BuildTokens(program, "")));
    }

    [Theory]
    [InlineData("Mozilla", "Firefox", "Mozilla Firefox", true)]
    [InlineData("Google", "Chrome", "Google Chrome", true)]
    [InlineData("Google", "DriveFS", "Google Chrome", false)]
    [InlineData("War", "Cold War", "War Thunder", false)]
    public void Product_is_taken_from_the_vendors_folder(string vendor, string child, string program, bool own)
    {
        Assert.Equal(own, AutoPortableBuilder.IsProductInside(vendor, child, AutoPortableBuilder.BuildTokens(program, ""), program));
    }

    // ---------- пакет собран под другим пользователем ----------

    private const string Builder = @"C:\\Users\\Сборщик-cpl";

    [Fact]
    public void Builders_folder_becomes_the_players_and_shared_folders_stay()
    {
        var text = "\"a\"=\"\\\"" + Builder + @"\\App\\x.exe\"" --run""" + "\r\n\"b\"=\"" + Builder + "\"\r\n"
                   + @"""c""=""C:\\Users\\Public\\Docs""" + "\r\n" + @"""d""=""C:\\Users\\836D~1\\Temp""" + "\r\n";

        Assert.Equal([@"C:\Users\Сборщик-cpl"], RegistryExportFix.UserFolders(text, ["App"]));
        // Не папки программы и сведения об удалении на запуск не влияют: из-за них не предупреждаем.
        Assert.Empty(RegistryExportFix.UserFolders(text, ["Ap", "Other"]));
        Assert.Empty(RegistryExportFix.UserFolders(@"[HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\X]" + "\r\n" + text, ["App"]));
        var mine = RegistryExportFix.RebaseUserPaths(text, @"D:\Home\Pl$1yer");
        Assert.Equal(text.Replace(Builder, @"D:\\Home\\Pl$1yer"), mine);
    }

    // НАСТОЯЩИЙ прогон Run.bat: пакет собран под «Сборщик-cpl», запускает другой пользователь.
    [Fact]
    public void Run_bat_rewrites_the_builders_folder_for_whoever_runs_it()
    {
        if (!new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("cpl-user-run-").FullName;
        var tag = "cpl-user-" + Guid.NewGuid().ToString("N")[..8];
        var key = @"Software\" + tag;
        var link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), tag);
        try
        {
            var registry = Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry");
            Directory.CreateDirectory(registry);
            Directory.CreateDirectory(Path.Combine(root, "Data", "AppData", "Local", tag));
            var file = Path.Combine(registry, "настройки игры.reg");
            var source = "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\" + key + "]\r\n\"Path\"=\"" + Builder + @"\\AppData\\Local\\" + tag + "\\\\x.exe\"\r\n\"Имя\"=\"как есть\"\r\n";
            File.WriteAllText(file, source, System.Text.Encoding.Unicode);
            var profile = new AppProfile
            {
                Name = "UserTest", PortableRoot = root,
                Links = [new LinkRule { Name = "app", Source = link, Target = @"{portableRoot}\Data\AppData\Local\" + tag }],
                Batches = [new BatchRule { Name = "UserTest", Path = @"{portableRoot}\Run.bat", TargetExe = Path.Combine(Environment.SystemDirectory, "hostname.exe") }]
            };
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var bat = Path.Combine(root, "Run.bat");
            Assert.False(PortableEngine.RunBatKeepsBuilderPaths(profile, bat));

            string Run()
            {
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c \"\"{bat}\"\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                psi.Environment["CPL_NOPAUSE"] = "1";
                using var process = System.Diagnostics.Process.Start(psi)!;
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit(60_000);
                Assert.True(process.ExitCode == 0, output);
                return output;
            }

            var said = Run();
            using (var saved = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key))
            {
                Assert.True(link + @"\x.exe" == saved?.GetValue("Path") as string, said + saved?.GetValue("Path"));
                Assert.Equal("как есть", saved?.GetValue("Имя"));
            }

            Assert.Equal(source, File.ReadAllText(file));
            // Репетиция отката сверяет с тем, что Run.bat подставил, а не с файлом сборщика.
            var drill = RollbackDrill.VerifyKeyMatchesPackage(@"HKEY_CURRENT_USER\" + key, profile, root);
            Assert.True(drill.Ok, drill.Detail);
            // Программа переписала значение сама: до репетиции было то же, что и после.
            var full = @"HKEY_CURRENT_USER\" + key;
            using (var opened = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key, writable: true)!)
            {
                opened.SetValue("Имя", "новое");
            }

            Dictionary<string, Dictionary<string, string>> Before(string value) =>
                new(StringComparer.OrdinalIgnoreCase) { [full] = new(StringComparer.OrdinalIgnoreCase) { ["Имя"] = value } };
            Assert.False(RollbackDrill.VerifyKeyMatchesPackage(full, profile, root).Ok);
            Assert.False(RollbackDrill.VerifyKeyMatchesPackage(full, profile, root, null, Before("\"старое\"")).Ok);
            drill = RollbackDrill.VerifyKeyMatchesPackage(full, profile, root, null, Before("\"новое\""));
            Assert.True(drill.Ok, drill.Detail);
            Assert.Contains("программа сама меняет: Имя", drill.Detail);
            Assert.Empty(Directory.GetDirectories(Path.GetTempPath(), "cpl-reg-*"));

            // Старый Run.bat без подстановки: проверка это видит.
            File.WriteAllLines(bat, File.ReadAllLines(bat).Where(l => l != PortableEngine.UserPathsRoutine));
            Assert.True(PortableEngine.RunBatKeepsBuilderPaths(profile, bat));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
            if (Directory.Exists(link))
            {
                Directory.Delete(link);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Linker_own_backup_folder_is_not_program_data()
    {
        var found = Find([Local + @"\Zorblax.bak.13647"], existed: true);

        Assert.Empty(found.Take);
        Assert.Empty(found.Ask);
    }

    [Fact]
    public void Shared_classes_shelf_is_never_exported_whole()
    {
        const string typeLib = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Classes\TypeLib";
        var registry = new FakeRegistryView()
            .Set(typeLib + @"\{1}\1.0", "", Main + @"\z.dll")
            .Set(typeLib + @"\{2}\1.0", "", @"C:\Other\o.dll");

        Assert.Equal([typeLib + @"\{1}"], AutoPortableBuilder.OwnRegistryKeysWithin("Zorblax", Main, typeLib, [Main], registry));
    }

    [Fact]
    public void System_branch_needs_a_path_into_the_program_not_a_similar_name()
    {
        const string classes = @"HKEY_CURRENT_USER\SOFTWARE\Classes\";
        var registry = new FakeRegistryView()
            .Set(classes + @"ms-notepad\shell\open\command", "", @"C:\Windows\notepad.exe")
            .Set(classes + @"zorblax\shell\open\command", "", "\"" + Main + "\\z.exe\" \"%1\"");

        const string machine = @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\";
        registry.Set(classes + ".zbx", "", "zorblax").Set(classes + ".txt", "", "ms-notepad")
            .Set(machine + @"Zorblax.Loader\CurVer", "", "Zorblax.Loader.1").Set(machine + @"Zorblax.Loader.1\CLSID", "", "{1}")
            .Set(machine + @"WOW6432Node\CLSID\{1}\InprocServer32", "", Main + @"\p.dll");
        Assert.True(AutoPortableBuilder.IsOwnedInSystemBranch(classes + ".zbx", [Main], registry));
        Assert.False(AutoPortableBuilder.IsOwnedInSystemBranch(classes + ".txt", [Main], registry));
        Assert.True(AutoPortableBuilder.IsOwnedInSystemBranch(machine + "Zorblax.Loader", [Main], registry));

        Assert.False(AutoPortableBuilder.IsOwnedInSystemBranch(classes + "ms-notepad", [Main], registry));
        Assert.False(AutoPortableBuilder.IsOwnedInSystemBranch(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Notepad", [Main], registry));
        Assert.True(AutoPortableBuilder.IsOwnedInSystemBranch(classes + "zorblax", [Main], registry));
        Assert.True(AutoPortableBuilder.IsOwnedInSystemBranch(@"HKEY_LOCAL_MACHINE\SOFTWARE\Notepad++", [Main], registry));
    }

    [Fact]
    public void Protocol_is_found_by_its_command_not_by_its_name()
    {
        const string classes = @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\";
        var registry = new FakeRegistryView()
            .Set(classes + "link2zbx", "URL Protocol", "").Set(classes + @"link2zbx\shell\open\command", "", "\"" + Main + "\\z.exe\" \"%1\"")
            .Set(classes + "other", "URL Protocol", "").Set(classes + @"other\shell\open\command", "", @"C:\Other\o.exe %1")
            .Set(classes + @"notproto\shell\open\command", "", Main + @"\z.exe %1");

        Assert.Equal([classes + "link2zbx"], ProgramFootprint.ProtocolKeys(registry, [Main]));
        Assert.Empty(ProgramFootprint.ProtocolKeys(registry, []));

        // Обработчик http — выбор пользователя: с пакетом он не ездит, даже если это наш exe.
        registry.Set(classes + "http", "URL Protocol", "").Set(classes + @"http\shell\open\command", "", Main + @"\z.exe %1");
        Assert.Equal([classes + "link2zbx"], ProgramFootprint.ProtocolKeys(registry, [Main]));
        Assert.False(AutoPortableBuilder.IsOwnRegistryKey("Zorblax", Main, classes + "http", [Main], registry));
    }

    [Fact]
    public void Missing_protocols_know_the_package_path_and_promise_only_what_can_be_added()
    {
        const string classes = @"HKEY_CURRENT_USER\SOFTWARE\Classes\";
        const string root = @"D:\Programs\Zorblax";
        var registry = new FakeRegistryView();
        void Protocol(string name, string exe) => registry.Set(classes + name, "URL Protocol", "").Set(classes + name + @"\shell\open\command", "", exe + " %1");
        Protocol("zbxlink", root + @"\Data\Program Files\Zorblax\z.exe");
        Protocol("vscode", root + @"\Data\Program Files\Zorblax\Microsoft VS Code\Code.exe");
        var profile = new AppProfile { Name = "Zorblax", PortableRoot = root, Links = [new LinkRule { Name = "broken", Source = "", Target = "" }] };

        Assert.Equal([classes + "zbxlink"], AutoPortableBuilder.MissingProtocols(profile, root, registry));
    }

    // Проверка Run.bat (findstr) и проверка линкера обязаны совпадать: каждый запрет ловится, GOG.com — нет.
    [Fact]
    public void Run_bat_filter_matches_exactly_what_the_linker_forbids()
    {
        var dir = Directory.CreateTempSubdirectory("cpl-findstr-").FullName;
        try
        {
            bool Caught(string line)
            {
                var file = Path.Combine(dir, "x.txt");
                File.WriteAllText(file, line + "\r\n");
                var bat = Path.Combine(dir, "t.bat");
                File.WriteAllText(bat, $"@type \"%~dp0x.txt\" | findstr /i /l {PackageTrust.FindstrArguments()} >nul\r\n@exit /b %errorlevel%\r\n");
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c \"{bat}\"") { UseShellExecute = false, CreateNoWindow = true })!;
                process.WaitForExit();
                return process.ExitCode == 0;
            }

            foreach (var fragment in PackageTrust.ForbiddenRegistryFragments)
            {
                Assert.True(Caught(@"[HKEY_LOCAL_MACHINE\SOFTWARE" + (fragment.StartsWith('\\') ? "" : "\\") + fragment), fragment);
            }

            foreach (var key in new[] { @"[HKEY_LOCAL_MACHINE\SOFTWARE\GOG.com]", @"[HKEY_CURRENT_USER\SOFTWARE\Vendor\Tool.exe]" })
            {
                Assert.False(Caught(key), key);
                Assert.Empty(PackageTrust.FindForbiddenInText(key));
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Long_form_service_path_is_the_same_path()
    {
        const string raw = "\"\\\\?\\C:\\Program Files\\Zorblax\\s.exe\"";
        Assert.Equal(Main + @"\s.exe", ProgramFootprint.ExtractPath(raw));
        Assert.Equal(Main + @"\s.exe", RollbackDrill.NormalizeImagePath(raw));
    }

    // ---------- какие ветки брать ----------

    [Theory]
    [InlineData(@"HKEY_CURRENT_USER\Software\Zorblax", true)]
    [InlineData(@"HKEY_CURRENT_USER\Software\BarSoft\Zorblax", true)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Stranger", false)]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft", false)]
    [InlineData(@"HKEY_CURRENT_USER\Software\Valve\Steam", false)]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false)]
    public void Only_own_registry_keys_are_added(string key, bool own)
    {
        Assert.Equal(own, AutoPortableBuilder.IsOwnRegistryKey("Zorblax", Main, key, [Main], new FakeRegistryView()));
    }

    [Fact]
    public void Own_key_is_found_inside_a_vendor_key_without_the_neighbour()
    {
        var registry = new FakeRegistryView()
            .Key(@"HKEY_CURRENT_USER\Software\Grumble\Activation\Zorblax")
            .Set(@"HKEY_CURRENT_USER\Software\Grumble\Product", "InstallPath", Main)
            .Set(@"HKEY_CURRENT_USER\Software\Grumble\Dock", "Icon6", Main + @"\zorblax.exe")
            .Key(@"HKEY_CURRENT_USER\Software\Grumble\OtherApp");

        var keys = AutoPortableBuilder.OwnRegistryKeysWithin("Zorblax", Main, @"HKEY_CURRENT_USER\Software\Grumble", [Main], registry);

        Assert.Equal([@"HKEY_CURRENT_USER\Software\Grumble\Activation\Zorblax", @"HKEY_CURRENT_USER\Software\Grumble\Product"], keys.Order());
    }

    [Fact]
    public void Foreign_folder_is_not_moved_out_and_tampering_is_not_hidden_without_a_human()
    {
        var report = new PackageVerificationReport("", null, null, false, [new("error", "link_foreign_program", ""), new("error", "registry_foreign_key", "")]);
        var context = new SelfFixContext(_temp, Main, null);

        Assert.Empty(PackageSelfFix.FixVerify(context, report, _ => { }));
        Assert.Empty(context.Tried);

        var tampered = new PackageVerificationReport("", null, null, false, [new("error", "integrity_mismatch", ""), new("error", "launcher_missing", "")]);
        Assert.Empty(PackageSelfFix.FixVerify(context, tampered, _ => { }));
        Assert.Empty(context.Tried);
    }

    // ---------- объяснение ----------

    [Theory]
    [InlineData("busy")]
    [InlineData("backup")]
    [InlineData("launch")]
    [InlineData("service")]
    [InlineData("games")]
    [InlineData("registry")]
    [InlineData("link")]
    [InlineData("verify")]
    [InlineData("")]
    public void Every_failure_tells_what_to_press(string code)
    {
        var advice = PackageSelfFix.Explain(new DrillResult(false, [new DrillCheck("x", false, "y") { Code = code }], 0, 0));

        Assert.Contains("«Портировать»", Assert.Single(advice));
    }

    // ---------- запоминание ----------

    private (AppProfile Profile, FootprintReport Report) Zorblax(string? main = null)
    {
        main ??= Main;
        var registry = Path.Combine(_temp, ".portable", "Registry");
        Directory.CreateDirectory(registry);
        File.WriteAllText(Path.Combine(registry, "z.reg"),
            "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\Software\\Zorblax]\r\n\"A\"=\"1\"\r\n\r\n[HKEY_CURRENT_USER\\Software\\Zorblax\\Sub]\r\n");
        var profile = new AppProfile { Name = "Zorblax", PortableRoot = _temp, ConfigDirectory = _temp };
        profile.RegistryFiles.Add(@"{portableRoot}\.portable\Registry\z.reg");
        profile.Links.Add(AutoPortableBuilder.NewLink(main)!);
        profile.Links.Add(AutoPortableBuilder.NewLink(Roaming + @"\BarSoft")!);
        return (profile, new FootprintReport { MainFolder = main, MainExe = main + @"\zorblax.exe", Product = "Zorblax", Vendor = "BarSoft" });
    }

    [Fact]
    public void Unknown_program_becomes_a_valid_recipe_with_what_self_fix_added()
    {
        var (profile, report) = Zorblax();
        var folder = Path.Combine(_temp, "recipes");

        var result = RecipeLearner.Learn(profile, report, [], folder);

        Assert.True(result.Path is not null, result.Message);
        var recipe = JsonSerializer.Deserialize<LauncherRecipe>(File.ReadAllText(result.Path!), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.True(recipe.Learned);
        Assert.Equal("full", recipe.Mode);
        Assert.Contains("чистый ПК", recipe.Verified!.Mode);
        Assert.Equal(["{root}", @"%APPDATA%\BarSoft"], recipe.Folders.Select(f => f.Path));
        Assert.Equal([@"HKEY_CURRENT_USER\Software\Zorblax"], recipe.Registry.Export);
        Assert.Empty(RecipeStore.Validate(recipe, recipe.Id));
        Assert.True(AutoPortableBuilder.RecipeDetects(recipe, profile, [report.MainFolder]));
        Assert.DoesNotContain(Environment.UserName, File.ReadAllText(result.Path!));
    }

    [Fact]
    public void Own_learned_recipe_is_updated_but_a_human_one_is_kept()
    {
        var (profile, report) = Zorblax();
        var folder = Path.Combine(_temp, "recipes");
        var first = RecipeLearner.Learn(profile, report, [], folder);
        var learned = RecipeLearner.Build(profile, report);

        Assert.NotNull(RecipeLearner.Learn(profile, report, [learned], folder).Path);

        // Человек поправил файл, а в памяти линкера ещё старая версия.
        foreach (var edited in new[] { File.ReadAllText(first.Path!).Replace("\"Learned\": true", "\"Learned\": false"), "{ недописано" })
        {
            File.WriteAllText(first.Path!, edited);
            Assert.Null(RecipeLearner.Learn(profile, report, [learned], folder).Path);
            Assert.Equal(edited, File.ReadAllText(first.Path!));
        }
    }

    [Theory]
    [InlineData("Launcher", true)]
    [InlineData("Game Client", true)]
    [InlineData("App 2", true)]
    [InlineData("Zorblax Launcher", false)]
    public void Generic_folder_name_does_not_identify_a_program(string name, bool generic)
    {
        Assert.Equal(generic, RecipeLearner.IsGenericName(name));
    }

    [Fact]
    public void Generic_folder_is_recognised_by_program_name_instead()
    {
        var (profile, report) = Zorblax(Path.Combine(Path.GetDirectoryName(Main)!, "Launcher"));

        var recipe = RecipeLearner.Build(profile, report);

        Assert.False(AutoPortableBuilder.RecipeDetects(recipe, new AppProfile { Name = "Другая" }, [report.MainFolder]));
        Assert.True(AutoPortableBuilder.RecipeDetects(recipe, profile, []));
    }

    [Fact]
    public void Exported_registry_points_to_windows_paths_not_into_the_package()
    {
        var profile = new AppProfile
        {
            Name = "M",
            PortableRoot = @"D:\Programs\M",
            Links = [new LinkRule { Name = "app", Source = @"C:\Users\u\AppData\Local\App", Target = @"{portableRoot}\Data\AppData\Local\App" }]
        };
        string Convert(string value) => AutoPortableBuilder.ToWindowsPaths($"@=\"{value}\"", profile);
        Assert.Equal(@"@=""\""C:\\Users\\u\\AppData\\Local\\App\\a.exe\"" \""%1\""""", Convert(@"\""D:\\Programs\\M\\Data\\AppData\\Local\\App\\a.exe\"" \""%1\"""));
        Assert.Equal(@"@=""D:\\Programs\\M\\Data\\AppData\\Local\\App2\\a.exe""", Convert(@"D:\\Programs\\M\\Data\\AppData\\Local\\App2\\a.exe"));
        Assert.Equal(@"@=""D:\\Games\\X""", Convert(@"D:\\Games\\X"));
    }

    [Fact]
    public void Launch_command_in_the_user_folder_works_for_any_user_name()
    {
        const string head = "Windows Registry Editor Version 5.00\r\n\r\n";
        const string value = @"""\""C:\\Users\\Админ\\AppData\\App\\a.exe\"" \""%1\""""";
        var text = head + "[HKEY_CURRENT_USER\\Software\\Classes\\app\\shell\\open\\command]\r\n@=" + value
                        + "\r\n\r\n[HKEY_CURRENT_USER\\Software\\App]\r\n@=" + value + "\r\n";
        var shared = RegistryExportFix.ShareUserPaths(text, @"C:\Users\Админ");
        Assert.Contains("@=hex(2):22,00,25,00,55,00", shared);
        // Настройку самой программы не трогаем, и обратно файл читается.
        Assert.Contains("[HKEY_CURRENT_USER\\Software\\App]\r\n@=" + value, shared);
        Assert.Contains(@"@=""\""%USERPROFILE%\\AppData\\App\\a.exe\"" \""%1\""""", RegistryExportFix.DecodeHexStrings(shared));
        Assert.Equal(text, RegistryExportFix.ShareUserPaths(text, @"C:\Users\Другой"));

        // Настоящий reg import и чтение так, как его видит Проводник.
        var test = @"Software\cpl-share-" + Guid.NewGuid().ToString("N");
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, shared.Replace(@"Software\Classes\app", test).Replace(@"Software\App]", test + "\\plain]"), System.Text.Encoding.Unicode);
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("reg.exe", $"import \"{file}\"") { CreateNoWindow = true, UseShellExecute = false })!;
            process.WaitForExit();
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(test + @"\shell\open\command")!;
            Assert.Equal(Microsoft.Win32.RegistryValueKind.ExpandString, key.GetValueKind(""));
            Assert.Equal($"\"{Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}\\AppData\\App\\a.exe\" \"%1\"", key.GetValue(""));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(test, false);
            File.Delete(file);
        }
    }
}

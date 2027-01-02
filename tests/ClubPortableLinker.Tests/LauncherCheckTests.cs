using ClubPortableLinker;
using ClubPortableLinker.Tests;
using Microsoft.Win32;
using Xunit;

// Проверка лаунчера живым откатом. Лаунчер здесь поддельный, а папки и ветка реестра настоящие:
// главный риск проверки — не вернуть чужие данные, и на заглушках его не видно.
public sealed class LauncherCheckTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "cpl-check-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string regName = "CplCheckTest-" + Guid.NewGuid().ToString("N")[..8];
    private string RegRoot => @"HKEY_CURRENT_USER\SOFTWARE\" + regName;
    private string Data => Path.Combine(root, "data");
    private string Game => Path.Combine(root, "games", "WoT");
    private string Manifest => Path.Combine(Data, "games.json");
    private readonly List<string> log = [];
    private readonly List<string> asked = [];

    public LauncherCheckTests()
    {
        Directory.CreateDirectory(Path.Combine(root, "app"));
        Directory.CreateDirectory(Path.Combine(Data, "deep"));
        Directory.CreateDirectory(Game);
        File.WriteAllText(Path.Combine(root, "app", "launcher.exe"), "x");
        File.WriteAllText(Path.Combine(Data, "deep", "user.dat"), "мои настройки");
    }

    public void Dispose()
    {
        Registry.CurrentUser.DeleteSubKeyTree(@"SOFTWARE\" + regName, false);
        try { Directory.Delete(root, true); } catch { }
    }

    private sealed class FakeLauncher(Func<bool> start) : ICheckRunner
    {
        public int Starts;
        public bool Launch(string exe, string mainFolder, Action<string> log) { Starts++; return start(); }
        public void Close(IReadOnlyCollection<string> folders, Action<string> log) { }
    }

    private CheckState State(bool registry = false, bool file = false)
    {
        var state = new CheckState { MainFolder = Path.Combine(root, "app"), Exe = Path.Combine(root, "app", "launcher.exe") };
        state.Games.Add(new CheckGame("WoT", Game));
        state.DataPaths.Add(Data);
        if (registry)
        {
            Registry.SetValue(RegRoot + @"\Installs\7", "InstallDir", Game);
            Registry.SetValue(RegRoot + @"\Installs\7", "Size", 42, RegistryValueKind.DWord);
            Registry.SetValue(RegRoot, "Lang", "ru");
            state.GameKeys.Add(RegRoot + @"\Installs\7");
            state.UserKeys.Add(RegRoot);
        }

        if (file)
        {
            File.WriteAllText(Manifest, "{\"dir\":\"" + Game.Replace(@"\", @"\\") + "\"}");
            state.GameFiles.Add(Manifest);
        }

        return state;
    }

    private CheckResult Run(ICheckRunner runner, CheckState state, Func<bool> sees, Func<string, string?>? answer = null)
    {
        string Ask(WizardPrompt p)
        {
            asked.Add(p.Id);
            return answer?.Invoke(p.Id) ?? p.Id switch
            {
                "check-start" => "go",
                "check-login" => "lost",
                _ => sees() ? "yes" : "no"
            };
        }

        return new LauncherCheck(runner, Ask, log.Add).RunStages(
            new CheckRequest { Folder = state.MainFolder, Name = "Test", JournalRoot = Path.Combine(root, "journal"), StoreRoot = Path.Combine(root, "store"), DiscoverySeconds = 0 },
            new FootprintReport { MainFolder = state.MainFolder, Product = "Test" }, null, state);
    }

    private void AssertEverythingBack(bool registry = false)
    {
        Assert.Equal("мои настройки", File.ReadAllText(Path.Combine(Data, "deep", "user.dat")));
        Assert.Empty(Directory.GetFileSystemEntries(root, "*.cpl-check*", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(root, "journal", "journal.json")));
        if (registry)
        {
            Assert.Equal(Game, Registry.GetValue(RegRoot + @"\Installs\7", "InstallDir", null));
            Assert.Equal(42, Registry.GetValue(RegRoot + @"\Installs\7", "Size", null));
            Assert.Equal("ru", Registry.GetValue(RegRoot, "Lang", null));
        }
    }

    [Fact]
    public void Launcher_that_finds_games_on_disk_needs_no_linker()
    {
        // Сам нашёл игру и записал её к себе: спрашивать «видит ли?» после отката незачем.
        var launcher = new FakeLauncher(() =>
        {
            if (!Directory.Exists(Data))
            {
                Directory.CreateDirectory(Data);
                File.WriteAllText(Path.Combine(Data, "library.db"), "x\0" + Game + "\0");
            }

            return true;
        });
        var result = Run(launcher, State(), () => true);
        Assert.Equal("none", result.Record!.Mode);
        Assert.DoesNotContain("check-sees", asked);
        AssertEverythingBack();
        Assert.False(File.Exists(Path.Combine(Data, "library.db")), "след проверки остался в данных лаунчера");
    }

    [Fact]
    public void Launcher_that_reads_registry_is_reg()
    {
        var state = State(registry: true, file: true);
        bool Sees() => Registry.GetValue(RegRoot + @"\Installs\7", "InstallDir", null) is not null;
        var result = Run(new FakeLauncher(() => true), state, Sees);
        Assert.Equal("reg", result.Record!.Mode);
        Assert.Contains("Installs", result.Record.Reason);
        AssertEverythingBack(registry: true);
    }

    [Fact]
    public void Launcher_that_reads_its_own_file_is_full()
    {
        var result = Run(new FakeLauncher(() => true), State(registry: true, file: true), () => File.Exists(Manifest));
        Assert.Equal("full", result.Record!.Mode);
        Assert.Contains("games.json", result.Record.Reason);
        Assert.Single(result.Record.GameFiles);
        AssertEverythingBack(registry: true);
    }

    [Fact]
    public void Launcher_that_needs_everything_is_full()
    {
        var state = State(registry: true, file: true);
        var result = Run(new FakeLauncher(() => true), state, () => File.Exists(Path.Combine(Data, "deep", "user.dat")));
        Assert.Equal("full", result.Record!.Mode);
        AssertEverythingBack(registry: true);
    }

    [Fact]
    public void Launcher_that_does_not_open_after_rollback_is_full()
    {
        var result = Run(new FakeLauncher(() => Directory.Exists(Data)), State(), () => true);
        Assert.Equal("full", result.Record!.Mode);
        Assert.Contains("не открывает окно", result.Record.Reason);
        AssertEverythingBack();
    }

    [Theory]
    [InlineData("check-login")]
    [InlineData("check-sees")]
    public void Cancel_in_the_middle_returns_everything_and_writes_nothing(string at)
    {
        var result = Run(new FakeLauncher(() => true), State(registry: true), () => true, id => id == at ? "cancel" : null);
        Assert.Equal(CheckOutcome.Cancelled, result.Outcome);
        Assert.True(result.Restored);
        Assert.False(Directory.Exists(Path.Combine(root, "store")));
        AssertEverythingBack(registry: true);
    }

    [Fact]
    public void Game_invisible_before_rollback_gives_no_verdict()
    {
        var launcher = new FakeLauncher(() => true);
        var result = Run(launcher, State(), () => false);
        Assert.Equal(CheckOutcome.Inconclusive, result.Outcome);
        Assert.Equal(1, launcher.Starts);
        AssertEverythingBack();
    }

    [Fact]
    public void Crash_in_the_middle_is_restored_from_journal()
    {
        var state = State(registry: true);
        var journal = Path.Combine(root, "journal");
        var rollback = new CheckRollback(journal, new CheckJournal { Launcher = "Test", Folder = state.MainFolder }, log.Add);
        rollback.SetAside(Data);
        rollback.RemoveKey(state.GameKeys[0]);
        rollback.RemoveKey(RegRoot);
        // Процесс убили, лаунчер успел завести новые данные.
        Directory.CreateDirectory(Data);
        File.WriteAllText(Path.Combine(Data, "new.txt"), "новое");
        Assert.Null(Registry.GetValue(RegRoot, "Lang", null));

        Registry.SetValue(RegRoot, "Later", "после обрыва");

        Assert.Equal("Test", CheckRollback.Interrupted(journal));
        Assert.True(LauncherCheck.Undo(new FakeLauncher(() => true), log.Add, journal));
        // Нажитое после обрыва не пропадает: лежит рядом с датой.
        var kept = Assert.Single(Directory.GetDirectories(root, "data.cpl-check-new-*"));
        Assert.Equal("новое", File.ReadAllText(Path.Combine(kept, "new.txt")));
        Assert.Contains("Later", File.ReadAllText(Assert.Single(Directory.GetFiles(journal, "registry-before-undo-*.json"))));
        Directory.Delete(kept, true);
        AssertEverythingBack(registry: true);
        Assert.Null(LauncherCheck.Undo(new FakeLauncher(() => true), log.Add, journal));
    }

    [Fact]
    public void Second_try_does_not_roll_registry_back_again()
    {
        var journal = Path.Combine(root, "journal");
        var rollback = new CheckRollback(journal, new CheckJournal(), log.Add);
        State(registry: true);
        rollback.SetAside(Data);
        rollback.RemoveKey(RegRoot);
        using (File.Open(Path.Combine(Data + ".cpl-check", "deep", "user.dat"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(rollback.Restore());
        }

        Registry.SetValue(RegRoot, "Lang", "kk");
        Assert.True(CheckRollback.Pending(journal, log.Add)!.Restore());
        Assert.Equal("kk", Registry.GetValue(RegRoot, "Lang", null));
        Assert.Equal("мои настройки", File.ReadAllText(Path.Combine(Data, "deep", "user.dat")));
    }

    [Fact]
    public void Second_check_waits_for_the_first()
    {
        var journal = Path.Combine(root, "journal");
        var rollback = new CheckRollback(journal, new CheckJournal { Launcher = "Test" }, log.Add);
        rollback.SetAside(Data);
        using (CheckRollback.TryLock(journal))
        {
            Assert.Null(CheckRollback.Interrupted(journal));
            Assert.False(LauncherCheck.Undo(new FakeLauncher(() => true), log.Add, journal));
            Assert.False(Directory.Exists(Data));
        }

        Assert.True(LauncherCheck.Undo(new FakeLauncher(() => true), log.Add, journal));
        AssertEverythingBack();
    }

    [Fact]
    public void Another_user_cannot_return_foreign_hkcu()
    {
        State(registry: true);
        var rollback = new CheckRollback(Path.Combine(root, "journal"), new CheckJournal { UserSid = "S-1-5-21-1" }, log.Add);
        rollback.RemoveKey(RegRoot);
        Assert.False(rollback.Restore());
        rollback.Journal.UserSid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        Assert.True(rollback.Restore());
        AssertEverythingBack(registry: true);
    }

    [Fact]
    public void Protected_key_is_refused_before_anything_changes()
    {
        State(registry: true);
        using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\" + regName + @"\Installs\7", true)!;
        var before = key.GetAccessControl();
        var rights = key.GetAccessControl();
        rights.AddAccessRule(new System.Security.AccessControl.RegistryAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.RegistryRights.Delete, System.Security.AccessControl.AccessControlType.Deny));
        key.SetAccessControl(rights);
        try
        {
            var rollback = new CheckRollback(Path.Combine(root, "journal"), new CheckJournal(), log.Add);
            Assert.Throws<InvalidOperationException>(() => rollback.RemoveKey(RegRoot));
            Assert.Empty(rollback.Journal.Keys);
            Assert.Equal("ru", Registry.GetValue(RegRoot, "Lang", null));
        }
        finally
        {
            rights.RemoveAccessRuleAll(new System.Security.AccessControl.RegistryAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                System.Security.AccessControl.RegistryRights.Delete, System.Security.AccessControl.AccessControlType.Deny));
            key.SetAccessControl(rights);
        }
    }

    [Fact]
    public void Own_rights_of_a_key_come_back()
    {
        State(registry: true);
        var everyone = new System.Security.Principal.SecurityIdentifier("S-1-1-0");
        using (var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\" + regName, true)!)
        {
            var rights = key.GetAccessControl();
            rights.AddAccessRule(new System.Security.AccessControl.RegistryAccessRule(everyone,
                System.Security.AccessControl.RegistryRights.ReadKey, System.Security.AccessControl.AccessControlType.Allow));
            key.SetAccessControl(rights);
        }

        var rollback = new CheckRollback(Path.Combine(root, "journal"), new CheckJournal(), log.Add);
        rollback.RemoveKey(RegRoot);
        Assert.True(rollback.Restore());
        using var back = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\" + regName)!;
        Assert.Contains(back.GetAccessControl().GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.RegistryAccessRule>(), r => r.IdentityReference.Equals(everyone));
        AssertEverythingBack(registry: true);
    }

    [Fact]
    public void Installer_folders_are_not_launcher_data()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.True(LauncherCheck.PutThereByInstaller(Path.Combine(pf, "Common Files", "Epic Online Services")));
        Assert.True(LauncherCheck.PutThereByInstaller(Path.Combine(pf, "Epic Pen")));
        Assert.False(LauncherCheck.PutThereByInstaller(@"C:\ProgramData\Epic"));
    }

    [Fact]
    public void Junction_is_set_aside_itself_and_its_target_stays_untouched()
    {
        var package = Path.Combine(root, "package");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "save.dat"), "пакет");
        var link = Path.Combine(root, "link");
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{package}\"") { CreateNoWindow = true })!)
        {
            p.WaitForExit();
        }

        var rollback = new CheckRollback(Path.Combine(root, "journal"), new CheckJournal(), log.Add);
        rollback.SetAside(link);
        Assert.False(Directory.Exists(link));
        Directory.CreateDirectory(link);
        File.WriteAllText(Path.Combine(link, "save.dat"), "лаунчер начал заново");
        Assert.True(rollback.Restore());
        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
        Assert.Equal("пакет", File.ReadAllText(Path.Combine(link, "save.dat")));
    }

    [Theory]
    [InlineData(@"dir=D:\Games\WoT", true)]
    [InlineData("{\"d\":\"D:\\\\Games\\\\WoT\\\\win64\"}", true)]
    [InlineData("path: d:/games/wot/", true)]
    [InlineData(@"dir=D:\Games\WoT_EU", false)]
    [InlineData(@"dir=D:\Games", false)]
    public void Path_is_found_in_any_spelling(string text, bool expected)
    {
        Assert.Equal(expected, PathMentions.Contains(text, @"D:\Games\WoT"));
        Assert.Equal(expected, PathMentions.Contains(System.Text.Encoding.Unicode.GetBytes(text), @"D:\Games\WoT"));
    }

    [Fact]
    public void Installer_keys_stay_and_game_keys_go()
    {
        const string vendor = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Vendor";
        const string uninstall = @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        var registry = new FakeRegistryView()
            .Set(vendor + @"\Launcher", "InstallDir", @"C:\Vendor\")
            .Set(vendor + @"\Launcher", "LastGame", @"D:\Games\WoT")
            .Set(vendor + @"\Launcher\Installs\7", "InstallDir", "D:/Games/WoT/")
            .Set(@"HKEY_CURRENT_USER\SOFTWARE\Vendor", "Lang", "ru")
            .Set(uninstall + @"\777", "InstallLocation", @"D:\Games\WoT")
            .Set(@"HKEY_LOCAL_MACHINE\SOFTWARE\Studio\WoT", "Install Dir", @"D:\Games\WoT\")
            .Set(@"HKEY_LOCAL_MACHINE\SOFTWARE\Archiver\History", "0", @"D:\Games\WoT")
            .Set(uninstall + @"\Other", "InstallLocation", @"D:\Games\Other");
        var state = new CheckState { MainFolder = @"C:\Vendor", Exe = @"C:\Vendor\v.exe" };
        state.Games.Add(new CheckGame("WoT", @"D:\Games\WoT"));
        LauncherCheck.CollectRegistry(state, registry, [vendor, @"HKEY_CURRENT_USER\SOFTWARE\Vendor"]);

        Assert.Equal([vendor + @"\Launcher\Installs\7", uninstall + @"\777"], state.GameKeys);
        Assert.Equal([(vendor + @"\Launcher", "LastGame"), (@"HKEY_LOCAL_MACHINE\SOFTWARE\Studio\WoT", "Install Dir")], state.GameValues);
        Assert.Equal([@"HKEY_CURRENT_USER\SOFTWARE\Vendor"], state.UserKeys);
    }

    [Fact]
    public void Files_with_account_session_are_never_put_back_separately()
    {
        var state = State(file: true);
        state.GameFiles.Clear();
        var session = Path.Combine(Data, "account.ini");
        File.WriteAllText(session, $"RefreshToken=abc\nLastDir={Game}");
        LauncherCheck.CollectFiles(state);
        Assert.Equal([Manifest], state.GameFiles);
        Assert.Equal([session], state.SessionFiles);
    }

    [Fact]
    public void Check_beats_recipe_only_for_its_own_folder()
    {
        var store = Path.Combine(root, "store");
        LauncherCheckStore.Save(new LauncherCheckRecord { Id = "epic-new", Name = "Epic", Folder = Path.Combine(root, "app"), Exe = "launcher.exe", Mode = "none", Version = "3.1" }, store);
        var records = LauncherCheckStore.Load(store);
        Assert.Equal("none", LauncherCheckStore.Find(records, "epic", Path.Combine(root, "app"))!.Mode);
        Assert.Null(LauncherCheckStore.Find(records, "epic", Path.Combine(root, "old")));
        Assert.True(LauncherCheckStore.IsStale(records[0], "4.0.1"));
        Assert.False(LauncherCheckStore.IsStale(records[0], "3.9"));
        // exe переехал в папку новой версии — ищем его; исчез совсем — запись устарела.
        records[0].Exe = @"app-1.0\launcher.exe";
        Assert.False(LauncherCheckStore.IsStale(records[0]));
        records[0].Exe = @"app-1.0\gone.exe";
        Assert.True(LauncherCheckStore.IsStale(records[0]));
    }

    [Fact]
    public void Program_folder_inside_data_folder_is_left_in_place()
    {
        var main = Path.Combine(Data, "Launcher");
        Directory.CreateDirectory(main);
        Assert.Equal([Path.Combine(Data, "deep")], LauncherCheck.Around(Data, main));
    }

    [Fact]
    public void Whole_hive_is_never_touched() =>
        Assert.Throws<InvalidOperationException>(() => RegistryTree.Split(@"HKEY_CURRENT_USER\SOFTWARE"));
}
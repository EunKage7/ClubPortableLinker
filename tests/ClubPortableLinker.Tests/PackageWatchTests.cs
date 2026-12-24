using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using ClubPortableLinker;
using Microsoft.Win32;

namespace ClubPortableLinker.Tests;

// Слежение: линкер сам замечает, что пакет отстал, сам поправляет и говорит об этом словами.
public sealed class PackageWatchTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string ProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    // Только буквы: имя должно быть цельным словом, как у настоящей программы.
    private readonly string _app = "Cplwatch" + new string(Guid.NewGuid().ToString("N").Select(c => char.IsDigit(c) ? (char)('g' + c - '0') : c).Take(8).ToArray());
    private readonly string _root = Directory.CreateTempSubdirectory("cpl-watch-").FullName;
    private readonly List<string> _cleanup = [];

    public void Dispose()
    {
        foreach (var path in _cleanup.Append(Path.Combine(ProgramData, _app)))
        {
            if (!Directory.Exists(path)) continue;
            // Ссылку снимаем как ссылку: рекурсивное удаление ушло бы в пакет.
            var link = (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            Directory.Delete(path, recursive: !link);
        }

        Directory.Delete(_root, recursive: true);
    }

    // ─── удалённые игры ─────────────────────────────────────────────────────────────

    private static GameStaleness Game(string name, GamePathState state, bool library = true) =>
        new(new GameModule { Name = name }, state, [new GameRegPath("x.reg", "k", "InstallDir", @"D:\Games\" + name)], LibraryPresent: library);

    [Fact]
    public void Missing_game_is_pruned_only_after_a_day_and_forgotten_when_it_returns()
    {
        var state = new PackageWatchState();
        GameStaleness[] gone = [Game("A", GamePathState.Missing), Game("B", GamePathState.Ok)];
        var notes = new List<WatchNote>();

        Assert.Empty(PackageWatch.DueForPrune(state, gone, Now, notes));
        Assert.Equal(WatchKind.Waiting, Assert.Single(notes).Kind);
        Assert.Empty(PackageWatch.DueForPrune(state, gone, Now.AddHours(5), []));
        Assert.Equal(["A"], PackageWatch.DueForPrune(state, gone, Now.AddHours(21), []));

        // Переустановили — отсчёт начинается заново.
        PackageWatch.DueForPrune(state, [Game("A", GamePathState.Ok)], Now.AddHours(22), []);
        Assert.Empty(state.MissingSince);
        Assert.Empty(PackageWatch.DueForPrune(state, gone, Now.AddHours(23), []));
    }

    [Fact]
    public void All_games_gone_or_no_library_is_a_question_for_the_human()
    {
        var state = new PackageWatchState();
        GameStaleness[] all = [Game("A", GamePathState.Missing), Game("B", GamePathState.Missing)];
        PackageWatch.DueForPrune(state, all, Now, []);
        var notes = new List<WatchNote>();
        Assert.Empty(PackageWatch.DueForPrune(state, all, Now.AddDays(3), notes));
        Assert.Equal(WatchKind.NeedsYou, Assert.Single(notes).Kind);

        notes.Clear();
        GameStaleness[] renamed = [Game("A", GamePathState.Missing, library: false), Game("B", GamePathState.Ok)];
        Assert.Empty(PackageWatch.DueForPrune(state, renamed, Now.AddDays(3), notes));
        Assert.Equal(WatchKind.NeedsYou, Assert.Single(notes).Kind);
    }

    // ─── перенесённая игра ──────────────────────────────────────────────────────────

    [Fact]
    public void Moved_game_takes_its_new_place_from_the_launcher()
    {
        // Путь на C: проверка игр не судит, поэтому нужен второй диск.
        var system = Path.GetPathRoot(Environment.SystemDirectory);
        var drive = DriveInfo.GetDrives().FirstOrDefault(d => d.DriveType == DriveType.Fixed && d.IsReady && d.Name != system && d.AvailableFreeSpace > 1 << 20);
        if (drive is null) return;

        var library = Path.Combine(drive.Name, _app);
        _cleanup.Add(library);
        var newDir = Path.Combine(library, "New", "Game");
        Directory.CreateDirectory(newDir);
        var key = $@"HKEY_CURRENT_USER\Software\{_app}";
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey($@"Software\{_app}")) k.SetValue("InstallDir", newDir);
            var old = Path.Combine(_root, ".portable", "Registry", "Games", "old-name.reg");
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            File.WriteAllText(old, $"Windows Registry Editor Version 5.00\r\n\r\n[{key}]\r\n\"InstallDir\"=\"{Path.Combine(library, "Old", "Game").Replace("\\", "\\\\")}\"\r\n", Encoding.Unicode);
            var profile = new AppProfile { Name = _app, PortableRoot = "{configDir}", ConfigDirectory = _root };
            profile.Games.Add(new GameModule { Name = "Game", RegistryFiles = [@"{portableRoot}\.portable\Registry\Games\old-name.reg"] });

            var live = new GameCoverage(new InstalledGame("Test", "Game", newDir, [key], "тест"), true, true, false);
            var moved = PackageWatch.RefreshMovedGames(profile, _root, GameStalenessCheck.Analyze(profile), [live], _ => { });

            Assert.Equal(["Game"], moved);
            Assert.False(File.Exists(old));   // иначе Run.bat импортировал бы оба пути
            Assert.Equal(GamePathState.Ok, Assert.Single(GameStalenessCheck.Analyze(profile)).State);

            // Лаунчер сам ещё помнит старое место: пакет остаётся как был.
            using (var k = Registry.CurrentUser.CreateSubKey($@"Software\{_app}")) k.SetValue("InstallDir", Path.Combine(library, "Nowhere"));
            var file = PathTokens.Expand(Assert.Single(profile.Games[0].RegistryFiles), profile);
            var text = File.ReadAllText(file).Replace("New", "Old");
            File.WriteAllText(file, text, Encoding.Unicode);
            Assert.Empty(PackageWatch.RefreshMovedGames(profile, _root, GameStalenessCheck.Analyze(profile), [live], _ => { }));
            Assert.Equal(text, File.ReadAllText(file));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\{_app}", throwOnMissingSubKey: false);
        }
    }

    // ─── лаунчер ────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("EpicGamesUpdater", "EpicGamesLauncher", true)]
    [InlineData("Epic Games Launcher", "EpicGamesLauncher", true)]
    [InlineData("Epic Games Studio", "EpicGamesLauncher", false)]   // другая программа того же вендора
    [InlineData("Microsoft.NET", "Wargaming.net", false)]
    [InlineData("EA Games", "EA", false)]                           // короткое имя ничего не доказывает
    public void Only_the_same_program_counts_as_own(string folder, string known, bool own)
    {
        Assert.Equal(own, PackageWatch.IsOwnFreshFolder(@"C:\ProgramData\" + folder, Now, Now.AddDays(-1), [known]));
        Assert.False(PackageWatch.IsOwnFreshFolder(@"C:\ProgramData\" + folder, Now.AddDays(-2), Now.AddDays(-1), [known]));
    }

    [Fact]
    public void Updated_launcher_without_new_folders_is_accepted_and_the_next_pass_is_quiet()
    {
        BuildPackage(stampVersion: "0.0.1");
        var first = Serve();
        Assert.Contains(first.WatchNotes, n => n is { Kind: WatchKind.Fixed, Code: "launcher_updated" });
        Assert.Equal(PackageState.Ok, first.State);
        Assert.Empty(LauncherStamps.FindDrift(Load()));

        Assert.Empty(Serve().WatchNotes);
    }

    [Theory]
    [InlineData("0.0.1")]
    [InlineData(null)]   // отметку версии поставили уже после обновления
    public void New_version_folder_is_written_into_the_package(string? stamp)
    {
        BuildPackage(stamp, "app-1.0.0");
        var data = Path.Combine(_root, "Data", "ProgramData", _app);
        Directory.CreateDirectory(Path.Combine(data, "app-1.0.10"));
        File.Copy(Path.Combine(data, "app-1.0.0", "app.exe"), Path.Combine(data, "app-1.0.10", "app.exe"));
        File.SetLastWriteTimeUtc(Path.Combine(data, "app-1.0.10", "app.exe"), DateTime.UtcNow.AddMinutes(1));

        var result = Serve();

        Assert.Contains(result.WatchNotes, n => n is { Kind: WatchKind.Fixed, Code: "launcher_updated" });
        Assert.Equal(PackageState.Ok, result.State);
        Assert.Contains("app-1.0.10", Assert.Single(Load().Batches).TargetExe);
        Assert.Contains("app-1.0.10", File.ReadAllText(Path.Combine(_root, "Run.bat")));
        Assert.Empty(Serve().WatchNotes);
    }

    [Fact]
    public void New_folder_of_the_launcher_moves_into_the_package()
    {
        BuildPackage(stampVersion: "0.0.1");
        var fresh = NewFolder(_app + "Updater");
        File.WriteAllText(Path.Combine(fresh, "state.json"), "данные");

        var result = Serve();

        Assert.Contains(result.WatchNotes, n => n.Kind == WatchKind.Fixed && n.Text.Contains(fresh));
        Assert.True((File.GetAttributes(fresh) & FileAttributes.ReparsePoint) != 0);
        Assert.Equal("данные", File.ReadAllText(Path.Combine(_root, "Data", "ProgramData", _app + "Updater", "state.json")));
        Assert.Contains(_app + "Updater", File.ReadAllText(Path.Combine(_root, "Run.bat")));
        Assert.Equal(PackageState.Ok, result.State);
        Assert.Empty(Serve().WatchNotes);
    }

    [Fact]
    public void Busy_folder_waits_and_the_package_stays_as_it_was()
    {
        BuildPackage(stampVersion: "0.0.1");
        var fresh = NewFolder(_app + "Updater");
        using (var held = new FileStream(Path.Combine(fresh, "lock.db"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            var result = Serve();
            Assert.DoesNotContain(result.WatchNotes, n => n.Kind == WatchKind.Fixed && n.Code == "launcher_updated");
            Assert.Contains(result.WatchNotes, n => n.Code == "launcher_updated");
            Assert.Single(Load().Links);
            Assert.True(held.CanWrite && File.Exists(Path.Combine(fresh, "lock.db")));
        }

        Assert.Contains(Serve().WatchNotes, n => n is { Kind: WatchKind.Fixed, Code: "launcher_updated" });
    }

    [Fact]
    public void Doubtful_folder_is_left_to_the_human()
    {
        BuildPackage(stampVersion: "0.0.1");
        var other = NewFolder(_app + " Studio");
        var result = Serve();
        Assert.Contains(result.WatchNotes, n => n.Kind == WatchKind.NeedsYou && n.Text.Contains(other));
        Assert.True((File.GetAttributes(other) & FileAttributes.ReparsePoint) == 0);
        Assert.NotEmpty(LauncherStamps.FindDrift(Load()));
    }

    [Fact]
    public void Rolled_back_launcher_is_not_accepted_silently()
    {
        BuildPackage(stampVersion: "9999.0.0");
        Assert.Contains(Serve().WatchNotes, n => n is { Kind: WatchKind.NeedsYou, Code: "launcher_updated" });
        Assert.NotEmpty(LauncherStamps.FindDrift(Load()));
    }

    // ─── Run.bat и чужие правки ─────────────────────────────────────────────────────

    [Fact]
    public void Lagging_or_missing_run_bat_is_rebuilt()
    {
        BuildPackage();
        Assert.Empty(Serve().WatchNotes);

        var bat = Path.Combine(_root, "Run.bat");
        var good = File.ReadAllText(bat);
        File.WriteAllText(bat, good.Replace("call :reg", "rem call :reg"));   // поколение то же, а работает иначе
        Assert.Contains(Serve().WatchNotes, n => n is { Kind: WatchKind.Fixed, Code: "batch_outdated" });
        Assert.Equal(good, File.ReadAllText(bat));

        File.Delete(bat);
        Assert.Contains(Serve().WatchNotes, n => n is { Kind: WatchKind.Fixed, Code: "batch_outdated" });
        Assert.Equal(good, File.ReadAllText(bat));
    }

    [Fact]
    public void Tampered_package_and_report_only_mode_change_nothing()
    {
        BuildPackage(stampVersion: "0.0.1");
        File.Delete(Path.Combine(_root, "Run.bat"));
        ServerMaintenance.Run([_root], captureNewGames: false, _ => { }, new WatchOptions(Quick: true, Harden: true));
        Assert.False(File.Exists(Path.Combine(_root, "Run.bat")));
        Assert.NotEmpty(LauncherStamps.FindDrift(Load()));

        File.WriteAllText(Path.Combine(_root, ".portable", "Registry", "planted.reg"), "Windows Registry Editor Version 5.00\r\n");
        var result = Serve(harden: true);
        Assert.Contains(result.WatchNotes, n => n is { Kind: WatchKind.NeedsYou, Code: "integrity_mismatch" });
        Assert.DoesNotContain(result.WatchNotes, n => n.Kind == WatchKind.Fixed);
        Assert.False(File.Exists(Path.Combine(_root, "Run.bat")));
        Assert.NotEmpty(PackageIntegrity.Verify(_root, _ => { }));
    }

    [Fact]
    public void Round_stops_between_packages_and_returns_the_report()
    {
        BuildPackage();
        using var stop = new CancellationTokenSource();
        var seen = new List<int>();
        Assert.Throws<OperationCanceledException>(() => ServerMaintenance.Run([_root, _root, _root], captureNewGames: false, _ => { }, new WatchOptions(Quick: true),
            (n, _) => { seen.Add(n); stop.Cancel(); }, stop.Token));
        Assert.Equal([1], seen);
        Assert.NotNull(Assert.Single(ServerMaintenance.Run([_root], captureNewGames: false, _ => { }, new WatchOptions(Quick: true))).Report);
    }

    // ─── права ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void Open_package_waits_for_the_answer_then_closes_and_opens_back()
    {
        if (!IsAdmin()) return;
        BuildPackage();
        Open(_root);
        var before = PackageAcl.FindWeakSpots(_root, Load());
        Assert.NotEmpty(before);

        Assert.Contains(Serve(harden: null).WatchNotes, n => n is { Kind: WatchKind.NeedsYou, Code: "package_acl_weak" });
        Assert.DoesNotContain(Serve(harden: false).WatchNotes, n => n.Code == "package_acl_weak");
        Assert.Equal(before.Count, PackageAcl.FindWeakSpots(_root, Load()).Count);

        Assert.Contains(Serve(harden: true).WatchNotes, n => n is { Kind: WatchKind.Fixed, Code: "package_acl_weak" });
        Assert.Empty(PackageAcl.FindWeakSpots(_root, Load()));
        Assert.NotNull(PackageAcl.BroadWriter(Path.Combine(_root, "Data")));   // данные программы открыты

        Assert.True(PackageAcl.Reopen(_root, _ => { }));
        Assert.Equal(before.Count, PackageAcl.FindWeakSpots(_root, Load()).Count);
        Assert.Empty(Serve(harden: true).WatchNotes);   // решение человека помним
        Assert.NotEmpty(PackageAcl.FindWeakSpots(_root, Load()));
    }

    // 25.12.2026: проверка предупреждала об открытой папке служб, а «Починить» писала «Чинить нечего».
    [Fact]
    public void Repair_closes_an_open_package_but_not_the_one_a_human_opened()
    {
        if (!IsAdmin()) return;
        BuildPackage();
        Open(_root);
        IReadOnlyList<string> Repair() => PackageSelfFix.FixVerify(new SelfFixContext(_root, "", null), PackageVerifier.Verify(_root), _ => { });
        Assert.Contains(PackageVerifier.Verify(_root).Issues, i => i.Code == "package_acl_weak");

        Assert.Contains("закрыл служебные файлы пакета от записи", Repair());
        Assert.Empty(PackageAcl.FindWeakSpots(_root, Load()));
        Assert.DoesNotContain(PackageVerifier.Verify(_root).Issues, i => i.Code == "package_acl_weak");

        Assert.True(PackageAcl.Reopen(_root, _ => { }));
        var kept = Assert.Single(PackageVerifier.Verify(_root).Issues, i => i.Code.StartsWith("package_", StringComparison.Ordinal));
        Assert.Equal("package_kept_open", kept.Code);
        Assert.False(PackageSelfFix.CanFix(kept.Code));
        Repair();
        Assert.NotEmpty(PackageAcl.FindWeakSpots(_root, Load()));
    }

    [Fact]
    public void Reopen_does_not_follow_a_planted_link()
    {
        if (!IsAdmin()) return;
        BuildPackage();
        var victim = Directory.CreateTempSubdirectory("cpl-victim-").FullName;
        _cleanup.Add(victim);
        var link = Path.Combine(_root, "trap");
        using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{victim}\"") { CreateNoWindow = true })!) mk.WaitForExit();
        var before = new DirectoryInfo(victim).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        new PackageWatchState { AclBefore = new() { ["trap"] = "D:(A;OICI;FA;;;WD)" } }.Save(_root);
        try
        {
            Assert.False(PackageAcl.Reopen(_root, _ => { }));
            Assert.Equal(before, new DirectoryInfo(victim).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void Single_package_pass_keeps_the_server_summary()
    {
        BuildPackage();
        WatchTask.RunOnce([_root], allPackages: false, harden: false, _ => { }, _root);
        Assert.Null(WatchSummary.Load(_root));
    }

    [Fact]
    public void Service_folder_stays_writable_only_where_the_program_writes()
    {
        var folder = Path.Combine(_root, "svc");
        string Put(string relative, DateTime time)
        {
            var file = Path.Combine(folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "x");
            File.SetCreationTimeUtc(file, time);
            File.SetLastWriteTimeUtc(file, time);
            return file;
        }

        Put("service.exe", Now);
        Put("license.txt", Now);
        var settings = Put("settings.yaml", Now.AddDays(1));
        Put(@"locales\ru.pak", Now);
        Put(@"state\user.db", Now.AddDays(1));
        Put(@"logs\a.log", Now);
        Put(@"plugins\p.dll", Now.AddDays(1));
        Put(@"plugins\p.log", Now.AddDays(1));

        Assert.Equal(
            new[] { settings, Path.Combine(folder, "logs"), Path.Combine(folder, "state") }.Order(),
            PackageAcl.WritableInside(folder).Order());
    }

    [Fact]
    public void Program_living_in_the_package_folder_is_not_locked_out()
    {
        var profile = new AppProfile { Name = "P", PortableRoot = "{configDir}", ConfigDirectory = _root };
        profile.Batches.Add(new BatchRule { Name = "P", Path = @"{portableRoot}\Run.bat", TargetExe = @"{portableRoot}\App\bin\p.exe" });
        Assert.Equal([Path.Combine(_root, "App")], PackageAcl.ProgramFolders(_root, profile, []));

        profile.Batches[0].TargetExe = @"{portableRoot}\p.exe";   // пишет прямо в корень — такой не закрыть
        Assert.Equal([_root], PackageAcl.ProgramFolders(_root, profile, []));
    }

    // ─── итог и задача ──────────────────────────────────────────────────────────────

    [Fact]
    public void Same_finding_in_many_packages_is_one_line()
    {
        var results = Enumerable.Range(1, 14).Select(i => new PackageServiceResult($@"D:\P{i}", $"P{i}", PackageState.Ok, 0, 0, 0, [], [], [],
            [new WatchNote(WatchKind.NeedsYou, "package_acl_weak", "Открыт.", "Реши.")])).ToList();
        Assert.Equal("P1, P2, P3 и ещё 11: Открыт. Реши.", Assert.Single(WatchSummary.Lines(results, WatchKind.NeedsYou)));

        var input = new ShiftInput(results, [], 0, 0, 0);
        Assert.Equal(ShiftLevel.Attention, ShiftReport.Decide(input).Level);
        Assert.Contains("Нужен ты:", ShiftReport.BuildText(input, Now, "PC"));
    }

    [Fact]
    public void Summary_survives_the_disk()
    {
        var saved = new WatchSummary { AtUtc = Now, Packages = 2, Fixed = ["Steam: поправил"] };
        saved.Save(_root);
        Assert.Equal(["Steam: поправил"], WatchSummary.Load(_root)!.Fixed);
        Assert.Contains("Steam: поправил", File.ReadAllText(Path.Combine(_root, "watch.log")));
        Assert.Null(WatchSummary.Load(Path.Combine(_root, "нет")));
    }

    [Fact]
    public void Task_runs_as_the_same_user_and_escapes_the_path()
    {
        var xml = XDocument.Parse(WatchTask.BuildXml(@"C:\Tom & Jerry\ClubPortableLinker.exe", @"PC\Иван").Replace("encoding=\"UTF-16\"", ""));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal(@"C:\Tom & Jerry\ClubPortableLinker.exe", xml.Descendants(ns + "Command").Single().Value);
        Assert.Equal("--watch", xml.Descendants(ns + "Arguments").Single().Value);
        Assert.Equal("InteractiveToken", xml.Descendants(ns + "LogonType").Single().Value);
        Assert.All(xml.Descendants(ns + "UserId"), u => Assert.Equal(@"PC\Иван", u.Value));
    }

    // ─── стенд ──────────────────────────────────────────────────────────────────────

    private string NewFolder(string name)
    {
        var path = Path.Combine(ProgramData, name);
        _cleanup.Add(path);
        Directory.CreateDirectory(path);
        return path;
    }

    private AppProfile Load() => ConfigStore.Load(_root).Profiles[0];

    private PackageServiceResult Serve(bool? harden = false) =>
        Assert.Single(ServerMaintenance.Run([_root], captureNewGames: true, _ => { }, new WatchOptions(Quick: true, Harden: harden)));

    // Настоящий применённый пакет: программа в ProgramData, данные в пакете, на старом месте ссылка.
    private void BuildPackage(string? stampVersion = null, string folder = "")
    {
        var source = Path.Combine(ProgramData, _app);
        Directory.CreateDirectory(Path.Combine(source, folder));
        File.Copy(typeof(PackageWatch).Assembly.Location, Path.Combine(source, folder, "app.exe"));
        Directory.CreateDirectory(Path.Combine(_root, ".portable", "Registry"));
        var profile = new AppProfile
        {
            Name = _app, PortableRoot = "{configDir}", ConfigDirectory = _root,
            Links = [new LinkRule { Name = _app, Source = source, Target = PackageLayout.TargetToken(source) }],
            Batches = [new BatchRule { Name = _app, Path = @"{portableRoot}\Run.bat", TargetExe = Path.Combine(source, folder, "app.exe") }]
        };
        if (stampVersion is not null)
        {
            profile.LauncherStamps = [new LauncherStamp { Batch = _app, Version = stampVersion, StampedUtc = DateTime.UtcNow.AddMinutes(-5) }];
        }

        ConfigStore.SavePackage(_root, new PortableConfig { Profiles = [profile] });
        var links = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Links), _ => { });
        var batches = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Batches), _ => { });
        Assert.True(links.Success && batches.Success);
        PackageIntegrity.Write(_root, _ => { });
    }

    private static void Open(string path)
    {
        var info = new DirectoryInfo(path);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    private static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
}

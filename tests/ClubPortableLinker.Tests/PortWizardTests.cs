using System.Text;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Маршрут мастера «портировать программу» без системы: подделка бэкенда записывает, что
// мастер попросил сделать, а тест проверяет — какие этапы пройдены, где остановка, что спрошено.
public class PortWizardTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "cpl-wiz-" + Guid.NewGuid().ToString("N"));

    public PortWizardTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { Directory.Delete(_temp, true); } catch { }
    }

    private string MakeFile(string name)
    {
        var path = Path.Combine(_temp, name);
        File.WriteAllText(path, "x");
        return path;
    }

    private static LauncherVerdict Verdict(LauncherMode mode, bool verified = true) => new()
    {
        Name = "Test Launcher",
        Reason = "причина для теста",
        Source = "рецепт test",
        Recommended = mode,
        Effective = mode,
        Verified = verified
    };

    private (PortWizard Wizard, FakeHost Host) Make(FakeBackend backend, params string[] answers)
    {
        var host = new FakeHost(answers);
        return (new PortWizard(host, backend), host);
    }

    private static StageState StateOf(WizardReport report, WizardStage stage) =>
        report.Stages.First(s => s.Stage == stage).State;

    [Fact]
    public void Installed_program_goes_all_the_way_without_installer()
    {
        var exe = MakeFile("app.exe");
        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.InstalledExe };
        var (wizard, _) = Make(backend);

        var report = wizard.Run(new WizardRequest { Source = exe });

        Assert.True(report.Success, report.Summary);
        Assert.Equal(StageState.Skipped, StateOf(report, WizardStage.Install));
        Assert.Equal(StageState.Done, StateOf(report, WizardStage.FirstRun));
        Assert.Equal(StageState.Done, StateOf(report, WizardStage.Build));
        Assert.Equal(StageState.Done, StateOf(report, WizardStage.Verify));
        Assert.Equal(StageState.Done, StateOf(report, WizardStage.Drill));
        Assert.Contains("BuildFromFolder", backend.Calls);
        Assert.DoesNotContain("StartInstaller", backend.Calls);
        Assert.Equal("full", report.Verdict!.Mode);
        Assert.True(report.DrillPassed);
    }

    [Fact]
    public void Verified_none_verdict_stops_before_anything_changes()
    {
        var exe = MakeFile("wgc.exe");
        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.InstalledExe, Verdict = Verdict(LauncherMode.None) };
        var (wizard, host) = Make(backend, "skip");

        var report = wizard.Run(new WizardRequest { Source = exe });

        Assert.True(report.Success);
        Assert.Null(report.PackageFolder);
        Assert.Contains("не нужен", report.Summary);
        Assert.Equal(StageState.Skipped, StateOf(report, WizardStage.Build));
        Assert.DoesNotContain("BuildFromFolder", backend.Calls);
        Assert.DoesNotContain("StartProgram", backend.Calls);
        Assert.Contains(host.Asked, p => p.Kind == PromptKind.ConfirmVerdict);
    }

    [Fact]
    public void Operator_can_force_full_package_against_verdict()
    {
        var exe = MakeFile("wgc.exe");
        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.InstalledExe, Verdict = Verdict(LauncherMode.None, verified: false) };
        var (wizard, _) = Make(backend, "full");

        var report = wizard.Run(new WizardRequest { Source = exe });

        Assert.Contains("BuildFromFolder", backend.Calls);
        Assert.NotNull(report.PackageFolder);
    }

    [Fact]
    public void Installer_snapshot_install_first_run_then_build_by_difference()
    {
        var setup = MakeFile("CoolAppSetup-1.2.3.exe");
        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.Installer, Family = InstallerFamily.Inno };
        var (wizard, _) = Make(backend);

        var report = wizard.Run(new WizardRequest { Source = setup });

        Assert.True(report.Success, report.Summary);
        var order = backend.Calls.Where(c => c is "CaptureSnapshots" or "StartInstaller" or "FindInstalled" or "StartProgram" or "BuildFromSnapshot").ToList();
        Assert.Equal(["CaptureSnapshots", "StartInstaller", "FindInstalled", "StartProgram", "BuildFromSnapshot"], order);
        Assert.DoesNotContain("BuildFromFolder", backend.Calls);
        // Имя — по папке, которую поставил установщик, а не по имени файла установщика.
        Assert.Equal("CoolApp", report.Name);
    }

    [Fact]
    public void Plan_only_changes_nothing()
    {
        var setup = MakeFile("SomeSetup.exe");
        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.Installer, Admin = false };
        var (wizard, _) = Make(backend);

        var report = wizard.Run(new WizardRequest { Source = setup, PlanOnly = true });

        Assert.Equal(StageState.Done, StateOf(report, WizardStage.Decide));
        Assert.All(new[] { WizardStage.Install, WizardStage.FirstRun, WizardStage.Build, WizardStage.Verify, WizardStage.Drill },
            s => Assert.Equal(StageState.Skipped, StateOf(report, s)));
        Assert.DoesNotContain("CaptureSnapshots", backend.Calls);
        Assert.DoesNotContain("StartInstaller", backend.Calls);
    }

    [Fact]
    public void No_admin_is_a_clear_failure_with_a_fix()
    {
        var exe = MakeFile("app.exe");
        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.InstalledExe, Admin = false };
        var (wizard, _) = Make(backend);

        var report = wizard.Run(new WizardRequest { Source = exe });

        Assert.False(report.Success);
        var preflight = report.Stages.First(s => s.Stage == WizardStage.Preflight);
        Assert.Equal(StageState.Failed, preflight.State);
        Assert.Contains("администратора", preflight.Failure!.FixHint);
        Assert.All(report.Stages.Where(s => s.Stage > WizardStage.Preflight), s => Assert.Equal(StageState.Skipped, s.State));
    }

    [Fact]
    public void Build_failure_offers_restore_command_when_package_exists()
    {
        var exe = MakeFile("app.exe");
        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.InstalledExe, BuildThrows = true, PackageAfterFailure = true };
        var (wizard, _) = Make(backend);

        var report = wizard.Run(new WizardRequest { Source = exe });

        Assert.False(report.Success);
        var build = report.Stages.First(s => s.Stage == WizardStage.Build);
        Assert.Equal(StageState.Failed, build.State);
        Assert.Contains("--restore-package", build.Failure!.FixCommand);
        Assert.Equal(StageState.Skipped, StateOf(report, WizardStage.Drill));
    }

    [Fact]
    public void Resume_after_crash_mid_build_reapplies_instead_of_rebuilding()
    {
        var setup = MakeFile("AppSetup.exe");
        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.Installer, ExistingPackage = true };
        var state = new WizardState
        {
            Source = setup,
            Name = "CoolApp",
            Destination = Path.Combine(_temp, "Programs", "CoolApp"),
            InputKind = WizardInputKind.Installer,
            MainFolder = Path.Combine(_temp, "CoolApp"),
            FsSnapshotPath = Path.Combine(_temp, "before-fs.json")
        };
        foreach (var stage in new[] { WizardStage.Preflight, WizardStage.Identify, WizardStage.Decide, WizardStage.Install, WizardStage.FirstRun })
        {
            state.StageOf(stage).State = StageState.Done;
        }

        state.StageOf(WizardStage.Build).State = StageState.Running;
        var (wizard, _) = Make(backend);

        var report = wizard.Run(new WizardRequest { Source = setup }, state, backend.Work);

        Assert.Contains("ReapplyPackage", backend.Calls);
        Assert.DoesNotContain("BuildFromSnapshot", backend.Calls);
        Assert.DoesNotContain("StartInstaller", backend.Calls);
        Assert.True(report.Success, report.Summary);
    }

    // Сбой записывает этапы за собой как «не дошли». Продолжение обязано их пройти, а не
    // отрапортовать успех без пакета и стереть снимок «до установки».
    [Fact]
    public void Resume_after_failed_stage_runs_everything_after_it()
    {
        var setup = MakeFile("AppSetup.exe");
        var state = new WizardState { Source = setup };
        var broken = new FakeBackend(_temp) { Kind = WizardInputKind.Installer, InstallFails = true };
        var first = Make(broken).Wizard.Run(new WizardRequest { Source = setup }, state, broken.Work);
        Assert.False(first.Success);
        Assert.Equal(StageState.Skipped, state.StageOf(WizardStage.Build).State);
        Assert.DoesNotContain("DeleteFolder", broken.Calls);

        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.Installer };
        var second = Make(backend).Wizard.Run(new WizardRequest { Source = setup }, state, backend.Work);

        Assert.True(second.Success, second.Summary);
        Assert.NotNull(second.PackageFolder);
        Assert.Contains("BuildFromSnapshot", backend.Calls);
        Assert.Contains("Verify", backend.Calls);
        Assert.Contains("Drill", backend.Calls);
    }

    [Fact]
    public void Resume_after_crash_mid_drill_repeats_verify_and_drill()
    {
        var exe = MakeFile("app.exe");
        var state = new WizardState { Source = exe, Name = "App", PackageFolder = Path.Combine(_temp, "Programs", "App") };
        foreach (var stage in Enum.GetValues<WizardStage>().Where(s => s < WizardStage.Drill))
        {
            state.StageOf(stage).State = StageState.Done;
        }

        state.StageOf(WizardStage.Drill).State = StageState.Running;
        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.InstalledExe, ExistingPackage = true };

        var report = Make(backend).Wizard.Run(new WizardRequest { Source = exe }, state, backend.Work);

        Assert.True(report.Success, report.Summary);
        Assert.True(report.DrillPassed);
        Assert.DoesNotContain("BuildFromFolder", backend.Calls);
    }

    [Fact]
    public void Busy_folders_are_closed_before_moving()
    {
        var exe = MakeFile("app.exe");
        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.InstalledExe, BusyRounds = 1 };
        var (wizard, host) = Make(backend);

        var report = wizard.Run(new WizardRequest { Source = exe, SkipFirstRun = true });

        Assert.True(report.Success, report.Summary);
        Assert.Contains(host.Asked, p => p.Kind == PromptKind.BusyFolders);
        var close = backend.Calls.LastIndexOf("CloseProcesses");
        Assert.True(close >= 0 && close < backend.Calls.IndexOf("BuildFromFolder"));
    }

    [Fact]
    public void Failed_drill_is_a_warning_with_todo_not_a_crash()
    {
        var exe = MakeFile("app.exe");
        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.InstalledExe, DrillOk = false };
        var (wizard, _) = Make(backend);

        var report = wizard.Run(new WizardRequest { Source = exe });

        Assert.False(report.Success);
        Assert.Equal(StageState.Warning, StateOf(report, WizardStage.Drill));
        Assert.Contains(report.OperatorTodo, t => t.Contains("Репетиция"));
        Assert.NotNull(report.PackageFolder);
    }

    [Fact]
    public void Already_packaged_program_is_verified_not_rebuilt()
    {
        var exe = MakeFile("ubisoft.exe");
        var package = Path.Combine(_temp, "Programs", "Ubisoft");
        var backend = new FakeBackend(_temp) { Kind = WizardInputKind.InstalledExe, AlreadyPackaged = package, ExistingPackage = true };
        var (wizard, host) = Make(backend);

        var report = wizard.Run(new WizardRequest { Source = exe });

        Assert.True(report.Success, report.Summary);
        Assert.Equal(package, report.PackageFolder);
        Assert.Equal(StageState.Skipped, StateOf(report, WizardStage.Build));
        Assert.Equal(StageState.Skipped, StateOf(report, WizardStage.FirstRun));
        Assert.DoesNotContain("BuildFromFolder", backend.Calls);
        Assert.Contains("Verify", backend.Calls);
        Assert.Contains("Drill", backend.Calls);
        Assert.DoesNotContain(host.Asked, p => p.Kind == PromptKind.ConfirmVerdict);
    }

    [Theory]
    [InlineData("SteamSetup.exe", "Steam")]
    [InlineData("EpicInstaller-15.17.1.msi", "Epic")]
    [InlineData("DiscordSetup.exe", "Discord")]
    [InlineData("vkplay_setup_x64.exe", "vkplay")]
    [InlineData("Battle.net-Setup.exe", "Battle.net")]
    [InlineData("RockstarGamesLauncher.exe", "RockstarGamesLauncher")]
    public void Name_from_installer_file(string file, string expected)
    {
        Assert.Equal(expected, PortWizard.GuessName(Path.Combine(@"C:\Downloads", file)));
    }

    [Fact]
    public void Installer_family_by_signature()
    {
        Assert.Equal(InstallerFamily.Inno, WizardBackend.DetectFamily(Encoding.ASCII.GetBytes("MZ....Inno Setup Setup Data (6.2.0)"), []));
        Assert.Equal(InstallerFamily.Nsis, WizardBackend.DetectFamily([], Encoding.ASCII.GetBytes("..NullsoftInst..")));
        Assert.Equal(InstallerFamily.Unknown, WizardBackend.DetectFamily(Encoding.ASCII.GetBytes("MZ plain program"), []));
        Assert.True(WizardBackend.LooksLikeInstaller("SteamSetup.exe"));
        Assert.False(WizardBackend.LooksLikeInstaller("steam.exe Steam Client Bootstrapper".Replace("Bootstrapper", "Client")));
    }

    // ---------- подделки ----------

    private sealed class FakeHost(string[] answers) : IWizardHost
    {
        private readonly Queue<string> _answers = new(answers);
        public List<WizardPrompt> Asked { get; } = [];
        public List<WizardEvent> Events { get; } = [];

        public void Report(WizardEvent e) => Events.Add(e);
        public void Log(string line) { }

        public string Ask(WizardPrompt prompt)
        {
            Asked.Add(prompt);
            return _answers.Count > 0 && prompt.Actions.Any(a => a.Id == _answers.Peek()) ? _answers.Dequeue() : prompt.DefaultAction;
        }
    }

    private sealed class FakeBackend(string temp) : IWizardBackend
    {
        public List<string> Calls { get; } = [];
        public WizardInputKind Kind { get; init; }
        public InstallerFamily Family { get; init; }
        public LauncherVerdict? Verdict { get; init; }
        public bool Admin { get; init; } = true;
        public bool BuildThrows { get; init; }
        public bool InstallFails { get; init; }
        public bool PackageAfterFailure { get; init; }
        public bool ExistingPackage { get; init; }
        public bool DrillOk { get; init; } = true;
        public int BusyRounds { get; set; }
        public string Work => Path.Combine(temp, "work");
        private bool _built;

        public bool IsAdmin() => Admin;
        public string? FindGamesDisk() => temp;
        public long FreeBytes(string root) => 100L * 1024 * 1024 * 1024;
        public string WorkFolder(string gamesDisk, string key) { Directory.CreateDirectory(Work); return Work; }

        public (WizardInputKind Kind, InstallerFamily Family, string? ProductName) Classify(string path) => (Kind, Family, null);
        public string Download(string url, string nameHint, string folder, Action<string> log) => throw new NotSupportedException();
        public string MainFolderFor(string exeOrFolder) => Path.Combine(temp, "App");
        public string? FindMainExe(string mainFolder, string name)
        {
            Calls.Add("FindMainExe");
            var exe = Path.Combine(temp, "app.exe");
            File.WriteAllText(exe, "x");
            return exe;
        }
        public LauncherVerdict? Decide(string name, string? folder, InImageAnswer inImage) => Verdict;

        public void CaptureSnapshots(string fsPath, string regPath, Action<string> log)
        {
            Calls.Add("CaptureSnapshots");
            Directory.CreateDirectory(Path.GetDirectoryName(fsPath)!);
            File.WriteAllText(fsPath, "{}");
        }

        public IInstallerRun StartInstaller(string path, InstallerFamily family, bool silent, Action<string> log)
        {
            Calls.Add("StartInstaller");
            return new FakeRun();
        }

        public (string MainFolder, IReadOnlyList<string> NewFolders)? FindInstalled(string fsSnapshotPath, string nameHint, Action<string> log)
        {
            Calls.Add("FindInstalled");
            if (InstallFails)
            {
                return null;
            }

            return (Path.Combine(temp, "CoolApp"), [Path.Combine(temp, "CoolApp")]);
        }

        public IReadOnlyList<string> BusyProcesses(IReadOnlyCollection<string> folders)
        {
            if (BusyRounds > 0)
            {
                return ["app.exe"];
            }

            return [];
        }

        public int CloseProcesses(IReadOnlyCollection<string> folders, Action<string> log)
        {
            Calls.Add("CloseProcesses");
            if (BusyRounds > 0)
            {
                BusyRounds--;
            }

            return 0;
        }

        public IDisposable? StartProgram(string exe, Action<string> log) { Calls.Add("StartProgram"); return null; }

        public bool PackageExists(string folder) => ExistingPackage || _built || (PackageAfterFailure && Calls.Contains("BuildFromFolder"));
        public bool FolderHasForeignData(string folder) => false;
        public string? ExistingPackageFor(string folder) => AlreadyPackaged;
        public string? AlreadyPackaged { get; init; }

        public PackageBuildResult BuildFromSnapshot(string fsSnapshotPath, string name, string destination, string mainFolder, Action<string> log)
        {
            Calls.Add("BuildFromSnapshot");
            return Built(destination);
        }

        public PackageBuildResult BuildFromFolder(string mainFolder, string name, string destination, Action<string> log)
        {
            Calls.Add("BuildFromFolder");
            if (BuildThrows)
            {
                throw new IOException("файл занят");
            }

            return Built(destination);
        }

        private PackageBuildResult Built(string destination)
        {
            _built = true;
            return new PackageBuildResult(destination, Path.Combine(destination, ".portable", "manifest.json"), new AppProfile());
        }

        public bool ReapplyPackage(string packageFolder, Action<string> log) { Calls.Add("ReapplyPackage"); return true; }
        public IReadOnlyList<MovedFolder> MovedFolders(string packageFolder) => [new(@"C:\Program Files\App", packageFolder + @"\Data\Program Files\App", 1024)];

        public PackageVerificationReport Verify(string packageFolder)
        {
            Calls.Add("Verify");
            return new PackageVerificationReport(packageFolder, null, "Test", true, []);
        }

        public int AdoptOrphans(string packageFolder, Action<string> log) => 0;

        public (DrillResult Result, string? Screenshot) Drill(string packageFolder, string? regSnapshotPath, Action<string> log)
        {
            Calls.Add("Drill");
            return (new DrillResult(DrillOk, [new DrillCheck("Запуск", DrillOk, "окно живо")], 1, 1), null);
        }

        public void SaveJson<T>(string path, T value) { }
        public T? LoadJson<T>(string path) where T : class => null;
        public void KeepRegSnapshot(string regSnapshotPath, string packageFolder) { }
        public void DeleteFolder(string folder) => Calls.Add("DeleteFolder");
    }

    private sealed class FakeRun : IInstallerRun
    {
        public bool WaitForExit(TimeSpan timeout) => true;
        public int? ExitCode => 0;
        public IReadOnlyList<string> LeftoverExes => [];
        public void Dispose() { }
    }
}

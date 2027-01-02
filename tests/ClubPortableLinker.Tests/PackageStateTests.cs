using System.Diagnostics;
using System.IO.Compression;
using System.Security.Principal;
using System.Text;
using ClubPortableLinker;
using Microsoft.Win32;

namespace ClubPortableLinker.Tests;

// Настройки из реестра возвращаются в пакет, новый ПК спрашивают прежде, чем отложить стоявшую там
// программу, и Remove.bat возвращает как было. Батники запускаются по-настоящему.
public sealed class PackageStateTests : IDisposable
{
    private readonly string _tag = "CplState" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _root;
    private readonly string _machine;
    private readonly string _user;
    private readonly AppProfile _profile;

    private string UserKey => @"Software\" + _tag;
    private string MachineKey => @"SOFTWARE\" + _tag;
    private string Id => PackageRegistrySettings.PackageId(_profile);
    private string RunBat => Path.Combine(_root, "Run.bat");

    public PackageStateTests()
    {
        _root = Directory.CreateTempSubdirectory("cpl-state-").FullName;
        _machine = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), _tag);
        _user = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), _tag);
        var registry = Directory.CreateDirectory(Path.Combine(_root, ConfigStore.PortableDirectoryName, "Registry")).FullName;
        File.WriteAllText(Path.Combine(registry, "user.reg"), $"Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\{UserKey}]\r\n\"Volume\"=\"1\"\r\n", Encoding.Unicode);
        File.WriteAllText(Path.Combine(registry, "machine.reg"), $"Windows Registry Editor Version 5.00\r\n\r\n[HKEY_LOCAL_MACHINE\\{MachineKey}]\r\n\"Place\"=\"package\"\r\n", Encoding.Unicode);
        _profile = new AppProfile
        {
            Name = "StateTest",
            PortableRoot = _root,
            KeepBackups = false,
            RegistryFiles = [@"{portableRoot}\.portable\Registry\user.reg", @"{portableRoot}\.portable\Registry\machine.reg"],
            Links =
            [
                new LinkRule { Name = "machine", Source = _machine, Target = PackageLayout.TargetToken(_machine) },
                new LinkRule { Name = "user", Source = _user, Target = PackageLayout.TargetToken(_user) }
            ],
            Batches = [new BatchRule { Name = "StateTest", Path = @"{portableRoot}\Run.bat", TargetExe = Path.Combine(Environment.SystemDirectory, "hostname.exe") }]
        };
        foreach (var folder in new[] { _machine, _user })
        {
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(PackageLayout.TargetFor(_root, folder)).FullName, "from.txt"), "package");
        }

        PortableEngine.WriteBatch(_profile, _profile.Batches[0], apply: true, _ => { });
    }

    public void Dispose()
    {
        foreach (var folder in new[] { _machine, _user })
        {
            foreach (var path in Directory.GetDirectories(Path.GetDirectoryName(folder)!, _tag + "*"))
            {
                Directory.Delete(path, recursive: !IsLink(path));
            }
        }

        Registry.CurrentUser.DeleteSubKeyTree(UserKey, false);
        Registry.CurrentUser.DeleteSubKeyTree(PackageUndo.UndoKey + "\\" + Id, false);
        using (var marks = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\ClubPortableLinker\Settings", true)) marks?.DeleteValue(Id, false);
        if (IsAdmin())
        {
            Registry.LocalMachine.DeleteSubKeyTree(MachineKey, false);
            Registry.LocalMachine.DeleteSubKeyTree(PackageUndo.UndoKey + "\\" + Id, false);
            using var up = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ClubPortableLinker\Up", true);
            up?.DeleteValue(PortableEngine.UpMarkName(_profile, _profile.Batches[0]), false);
        }

        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Settings_changed_on_this_pc_survive_the_next_start_and_a_rollback()
    {
        if (!IsAdmin()) return;
        Start();
        Assert.Equal("1", Volume);

        Volume = "5";
        Start();
        Assert.Equal("5", Volume);

        Volume = "7";
        Run("Stop.bat");
        // C: откатился: ни веток, ни метки.
        Registry.CurrentUser.DeleteSubKeyTree(UserKey);
        using (var marks = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\ClubPortableLinker\Settings", true)!) marks.DeleteValue(Id);
        // Чистый ПК не должен затереть сохранённое своей пустотой.
        PackageRegistrySettings.Save(RunBat);
        Start();
        Assert.Equal("7", Volume);
    }

    private void Forget()
    {
        using var marks = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\ClubPortableLinker\Settings", true)!;
        marks.DeleteValue(Id, false);
    }

    private string Saved => Path.Combine(PackageRegistrySettings.Folder(_root), PackageRegistrySettings.FileFor($"HKEY_CURRENT_USER\\{UserKey}"));

    [Fact]
    public void Apply_keeps_the_settings_changed_after_the_build()
    {
        if (!IsAdmin()) return;
        Start();
        Volume = "5";

        var result = PortableEngine.Execute(_profile, new ExecutionOptions(true, OperationMode.Registry), _ => { });

        Assert.True(result.Success);
        Assert.Equal("5", Volume);
        Start();
        Assert.Equal("5", Volume);
    }

    [Fact]
    public void Settings_that_did_not_come_back_are_not_replaced_by_the_build_ones()
    {
        if (!IsAdmin()) return;
        Start();
        // Такой текст :settings_import принимает за чужую ветку и не импортирует.
        Volume = "see HKEY_LOCAL_MACHINE";
        Start();
        Assert.Equal("1", Volume);
        Start();
        Assert.Contains("see HKEY_LOCAL_MACHINE", File.ReadAllText(Saved));
    }

    [Theory]
    [InlineData("a\r\nb")]
    [InlineData("a\nb")]
    [InlineData("say \"hi\"\nb")]
    [InlineData("C:\\dir\\\nb")]
    [InlineData("\r\nпервая пустая, \"кавычки\" и C:\\путь\\")]
    [InlineData("a\r\n[HKEY_LOCAL_MACHINE]\r\n")]
    public void Multiline_setting_survives_restarts(string value)
    {
        if (!IsAdmin()) return;
        Start();
        Volume = value;
        Start();
        Assert.Equal(value, Volume);
        Start();
        Assert.Equal(value, Volume);
    }

    [Fact]
    public void Settings_that_cannot_be_saved_stay_in_the_registry()
    {
        if (!IsAdmin()) return;
        Start();
        Volume = "5";
        var blocked = Directory.CreateDirectory(Path.ChangeExtension(Saved, ".new"));
        File.WriteAllText(Path.Combine(blocked.FullName, "x"), "");
        Assert.False(PackageRegistrySettings.Save(RunBat));

        Start();
        Assert.Equal("5", Volume);
        Assert.Equal("package", Place);
        Assert.False(PortableEngine.Execute(_profile, new ExecutionOptions(true, OperationMode.Registry), _ => { }).Success);
        Assert.Equal("5", Volume);

        blocked.Delete(recursive: true);
        Start();
        Assert.Equal("5", Volume);
        Assert.Contains("\"5\"", File.ReadAllText(Saved));
    }

    [Fact]
    public void Refreshing_reg_on_a_pc_the_package_never_ran_on_keeps_the_good_copy()
    {
        if (!IsAdmin()) return;
        Start();
        Volume = "5";
        PackageRegistrySettings.Save(RunBat);
        Forget();
        Volume = "fresh";
        var reg = Path.Combine(_root, ConfigStore.PortableDirectoryName, "Registry", "user.reg");

        RegistryGameCollector.RefreshExistingRegistryFiles(_profile, _ => { });

        Assert.Contains("\"1\"", File.ReadAllText(reg));
        Assert.Contains("\"5\"", File.ReadAllText(Saved));

        // Пакет здесь запускали: снимаем свежее, прежний .reg уходит в карантин.
        Start();
        Volume = "7";
        RegistryGameCollector.RefreshExistingRegistryFiles(_profile, _ => { });
        Assert.Contains("\"7\"", File.ReadAllText(reg));
        Assert.False(File.Exists(Saved));
        Assert.Contains(Directory.GetFiles(Path.Combine(_root, ConfigStore.PortableDirectoryName, PackageCleaner.QuarantineFolderName), "user.reg*", SearchOption.AllDirectories),
            f => File.ReadAllText(f).Contains("\"1\""));
    }

    [Fact]
    public void Machine_mark_belongs_to_this_copy_and_remove_bat_clears_every_version()
    {
        if (!IsAdmin()) return;
        Start();
        var name = PortableEngine.UpMarkName(_profile, _profile.Batches[0]);
        using var up = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ClubPortableLinker\Up", true)!;
        Assert.Equal(_root + @"\.", up.GetValue(name));
        up.SetValue(name + "-app-1.0", _root + @"\.");

        var (code, output) = Run(PackageUndo.RemoveBat);

        Assert.True(code == 0, output);
        Assert.DoesNotContain(up.GetValueNames(), n => n.StartsWith(name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Game_folder_found_on_the_package_disk_gets_its_new_letter()
    {
        if (!IsAdmin()) return;
        var game = Directory.CreateDirectory(Path.Combine(_root, "Lib", "Far Cry's (2)")).FullName;
        File.WriteAllText(Path.Combine(game, "game.exe"), "");
        var old = "Q" + game[1..];
        static string Esc(string path) => path.Replace("\\", "\\\\");
        var games = Directory.CreateDirectory(Path.Combine(_root, ConfigStore.PortableDirectoryName, "Registry", "Games")).FullName;
        File.WriteAllText(Path.Combine(games, "g.reg"),
            $"Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\{UserKey}Game]\r\n\"InstallDir\"=\"{Esc(old)}\"\r\n\"Slash\"=\"{old.Replace('\\', '/')}/\"\r\n"
            + $"\"Next\"=\"{Esc(old)} 5\"\r\n\"Gone\"=\"Q:\\\\Games\\\\Gone\"\r\n", Encoding.Unicode);
        _profile.Games.Add(new GameModule { Name = "Far Cry", RegistryFiles = [@"{portableRoot}\.portable\Registry\Games\g.reg"] });
        PortableEngine.WriteBatch(_profile, _profile.Batches[0], apply: true, _ => { });
        try
        {
            Start();
            using var key = Registry.CurrentUser.OpenSubKey(UserKey + "Game")!;
            Assert.Equal(game, (string)key.GetValue("InstallDir")!, ignoreCase: true);
            Assert.Equal(game.Replace('\\', '/') + "/", (string)key.GetValue("Slash")!, ignoreCase: true);
            Assert.Equal(old + " 5", key.GetValue("Next"));
            Assert.Equal(@"Q:\Games\Gone", key.GetValue("Gone"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(UserKey + "Game", false);
        }
    }

    [Fact]
    public void Saved_settings_with_a_foreign_branch_are_not_imported()
    {
        if (!IsAdmin()) return;
        Start();
        Volume = "5";
        PackageRegistrySettings.Save(RunBat);
        var saved = Assert.Single(PackageRegistrySettings.Files(_profile));
        foreach (var foreign in new[]
                 {
                     $"[HKEY_LOCAL_MACHINE\\{MachineKey}]\r\n\"Place\"=\"evil\"",
                     $"[HKEY_CURRENT_USER\\{UserKey}Evil]\r\n\"a\"=\"1\"",
                     $"[-HKEY_CURRENT_USER\\{UserKey}]"
                 })
        {
            Registry.CurrentUser.DeleteSubKeyTree(UserKey, false);
            using (var marks = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\ClubPortableLinker\Settings", true)!) marks.DeleteValue(Id, false);
            File.WriteAllText(saved, $"Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\{UserKey}]\r\n\"Volume\"=\"5\"\r\n\r\n{foreign}\r\n", Encoding.Unicode);

            Start();

            Assert.Equal("1", Volume);
            Assert.Equal("package", Place);
            Assert.Null(Registry.CurrentUser.OpenSubKey(UserKey + "Evil"));
            Assert.Contains("настройки", File.ReadAllText(Path.Combine(_root, ConfigStore.PortableDirectoryName, "Logs", PackageLayout.RunLogName)));
        }
    }

    [Fact]
    public void Paths_of_another_windows_user_are_moved_to_this_one()
    {
        if (!IsAdmin()) return;
        Start();
        Volume = @"C:\Users\Somebody Else\Music";
        PackageRegistrySettings.Save(RunBat);
        File.WriteAllText(Path.Combine(PackageRegistrySettings.Folder(_root), PackageRegistrySettings.UserFile), "\"C:\\Users\\Somebody Else\"\r\n");
        Registry.CurrentUser.DeleteSubKeyTree(UserKey);
        using (var marks = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\ClubPortableLinker\Settings", true)!) marks.DeleteValue(Id);

        Start();

        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + @"\Music", Volume);
    }

    [Fact]
    public void New_pc_with_its_own_copy_is_asked_and_remove_bat_puts_everything_back()
    {
        if (!IsAdmin()) return;
        foreach (var folder in new[] { _machine, _user })
        {
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(folder).FullName, "from.txt"), "own");
        }

        Volume = "own";
        using (var key = Registry.LocalMachine.CreateSubKey(MachineKey)) key.SetValue("Place", "own");

        // Enter — ничего не тронуто.
        var (code, output) = Run("Run.bat", input: "\r\n");
        Assert.True(code == 1, output);
        Assert.Contains(_user, output);
        Assert.Equal("own", From(_machine));
        Assert.False(IsLink(_user));
        Assert.Equal("own", Volume);

        // 1 — подключился пакет, прежнее отложено.
        (code, output) = Run("Run.bat", input: "1\r\n");
        Assert.True(code == 0, output);
        Assert.True(IsLink(_machine) && IsLink(_user), output);
        Assert.Equal("package", From(_machine));
        Assert.Equal("package", Place);

        // Второй раз не спрашивает.
        (code, output) = Run("Run.bat", input: "");
        Assert.True(code == 0, output);

        (code, output) = Run(PackageUndo.RemoveBat);
        Assert.True(code == 0, output);
        Assert.False(IsLink(_machine) || IsLink(_user), output);
        Assert.Equal("own", From(_machine));
        Assert.Equal("own", From(_user));
        Assert.Equal("own", Volume);
        Assert.Equal("own", Place);
        Assert.Null(Registry.LocalMachine.OpenSubKey(PackageUndo.UndoKey + "\\" + Id));
        Assert.Null(Registry.CurrentUser.OpenSubKey(PackageUndo.UndoKey + "\\" + Id));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(_user)!, _tag + ".bak*"));
        // Данные пакета целы.
        Assert.Equal("package", From(PackageLayout.TargetFor(_root, _machine)));
    }

    [Fact]
    public void Remove_bat_deletes_only_what_the_package_brought()
    {
        if (!IsAdmin()) return;
        var (code, output) = Run("Run.bat", input: "");
        Assert.True(code == 0, output);
        Assert.Equal("package", Place);

        (code, output) = Run(PackageUndo.RemoveBat);

        Assert.True(code == 0, output);
        Assert.False(Directory.Exists(_machine) || Directory.Exists(_user), output);
        Assert.Null(Volume);
        Assert.Null(Place);
        Assert.Equal("package", From(PackageLayout.TargetFor(_root, _user)));
    }

    [Fact]
    public void Undo_script_does_not_break_the_integrity_of_a_sealed_package()
    {
        ConfigStore.SavePackage(_root, new PortableConfig { Profiles = [_profile] });
        PackageIntegrity.Write(_root, _ => { });
        File.Delete(Path.Combine(_root, ConfigStore.PortableDirectoryName, PackageUndo.ScriptName));
        PackageIntegrity.Write(_root, _ => { });

        PortableEngine.WriteBatch(_profile, _profile.Batches[0], apply: true, _ => { });

        Assert.Empty(PackageIntegrity.Verify(_root, _ => { }));
    }

    [Fact]
    public void Settings_of_games_and_of_windows_are_never_saved()
    {
        Assert.Equal([$"HKEY_CURRENT_USER\\{UserKey}"], PackageRegistrySettings.Branches(_profile));
        _profile.Games.Add(new GameModule { Name = "Game", RegistryFiles = [@"{portableRoot}\.portable\Registry\user.reg"] });
        Assert.Empty(PackageRegistrySettings.Branches(_profile));
    }

    [Fact]
    public void Zip_without_login_leaves_the_session_at_home_and_stays_intact()
    {
        var data = PackageLayout.TargetFor(_root, _user);
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(data, "Local Storage")).FullName, "000003.log"), "session");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(data, "Network")).FullName, "Cookies"), "cookies");
        Directory.CreateDirectory(Path.Combine(data, "Empty"));
        Directory.CreateDirectory(Path.Combine(_root, "Data", PackageUndo.KnownFolder));
        File.WriteAllText(Path.Combine(_root, "Data", PackageUndo.KnownFolder, "MYPC"), "");
        var reg = Path.Combine(_root, ConfigStore.PortableDirectoryName, "Registry", "user.reg");
        File.WriteAllText(reg, $"Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\{UserKey}]\r\n\"AccessToken\"=hex:01,02,\\\r\n  03,04\r\n\"Volume\"=\"1\"\r\n", Encoding.Unicode);
        ConfigStore.SavePackage(_root, new PortableConfig { Profiles = [_profile] });
        PackageIntegrity.Write(_root, _ => { });
        Assert.True(PackageLogin.Find(_root).Any);

        var output = Directory.CreateTempSubdirectory("cpl-state-zip-").FullName;
        try
        {
            PackageArchiver.CreateZip(_root, Path.Combine(output, "full.zip"), _ => { });
            PackageArchiver.CreateZip(_root, Path.Combine(output, "clean.zip"), _ => { }, withoutLogin: true);
            using (var full = ZipFile.OpenRead(Path.Combine(output, "full.zip")))
            {
                Assert.Contains(full.Entries, e => e.Name == "Cookies");
                Assert.DoesNotContain(full.Entries, e => e.Name == "MYPC");
            }

            ZipFile.ExtractToDirectory(Path.Combine(output, "clean.zip"), output);
            var copy = Path.Combine(output, Path.GetFileName(_root));
            var copied = PackageLayout.TargetFor(copy, _user);
            Assert.True(Directory.Exists(Path.Combine(copied, "Empty")));
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(copied, "Local Storage")));
            Assert.False(File.Exists(Path.Combine(copied, "Network", "Cookies")));
            Assert.Equal("package", From(copied));
            var text = File.ReadAllText(Path.Combine(copy, ConfigStore.PortableDirectoryName, "Registry", "user.reg"));
            Assert.DoesNotContain("AccessToken", text);
            Assert.DoesNotContain("03,04", text);
            Assert.Contains("\"Volume\"=\"1\"", text);
            Assert.Empty(PackageIntegrity.Verify(copy, _ => { }));
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    [Theory]
    [InlineData("VCRUNTIME140_1.dll", "Visual C++ 2015-2022")]
    [InlineData("msvcr120.dll", "Visual C++ 2013")]
    [InlineData("d3dx9_43.dll", "DirectX End-User Runtime")]
    [InlineData("mfc42.dll", null)]
    [InlineData("msvcr90.dll", null)]
    [InlineData("xaudio2_9.dll", null)]
    public void Only_runtimes_missing_from_a_clean_windows_are_named(string dll, string? name) =>
        Assert.Equal(name, RuntimeNeeds.KnownDll(dll)?.Name);

    [Fact]
    public void Run_bat_names_the_missing_runtime_once_and_keeps_going()
    {
        var script = new StringBuilder("@echo off\r\nset \"PROCESSOR_ARCHITEW6432=\"\r\ncall :runtime\r\necho дальше\r\nexit /b 0\r\n:fail\r\necho FAIL %~1 %~2\r\nexit /b 0\r\n");
        RuntimeNeeds.AppendRoutine(script,
        [
            new("kernel32.dll", true, "есть", "x"),
            new("cpl-none1.dll", true, "Visual C++ 2015-2022 x64", "https://aka.ms/vs/17/release/vc_redist.x64.exe"),
            new("cpl-none2.dll", true, "Visual C++ 2015-2022 x64", "https://aka.ms/vs/17/release/vc_redist.x64.exe")
        ]);
        File.WriteAllText(Path.Combine(_root, "runtime.bat"), "@chcp 65001 >nul\r\n" + script);

        var (_, output) = Run("runtime.bat");

        Assert.Single(output.Split('\n'), l => l.StartsWith("FAIL", StringComparison.Ordinal));
        Assert.Contains("vc_redist.x64.exe", output);
        Assert.Contains("дальше", output);
    }

    private string? Volume
    {
        get { using var key = Registry.CurrentUser.OpenSubKey(UserKey); return key?.GetValue("Volume") as string; }
        set { using var key = Registry.CurrentUser.CreateSubKey(UserKey); key.SetValue("Volume", value!); }
    }

    private string? Place
    {
        get { using var key = Registry.LocalMachine.OpenSubKey(MachineKey); return key?.GetValue("Place") as string; }
    }

    private static string From(string folder) => File.ReadAllText(Path.Combine(folder, "from.txt"));

    private void Start()
    {
        var (code, output) = Run("Run.bat");
        Assert.True(code == 0, output);
    }

    // input — отвечает человек: без CPL_NOPAUSE, ответ приходит с клавиатуры.
    private (int Code, string Output) Run(string file, string? input = null)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{Path.Combine(_root, file)}\"\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = input is not null,
            StandardOutputEncoding = Encoding.UTF8
        };
        psi.Environment.Remove("CPL_NOPAUSE");
        if (input is null)
        {
            psi.Environment["CPL_NOPAUSE"] = "1";
        }

        using var process = Process.Start(psi)!;
        if (input is not null)
        {
            process.StandardInput.Write(input);
            process.StandardInput.Close();
        }

        var output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(120_000));
        return (process.ExitCode, output);
    }

    private static bool IsLink(string path) =>
        Directory.Exists(path) && new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static bool IsAdmin() =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
}

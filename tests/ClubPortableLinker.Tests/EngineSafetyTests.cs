using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using ClubPortableLinker;
using Microsoft.Win32;

namespace ClubPortableLinker.Tests;

// Полная проверка 22.12: сценарии, где движок терял данные, снимал чужое или верил тому, чему нельзя.
public class RestoreSafetyTests : IDisposable
{
    // Не %TEMP%: он в AppData, а движок отказывается ставить там ссылки, если тесты запущены
    // из упакованного (MSIX) приложения. И не рабочий стол: личные папки линковать запрещено.
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "cpl-restore-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly List<string> _log = [];

    private string Source => Path.Combine(_root, "win", "App");
    private string Package => Path.Combine(_root, "pkg");
    private string Target => Path.Combine(Package, "Data", "App");

    private AppProfile Profile()
    {
        Directory.CreateDirectory(Path.Combine(Package, ConfigStore.PortableDirectoryName));
        Directory.CreateDirectory(Path.GetDirectoryName(Source)!);
        return new AppProfile
        {
            Name = "App",
            PortableRoot = Package,
            ConfigDirectory = Package,
            Links = [new LinkRule { Name = "App", Source = Source, Target = Target }]
        };
    }

    private static void Put(string folder, string name, string text, int daysOld = 0)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, name);
        File.WriteAllText(file, text);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-daysOld));
    }

    internal static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        _ = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    private static bool IsLink(string path) => (new DirectoryInfo(path).Attributes & FileAttributes.ReparsePoint) != 0
                                               && (int)new DirectoryInfo(path).Attributes != -1;

    [Fact]
    public void Normal_restore_returns_data_and_removes_the_link()
    {
        var profile = Profile();
        Put(Target, "save.dat", "x");
        Junction(Source, Target);

        Assert.True(PortableEngine.Restore(profile, apply: true, _log.Add).Success);

        Assert.False(IsLink(Source));
        Assert.Equal("x", File.ReadAllText(Path.Combine(Source, "save.dat")));
    }

    // Откат оборвался: ссылка снята, часть файлов уже на C:, остаток в пакете. Раньше повтор
    // говорил «пропуск», «Откат завершён, папку пакета можно удалить» — и остаток удаляли.
    [Fact]
    public void Interrupted_restore_is_finished_on_the_second_run()
    {
        var profile = Profile();
        Put(Source, "moved.dat", "moved");
        Put(Source, "settings.ini", "fresh");
        Put(Target, "left.dat", "left");
        Put(Target, "settings.ini", "stale", daysOld: 5);
        PackageHistory.Append(profile, HistoryOperations.RestoreMoveStarted, Source, Target);

        Assert.True(PortableEngine.Restore(profile, apply: true, _log.Add).Success, string.Join("\n", _log));

        Assert.Equal("moved", File.ReadAllText(Path.Combine(Source, "moved.dat")));
        Assert.Equal("left", File.ReadAllText(Path.Combine(Source, "left.dat")));
        Assert.Equal("fresh", File.ReadAllText(Path.Combine(Source, "settings.ini")));
        var aside = Directory.GetFiles(Path.Combine(Package, "_Replaced"), "settings.ini", SearchOption.AllDirectories);
        Assert.Equal("stale", File.ReadAllText(Assert.Single(aside)));
    }

    // Более старый файл с C: уступает пакетному, но не исчезает.
    [Fact]
    public void Interrupted_restore_keeps_the_losing_windows_copy()
    {
        var profile = Profile();
        Put(Source, "a.ini", "old windows", daysOld: 5);
        Put(Target, "a.ini", "package");
        PackageHistory.Append(profile, HistoryOperations.RestoreMoveStarted, Source, Target);

        Assert.True(PortableEngine.Restore(profile, apply: true, _log.Add).Success, string.Join("\n", _log));

        Assert.Equal("package", File.ReadAllText(Path.Combine(Source, "a.ini")));
        var aside = Assert.Single(Directory.GetFiles(Path.Combine(Package, "_Replaced"), "a.ini", SearchOption.AllDirectories));
        Assert.Equal("old windows", File.ReadAllText(aside));
    }

    // Ссылку сняли, но перенос не начинался, а потом программу поставили заново.
    [Fact]
    public void Removed_link_alone_does_not_merge_into_a_fresh_install()
    {
        var profile = Profile();
        Put(Source, "a.dat", "fresh install", daysOld: 5);
        Put(Target, "a.dat", "package");
        PackageHistory.Append(profile, HistoryOperations.LinkRemoved, Source, Target);

        Assert.False(PortableEngine.Restore(profile, apply: true, _log.Add).Success);
        Assert.Equal("fresh install", File.ReadAllText(Path.Combine(Source, "a.dat")));
    }

    [Fact]
    public void Link_into_another_folder_of_the_same_package_is_not_success()
    {
        var profile = Profile();
        var legacy = Path.Combine(Package, "ProgramFiles", "App");
        Put(legacy, "a.dat", "live");
        Junction(Source, legacy);

        Assert.False(PortableEngine.Restore(profile, apply: true, _log.Add).Success);
        Assert.DoesNotContain(_log, l => l.Contains("можно удалить"));
        Assert.Equal("live", File.ReadAllText(Path.Combine(Source, "a.dat")));
    }

    [Fact]
    public void Reinstalled_program_is_not_overwritten_and_package_is_not_called_deletable()
    {
        var profile = Profile();
        Put(Source, "a.dat", "reinstalled");
        Put(Target, "a.dat", "package");

        var result = PortableEngine.Restore(profile, apply: true, _log.Add);

        Assert.False(result.Success);
        Assert.DoesNotContain(_log, l => l.Contains("можно удалить"));
        Assert.Equal("reinstalled", File.ReadAllText(Path.Combine(Source, "a.dat")));
        Assert.Equal("package", File.ReadAllText(Path.Combine(Target, "a.dat")));
    }

    [Fact]
    public void Link_of_another_package_is_left_alone()
    {
        var profile = Profile();
        Put(Target, "a.dat", "ours");
        var other = Path.Combine(_root, "other");
        Put(Path.Combine(other, ".portable"), "manifest.json", "{}");
        Put(Path.Combine(other, "Data", "App"), "b.dat", "theirs");
        Junction(Source, Path.Combine(other, "Data", "App"));

        Assert.False(PortableEngine.Restore(profile, apply: true, _log.Add).Success);

        Assert.True(IsLink(Source));
        Assert.Equal("theirs", File.ReadAllText(Path.Combine(Source, "b.dat")));
        Assert.Equal("ours", File.ReadAllText(Path.Combine(Target, "a.dat")));
    }

    [Fact]
    public void Dangling_garbage_link_does_not_block_restore()
    {
        var profile = Profile();
        Put(Target, "a.dat", "ours");
        var gone = Path.Combine(_root, "gone");
        Directory.CreateDirectory(gone);
        Junction(Source, gone);
        Directory.Delete(gone);

        Assert.True(PortableEngine.Restore(profile, apply: true, _log.Add).Success, string.Join("\n", _log));
        Assert.Equal("ours", File.ReadAllText(Path.Combine(Source, "a.dat")));
    }

    [Fact]
    public void Running_program_stops_restore_before_the_link_is_removed()
    {
        var profile = Profile();
        Directory.CreateDirectory(Target);
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Path.Combine(Target, "cplholder.exe"));
        Junction(Source, Target);
        using var holder = Process.Start(new ProcessStartInfo(Path.Combine(Source, "cplholder.exe"), "-n 60 127.0.0.1")
        { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var result = PortableEngine.Restore(profile, apply: true, _log.Add);
            Assert.False(result.Success);
            Assert.Contains(result.Holders, h => h.Contains("cplholder"));
            Assert.True(IsLink(Source));
        }
        finally
        {
            holder.Kill();
            holder.WaitForExit();
        }
    }

    // Внутри папки программы — ссылка на чужую библиотеку, а в ней своя ссылка (и круг на себя).
    // Перенос не должен заходить внутрь и трогать то, что лежит за ссылкой.
    [Fact]
    public void Nested_junctions_move_without_touching_what_is_behind_them()
    {
        var profile = Profile();
        var library = Path.Combine(_root, "library");
        var shared = Path.Combine(_root, "shared");
        Put(library, "game.pak", "game");
        Put(shared, "s.txt", "shared");
        Junction(Path.Combine(library, "inner"), shared);
        Junction(Path.Combine(library, "loop"), library);
        Put(Source, "app.exe", "app");
        Put(Target, "old.txt", "already here");   // цель непустая — перенос идёт через robocopy
        Junction(Path.Combine(Source, "lib"), library);

        var found = Assert.Single(PortableEngine.FindReparsePoints(Source));
        Assert.True(found.IsDirectory);

        var result = PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Links), _log.Add);

        Assert.True(result.Success, string.Join("\n", _log));
        Assert.True(IsLink(Path.Combine(library, "inner")));
        Assert.True(IsLink(Path.Combine(library, "loop")));
        Assert.Equal("game", File.ReadAllText(Path.Combine(Source, "lib", "game.pak")));
        Assert.True(IsLink(Path.Combine(Target, "lib")));
    }

    public void Dispose()
    {
        // Ссылки снимаем первыми: рекурсивное удаление не должно идти сквозь них.
        foreach (var (path, isDirectory) in PortableEngine.FindReparsePoints(_root))
        {
            if (isDirectory) { Directory.Delete(path); } else { File.Delete(path); }
        }

        try { Directory.Delete(_root, recursive: true); } catch { /* временная папка */ }
    }
}

public class RunBatHardeningTests
{
    private const string Header = "Windows Registry Editor Version 5.00\r\n\r\n";

    // «reg import» каждую из этих записей кладёт ровно в …\CurrentVersion\Run (проверено вживую).
    [Theory]
    [InlineData(@"[HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run\]")]
    [InlineData(@"[HKEY_CURRENT_USER\Software\Microsoft\Windows\\CurrentVersion\\Run]")]
    [InlineData("[HKEY_CURRENT_USER\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\0]")]
    [InlineData(@"  [hkey_local_machine\SOFTWARE\Microsoft\Windows NT\\CurrentVersion\Winlogon]")]
    [InlineData(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Classes\.exe\]")]
    public void Odd_spellings_of_forbidden_keys_are_caught(string header)
    {
        Assert.NotEmpty(PackageTrust.FindForbiddenInText(Header + header + "\r\n\"x\"=\"calc\"\r\n"));
    }

    [Fact]
    public void Ordinary_export_with_escaped_paths_is_not_malformed()
    {
        var text = Header + "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Игры\\Foo [x]\\1.0]\r\n\"Path\"=\"D:\\\\Games\\\\Foo\"\r\n\"[D:\\\\Games]\"=dword:00000001\r\n";
        Assert.Empty(PackageTrust.FindForbiddenInText(text));
    }

    // Настоящий Run.bat: подложенные кривые .reg не импортируются, обычный — да, а reg.bat,
    // брошенный в папку пакета, не выполняется вместо системного reg.exe.
    [Fact]
    public void Run_bat_rejects_malformed_keys_and_ignores_planted_tools()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("cpl-harden-").FullName;
        var tag = "cpl-harden-" + Guid.NewGuid().ToString("N")[..8];
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        try
        {
            var registry = Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry");
            Directory.CreateDirectory(registry);
            void Reg(string name, string key) => File.WriteAllText(Path.Combine(registry, name + ".reg"),
                Header + $"[HKEY_CURRENT_USER\\{key}]\r\n\"{tag}\"=\"D:\\\\Games\\\\x\"\r\n", Encoding.Unicode);
            Reg("ok", $@"Software\{tag}");
            Reg("tail", run + @"\");
            Reg("double", run.Replace(@"\", @"\\"));
            Reg("nul", run + "\0");
            var marker = Path.Combine(root, "planted.txt");
            foreach (var tool in new[] { "reg", "net", "findstr", "fsutil" })
            {
                File.WriteAllText(Path.Combine(root, tool + ".bat"), $"@echo {tool}>>\"{marker}\"\r\n");
            }

            var profile = new AppProfile
            {
                Name = tag,
                PortableRoot = root,
                ConfigDirectory = root,
                Batches = [new BatchRule { Name = tag, Path = Path.Combine(root, "Run.bat"), TargetExe = Path.Combine(root, "none.exe"), WorkingDirectory = root }]
            };
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });

            // По голому имени из папки пакета — как двойной клик: %~dp0 обязан остаться верным.
            var info = new ProcessStartInfo("cmd.exe", "/c \"Run.bat\"")
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
            info.Environment["CPL_NOPAUSE"] = "1";
            info.Environment.Remove("NoDefaultCurrentDirectoryInExePath");   // как у обычного пользователя
            string output;
            using (var p = Process.Start(info)!)
            {
                output = p.StandardOutput.ReadToEnd();
                Assert.True(p.WaitForExit(60_000));
            }

            using var good = Registry.CurrentUser.OpenSubKey($@"Software\{tag}");
            Assert.True(good?.GetValue(tag) is not null, output);
            using var autorun = Registry.CurrentUser.OpenSubKey(run);
            Assert.Null(autorun?.GetValue(tag));
            Assert.False(File.Exists(marker), "Run.bat выполнил файл из папки пакета вместо системной утилиты");
            var log = File.ReadAllText(PackageLayout.RunLogPaths(root).First(File.Exists));
            Assert.Contains("tail.reg", log);
            Assert.Contains("double.reg", log);
            Assert.Contains("nul.reg", log);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\{tag}", throwOnMissingSubKey: false);
            using (var autorun = Registry.CurrentUser.OpenSubKey(run, writable: true))
            {
                autorun?.DeleteValue(tag, throwOnMissingValue: false);
            }

            using (var up = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ClubPortableLinker\Up", writable: true))
            {
                foreach (var name in up?.GetValueNames().Where(n => n.StartsWith(tag, StringComparison.Ordinal)) ?? [])
                {
                    up!.DeleteValue(name, throwOnMissingValue: false);
                }
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Check_without_admin_notices_a_link_that_leads_nowhere()
    {
        var content = new StringBuilder();
        PortableEngine.AppendRunBatServiceRoutines(content, new AppProfile { Name = "x", PortableRoot = @"D:\Programs\x" });
        var check = content.ToString().Split("\r\n:link_check\r\n")[1].Split("exit /b 0\r\n\r\n")[0];
        Assert.Contains("if not exist \"%W%\\*\" set \"CPL_NEED=1\"", check);
    }
}

public class InstallerDownloadTests
{
    // Мини-сервер на один запрос: сколько обещал байт и сколько реально отдал.
    private static Uri Serve(int declared, int sent, bool hang = false)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            await stream.ReadAsync(new byte[4096]);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {declared}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(new byte[sent]);
            await stream.FlushAsync();
            if (hang)
            {
                await Task.Delay(8000);
            }

            listener.Stop();
        });
        return new Uri($"http://127.0.0.1:{port}/setup.exe");
    }

    [Theory]
    [InlineData(300_000, 300_000, false, true)]
    [InlineData(300_000, 1000, false, false)]   // связь оборвалась
    [InlineData(300_000, 1000, true, false)]    // сервер замолчал
    public void Only_a_complete_download_becomes_an_installer(int declared, int sent, bool hang, bool ok)
    {
        var folder = Directory.CreateTempSubdirectory("cpl-dl-").FullName;
        try
        {
            var target = Path.Combine(folder, "setup.exe");
            var error = Record.Exception(() => PackageOps.DownloadTo(Serve(declared, sent, hang), target, TimeSpan.FromSeconds(2), _ => { }));

            Assert.Equal(ok, error is null);
            Assert.Equal(ok, File.Exists(target));
            Assert.False(File.Exists(target + ".part"));
            if (ok)
            {
                Assert.Equal(declared, new FileInfo(target).Length);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

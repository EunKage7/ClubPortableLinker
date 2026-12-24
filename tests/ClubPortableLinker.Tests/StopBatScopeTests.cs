using System.Diagnostics;
using System.Security.Principal;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Stop.bat закрывает ТОЛЬКО свой пакет. Раньше в нём стоял taskkill /F /T /IM "<имя.exe>",
// и Stop.bat одного пакета убивал одноимённые exe соседних (launcher.exe, app.exe…).
public class StopBatScopeTests
{
    // Пакет прошлой версии с Run.cmd: его Stop.cmd убивал по имени и не обновлялся вовсе.
    [Theory]
    [InlineData("rem  Club Portable Linker — закрытие пакета\r\ntaskkill /F /T /IM \"updater.exe\"\r\n", true)]
    [InlineData("rem мой скрипт\r\necho hi\r\n", false)]
    public void Package_with_run_cmd_gets_a_fresh_stop_script(string old, bool replaced)
    {
        var root = Directory.CreateTempSubdirectory("cpl-stop-cmd-").FullName;
        try
        {
            var package = Path.Combine(root, "Пакет");
            Directory.CreateDirectory(package);
            File.WriteAllText(Path.Combine(package, "Stop.cmd"), old);
            var profile = Profile(package);
            profile.Batches[0].Path = @"{portableRoot}\Run.cmd";

            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });

            Assert.True(File.Exists(Path.Combine(package, "Stop.bat")));
            var now = File.ReadAllText(Path.Combine(package, "Stop.cmd"));
            Assert.Equal(replaced, now != old);
            Assert.Equal(replaced, now.Contains("call \"%~dp0Stop.bat\""));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Что осталось после закрытия без прав: 2 — работает служба пакета, 0 — ничего.
    [Theory]
    [InlineData(@"C:\Windows\System32\svchost*", 2)]
    [InlineData(@"C:\cpl-no-such-folder\*", 0)]
    public void Leftover_check_sees_a_running_service_of_the_package(string paths, int expected)
    {
        Assert.DoesNotContain("\"", PortableEngine.StopLeftoverCheck);
        Assert.DoesNotContain("%", PortableEngine.StopLeftoverCheck);
        var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-NoProfile", "-Command", PortableEngine.StopLeftoverCheck }) psi.ArgumentList.Add(arg);
        psi.Environment["CPL_STOPPATHS"] = paths;
        psi.Environment["CPL_STOPEXES"] = "cpl-no-such.exe";
        using var check = Process.Start(psi)!;
        Assert.True(check.WaitForExit(60_000));
        Assert.Equal(expected, check.ExitCode);
    }

    [Fact]
    public void Stop_bat_does_not_keep_the_login_of_the_builder()
    {
        var root = Directory.CreateTempSubdirectory("cpl-stop-user-").FullName;
        try
        {
            var profile = Profile(Path.Combine(root, "Пакет"));
            profile.Links =
            [
                new LinkRule { Name = "l", Source = @"C:\Users\cpl-builder\AppData\Local\Zorblax", Target = Path.Combine(root, "l") },
                new LinkRule { Name = "r", Source = @"C:\Users\cpl-builder\AppData\Roaming\Zorblax", Target = Path.Combine(root, "r") },
                new LinkRule { Name = "d", Source = @"C:\Users\cpl-builder\Documents\Zorblax", Target = Path.Combine(root, "d") }
            ];
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var paths = File.ReadLines(Path.Combine(root, "Пакет", "Stop.bat")).Single(l => l.StartsWith("set \"CPL_STOPPATHS=", StringComparison.Ordinal));

            Assert.DoesNotContain("cpl-builder", paths);
            foreach (var expected in new[] { @"%LOCALAPPDATA%\Zorblax\*", @"%APPDATA%\Zorblax\*", @"%USERPROFILE%\Documents\Zorblax\*" })
            {
                Assert.Contains(expected, paths);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Stop_bat_kills_by_pid_inside_the_package_not_by_image_name()
    {
        var root = Directory.CreateTempSubdirectory("cpl-stop-text-").FullName;
        try
        {
            var profile = Profile(Path.Combine(root, "Пакет"));
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var text = File.ReadAllText(Path.Combine(root, "Пакет", "Stop.bat"));

            Assert.DoesNotContain("/IM", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("set \"CPL_STOPEXES=app.exe\"", text);
            Assert.Contains("/PID", text);
            // Точный путь exe запускателя — в списке путей пакета.
            var stopPaths = text.Split('\n').Single(l => l.StartsWith("set \"CPL_STOPPATHS=", StringComparison.Ordinal));
            Assert.Contains(Path.DirectorySeparatorChar + Path.Combine("App", "app.exe"), stopPaths);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Живой прогон: PING.EXE под именем app.exe в своём пакете и в чужом. Stop.bat закрывает
    // свой, чужой остаётся жить — и у админа, и у игрока без прав (тогда ещё и без вопроса UAC).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stop_bat_closes_own_app_and_leaves_same_named_foreign_app_alive(bool admin)
    {
        if (!OperatingSystem.IsWindows() || !IsAdmin())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("cpl-stop-live-").FullName;
        Process? own = null, foreign = null;
        try
        {
            // Скобки и «&» в имени: и -like, и голый cmd на таком пути ломались раньше.
            var package = Path.Combine(root, "Пакет [GOTY] & co");
            var ownExe = Path.Combine(package, "App", "app.exe");
            var foreignExe = Path.Combine(root, "Чужой пакет", "App", "app.exe");
            var ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");
            foreach (var exe in new[] { ownExe, foreignExe })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
                File.Copy(ping, exe);
            }

            var profile = Profile(package);
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });

            if (!admin)
            {
                // Прав нет, а повысить их некому: любая попытка попросить UAC кончится ошибкой.
                var script = Path.Combine(package, "Stop.bat");
                var text = File.ReadAllText(script);
                var player = text.Replace("net session >nul 2>nul &&", "cmd /c exit 1 &&").Replace("-Verb RunAs", "-Verb NoSuchVerb");
                Assert.NotEqual(text, player);
                File.WriteAllText(script, player);
            }

            own = Start(ownExe);
            foreign = Start(foreignExe);
            Thread.Sleep(500);
            Assert.False(own.HasExited);
            Assert.False(foreign.HasExited);

            var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{Path.Combine(package, "Stop.bat")}\"\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.Environment["CPL_NOPAUSE"] = "1";
            using var stop = Process.Start(psi)!;
            var output = stop.StandardOutput.ReadToEndAsync();
            Assert.True(stop.WaitForExit(120_000), "Stop.bat не завершился за 2 минуты");

            Assert.True(own.WaitForExit(10_000), "свой app.exe не закрылся\n" + output.Result);
            Assert.False(foreign.HasExited, "Stop.bat убил чужой app.exe\n" + output.Result);
            Assert.Equal(0, stop.ExitCode);
        }
        finally
        {
            foreach (var p in new[] { own, foreign })
            {
                try
                {
                    if (p is { HasExited: false })
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(5_000);
                    }
                }
                catch
                {
                    // уже закрыт
                }

                p?.Dispose();
            }

            Directory.Delete(root, recursive: true);
        }
    }

    private static Process Start(string exe) => Process.Start(new ProcessStartInfo(exe, "-n 60 127.0.0.1")
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true
    })!;

    private static AppProfile Profile(string package) => new()
    {
        Name = "StopScope",
        PortableRoot = package,
        Batches = [new BatchRule { Name = "StopScope", Path = Path.Combine(package, "Run.bat"), TargetExe = Path.Combine(package, "App", "app.exe") }]
    };

    private static bool IsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

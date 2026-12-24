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

    // Игрок без прав админа: Stop.bat просил UAC первым делом и без пароля не закрывал ничего, а папки
    // профиля искал под именем того, кто собирал пакет.
    [Fact]
    public void Stop_bat_closes_own_programs_before_asking_for_admin_and_uses_the_players_profile()
    {
        var root = Directory.CreateTempSubdirectory("cpl-stop-user-").FullName;
        try
        {
            var profile = Profile(Path.Combine(root, "Пакет"));
            profile.Links = [new LinkRule { Name = "Z", Source = @"C:\Users\Zorblax\AppData\Local\Zbx", Target = Path.Combine(root, "Пакет", "Data", "Zbx") }];
            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
            var lines = File.ReadAllLines(Path.Combine(root, "Пакет", "Stop.bat"));

            var kill = Array.FindIndex(lines, l => l.Contains("Stop-Process", StringComparison.Ordinal));
            var ask = Array.FindIndex(lines, l => l.Contains("-Verb RunAs", StringComparison.Ordinal));
            Assert.InRange(kill, 0, ask - 1);
            Assert.Equal("if not errorlevel 1 goto :stop_done", lines[kill + 1]);
            var paths = lines.Single(l => l.StartsWith("set \"CPL_STOPPATHS=", StringComparison.Ordinal));
            Assert.Contains(@"%USERPROFILE%\AppData\Local\Zbx\*", paths);
            Assert.DoesNotContain("Zorblax", paths);
            // Внутри powershell -Command "…" ни «%», ни лишней кавычки: cmd разорвал бы строку.
            Assert.All(lines.Where(l => l.Contains("-Command \"", StringComparison.Ordinal)), l =>
            {
                Assert.DoesNotContain("%", l);
                Assert.Equal(2, l.Count(ch => ch == '"'));
            });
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
                // Прав нет, а повысить их некому: попытка попросить UAC кончится ошибкой.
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

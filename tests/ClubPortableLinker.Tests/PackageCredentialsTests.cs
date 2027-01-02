using System.Diagnostics;
using System.Text;
using Xunit;

namespace ClubPortableLinker.Tests;

// Вход из диспетчера учётных данных: возвращается после отката, свежую запись не затирает,
// после выхода из аккаунта из пакета исчезает. Всё на учебной записи с одноразовым именем.
public sealed class PackageCredentialsTests : IDisposable
{
    private const string Secret = "cpl-dummy-secret-42";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cpl cred [т] & " + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _target = "CplTest:" + Guid.NewGuid().ToString("N");
    private readonly string _exe = "cplcred" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _script;

    public PackageCredentialsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".portable"));
        Directory.CreateDirectory(Path.Combine(_root, "Data"));
        _script = Path.Combine(_root, ".portable", PackageCredentials.ScriptName);
        File.WriteAllText(_script, PackageCredentials.BuildScript([_target], [_exe + ".exe"]), new UTF8Encoding(true));
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Program);
    }

    private string Program => Path.Combine(_root, _exe + ".exe");
    private string Settings => Path.Combine(_root, "Data", ".settings");
    private string[] Saved() => Directory.Exists(Settings) ? Directory.GetFiles(Settings, "login-*.dat") : [];

    [Fact]
    public void Login_survives_rollback_and_leaves_with_the_user()
    {
        Cmdkey($"/generic:{_target}", "/user:dummy", $"/pass:{Secret}");
        using var program = Process.Start(new ProcessStartInfo(Program, "-n 300 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
        using var watch = Start("watch");
        try
        {
            Assert.True(Wait(() => Saved().Length == 1), "помощник не сохранил запись");
            var bytes = File.ReadAllBytes(Saved()[0]);
            Assert.DoesNotContain(Secret, Encoding.Unicode.GetString(bytes));
            Assert.DoesNotContain(Secret, Encoding.UTF8.GetString(bytes));
            Assert.DoesNotContain(_target, Encoding.UTF8.GetString(bytes));

            // Программу закрыли — помощник уходит, сохранённое остаётся. Запись пропала, как после отката.
            program.Kill();
            Assert.True(watch.WaitForExit(30_000), "помощник не закрылся вслед за программой");
            Assert.Single(Saved());
            // В Windows уже есть другая, свежая запись — сохранённая её не затирает.
            Cmdkey($"/generic:{_target}", "/user:fresh", "/pass:other");
            Run("start");
            Assert.Contains("fresh", Cmdkey($"/list:{_target}"));

            Cmdkey($"/delete:{_target}");
            Assert.False(Exists());

            var said = Run("start");
            Assert.True(Exists(), said);
            Assert.DoesNotContain(Secret, said);

            File.Delete(Saved()[0]);
            // Человек вышел из аккаунта при открытой программе — из пакета запись тоже уходит.
            using var again = Process.Start(new ProcessStartInfo(Program, "-n 300 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
            try
            {
                Assert.True(Wait(() => Saved().Length == 1), "второй помощник не сохранил запись");
                Cmdkey($"/delete:{_target}");
                Assert.True(Wait(() => Saved().Length == 0), "после выхода из аккаунта запись осталась в пакете");
            }
            finally
            {
                again.Kill();
            }
        }
        finally
        {
            if (!program.HasExited) program.Kill();
        }
    }

    [Fact]
    public void Saved_login_of_another_pc_is_skipped_silently()
    {
        Directory.CreateDirectory(Settings);
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        var file = Path.Combine(Settings, $"login-{Environment.MachineName}-{sid}-0.dat");
        File.WriteAllBytes(file, [1, 2, 3, 4, 5]);
        Assert.Equal("", Run("start").Trim());
        Assert.False(Exists());
    }

    [Fact]
    public void Only_builtin_recipes_may_name_credentials()
    {
        var epic = RecipeStore.BuiltIn.Single(r => r.Id == "epic");
        Assert.NotEmpty(epic.Credentials);
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "recipes", "epic.json"));
        Assert.Empty(RecipeStore.Parse("epic.json", text, builtIn: false, null)!.Credentials);
    }

    [Theory]
    [InlineData("EpicGamesLauncher.exe", true)]
    [InlineData("Other.exe", false)]
    public void Run_bat_returns_login_only_when_recipe_says_so(string exe, bool expected)
    {
        var profile = new AppProfile { Name = "P", PortableRoot = _root };
        var batch = new BatchRule { Name = "P", Path = Path.Combine(_root, "Run.bat"), TargetExe = Path.Combine(_root, exe) };
        profile.Batches.Add(batch);
        File.Delete(_script);

        PortableEngine.WriteBatch(profile, batch, apply: true, _ => { });

        var run = File.ReadAllText(batch.Path);
        Assert.Equal(expected, File.Exists(_script));
        Assert.Equal(expected, run.Contains(PackageCredentials.ScriptName + "\" start"));
        // Раньше :exe: та уходит в папку программы, откуда мог бы запуститься подложенный powershell.exe.
        if (expected) Assert.True(run.IndexOf(PackageCredentials.ScriptName, StringComparison.Ordinal) < run.IndexOf("call :exe", StringComparison.Ordinal));
    }

    private bool Exists() => Cmdkey($"/list:{_target}").Contains("dummy", StringComparison.Ordinal);

    private static bool Wait(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++) Thread.Sleep(200);
        return done();
    }

    private Process Start(string what)
    {
        var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", _script, what }) info.ArgumentList.Add(a);
        return Process.Start(info)!;
    }

    // Вывод — в файл: помощник, которого оставляет start, держал бы трубу открытой.
    private string Run(string what)
    {
        var log = Path.Combine(_root, "out.txt");
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /s /c \"powershell -NoProfile -ExecutionPolicy Bypass -File \"{_script}\" {what} >\"{log}\" 2>&1\"") { UseShellExecute = false, CreateNoWindow = true })!;
        Assert.True(process.WaitForExit(30_000));
        using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return new StreamReader(stream).ReadToEnd();
    }

    private static string Cmdkey(params string[] args)
    {
        var info = new ProcessStartInfo("cmdkey.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return text;
    }

    public void Dispose()
    {
        Cmdkey($"/delete:{_target}");
        try { Directory.Delete(_root, true); } catch { }
    }
}

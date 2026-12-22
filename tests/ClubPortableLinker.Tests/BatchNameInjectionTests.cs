using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Имя пакета/профиля из manifest — недоверенный ввод, а Run.bat выполняется под админом
// (ClientUp — от SYSTEM при загрузке). Перевод строки в имени не должен давать новую
// команду батника, «^» в конце — склеивать строку со следующей.
public class BatchNameInjectionTests
{
    public static IEnumerable<object[]> EvilNames() =>
    [
        ["Игра\r\ncalc"],
        ["Игра\ncalc"],
        ["Игра\u2028calc"],
        ["Игра\u2029calc"],
        ["Игра\u0085calc"],
        ["Игра\u001Acalc"],
        ["Игра^"],
        ["Игра %~ calc"]
    ];

    [Theory]
    [MemberData(nameof(EvilNames))]
    public void Sanitizers_keep_the_name_on_one_line(string name)
    {
        foreach (var safe in new[] { PortableEngine.SafeEchoText(name), PortableEngine.SafeCmdName(name) })
        {
            Assert.DoesNotContain(safe, c => char.IsControl(c) || c is '\u2028' or '\u2029' or '^' or '%');
            Assert.StartsWith("Игра", safe);
        }
    }

    [Theory]
    [MemberData(nameof(EvilNames))]
    public void Run_and_Stop_bat_get_exactly_one_echo_and_title_line(string name)
    {
        var root = Directory.CreateTempSubdirectory("cpl-name-inj-").FullName;
        try
        {
            var exe = Path.Combine(root, "App", "app.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
            File.WriteAllText(exe, "exe");
            var profile = new AppProfile
            {
                Name = name,
                PortableRoot = root,
                Batches = [new BatchRule { Name = name, Path = Path.Combine(root, "Run.bat"), TargetExe = exe }]
            };

            PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });

            foreach (var (file, marker) in new[] { ("Run.bat", "подключаю пакет"), ("Stop.bat", "закрываю пакет") })
            {
                var lines = File.ReadAllText(Path.Combine(root, file))
                    .Split(["\r\n", "\n", "\r", "\u2028", "\u2029", "\u0085"], StringSplitOptions.None);
                Assert.DoesNotContain(lines, l => l.Trim().StartsWith("calc", StringComparison.OrdinalIgnoreCase));
                var echo = Assert.Single(lines, l => l.Contains(marker, StringComparison.Ordinal));
                Assert.StartsWith("echo   Игра", echo);
                Assert.DoesNotContain(echo, c => c is '^' or '%');
                var title = Assert.Single(lines, l => l.StartsWith("title ", StringComparison.OrdinalIgnoreCase));
                Assert.StartsWith("title Игра", title);
                Assert.False(title.TrimEnd().EndsWith('^'));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [MemberData(nameof(EvilNames))]
    public void PreRun_rem_line_stays_one_line(string name)
    {
        var root = Directory.CreateTempSubdirectory("cpl-prerun-inj-").FullName;
        try
        {
            AutoPortableBuilder.AppendPreRunLines(root, ["echo ok"], name, _ => { });
            var text = File.ReadAllText(Path.Combine(root, ConfigStore.PortableDirectoryName, "PortablePreRun.bat"));
            var lines = text.Split(["\r\n", "\n", "\r", "\u2028", "\u2029", "\u0085"], StringSplitOptions.None);

            Assert.DoesNotContain(lines, l => l.Trim().StartsWith("calc", StringComparison.OrdinalIgnoreCase));
            var marker = PortableEngine.SafeEchoText(name).Trim() + " (профиль из файла)";
            foreach (var sign in new[] { "rem >>> ", "rem <<< " })
            {
                var rem = Assert.Single(lines, l => l.StartsWith(sign, StringComparison.Ordinal));
                Assert.Equal(sign + marker, rem);
                Assert.DoesNotContain(rem, c => c is '^' or '%');
            }

            // Строка профиля осталась отдельной командой, а не хвостом rem.
            Assert.Contains("echo ok", lines);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

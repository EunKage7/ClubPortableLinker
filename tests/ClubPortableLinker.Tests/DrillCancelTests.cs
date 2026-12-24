using System.Diagnostics;
using ClubPortableLinker;
using Xunit;

// Живой случай 24.12: игра передала запуск лаунчеру, репетиция полторы минуты молча ждала окно,
// остановить её было нечем. Отмена обязана вернуть всё, что репетиция сняла.
public class DrillCancelTests
{
    private static void WithPackage(string runBat, Action<string, string> check)
    {
        var root = Directory.CreateTempSubdirectory("cpl-cancel-").FullName;
        var source = Path.Combine(root, "win", "App");
        try
        {
            var dir = Path.Combine(root, "Пакет");
            var target = Path.Combine(dir, "Data", "App");
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            File.WriteAllText(Path.Combine(target, "save.dat"), "сохранение");
            var config = new PortableConfig();
            config.Profiles.Add(new AppProfile
            {
                Name = "Пакет",
                PortableRoot = dir,
                Links = [new LinkRule { Name = "App", Source = source, Target = target }]
            });
            ConfigStore.SavePackage(dir, config);
            File.WriteAllText(Path.Combine(dir, "Run.bat"), runBat);
            using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{source}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!) mk.WaitForExit();
            Assert.True(File.Exists(Path.Combine(source, "save.dat")));
            check(dir, source);
        }
        finally
        {
            if (new DirectoryInfo(source).LinkTarget is not null) Directory.Delete(source);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Cancel_while_run_bat_works_brings_the_link_back() => WithPackage("@ping -n 60 127.0.0.1 >nul\r\n", (dir, source) =>
    {
        using var stop = new CancellationTokenSource();
        var gone = false;
        var clock = Stopwatch.StartNew();
        var result = RollbackDrill.Run(dir, apply: true, stopAfter: true, _ => { }, new DrillOptions
        {
            Cancel = stop.Token,
            Progress = text =>
            {
                if (!text.StartsWith("Run.bat", StringComparison.Ordinal)) return;
                gone = !Directory.Exists(source);
                stop.CancelAfter(300);
            }
        });

        Assert.True(gone, "к запуску Run.bat ссылка должна быть снята");
        Assert.True(result.Cancelled);
        Assert.False(result.Success);
        Assert.All(result.Checks, c => Assert.True(c.Ok, c.Detail));
        Assert.Equal("сохранение", File.ReadAllText(Path.Combine(source, "save.dat")));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"отмена заняла {clock.Elapsed}");
    });

    [Fact]
    public void Cancel_before_start_touches_nothing() => WithPackage("@exit /b 0\r\n", (dir, source) =>
    {
        var result = RollbackDrill.Run(dir, apply: true, stopAfter: true, _ => { }, new DrillOptions { Cancel = new CancellationToken(true) });

        Assert.True(result.Cancelled);
        Assert.Equal(0, result.RemovedLinks);
        Assert.True(File.Exists(Path.Combine(source, "save.dat")));
    });

    [Fact]
    public void Error_in_the_middle_still_brings_the_link_back() => WithPackage("@exit /b 0\r\n", (dir, source) =>
    {
        var result = RollbackDrill.Run(dir, apply: true, stopAfter: true, _ => { }, new DrillOptions
        {
            Progress = text => { if (text.StartsWith("Run.bat", StringComparison.Ordinal)) throw new IOException("сбой"); }
        });

        Assert.False(result.Success);
        Assert.False(result.Cancelled);
        Assert.Contains(result.Checks, c => c is { Ok: false, Code: "error" });
        Assert.True(File.Exists(Path.Combine(source, "save.dat")));
    });

    [Fact]
    public void Ubisoft_launcher_is_recognised_but_common_names_are_not()
    {
        var names = RollbackDrill.LauncherProcessNames(RecipeStore.All);

        Assert.Equal("Ubisoft Connect", names["upc"]);
        Assert.DoesNotContain("launcher", names.Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("войди в аккаунт", RollbackDrill.HandoffText("Ubisoft Connect", shown: false));
    }

    [Fact]
    public void Fresher_check_from_another_process_wins()
    {
        var mine = new LinkerSettings();
        mine.CatalogMarks[@"D:\Programs\A"] = new CatalogMark { CheckedUtc = "2026-09-04T05:00:00.0000000Z", State = "старая" };
        mine.CatalogMarks[@"D:\Programs\B"] = new CatalogMark { CheckedUtc = "2026-12-24T05:00:00.0000000Z", State = "моя" };

        mine.MergeMarks(new Dictionary<string, CatalogMark>
        {
            [@"d:\programs\a"] = new() { CheckedUtc = "2026-12-24T04:00:00.0000000Z", State = "свежая" },
            [@"D:\Programs\B"] = new() { CheckedUtc = "2026-12-01T05:00:00.0000000Z", State = "чужая" }
        });

        Assert.Equal("свежая", mine.CatalogMarks[@"D:\Programs\A"].State);
        Assert.Equal("моя", mine.CatalogMarks[@"D:\Programs\B"].State);
        Assert.Equal(2, mine.CatalogMarks.Count);
    }
}

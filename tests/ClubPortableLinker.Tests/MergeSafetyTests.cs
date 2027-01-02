using System.Diagnostics;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Разбор 30.12: места, где применение, Run.bat и пересборка могли молча потерять вход и настройки.
public sealed class MergeSafetyTests : IDisposable
{
    // Не %TEMP%: в AppData движок ссылки не ставит (см. RestoreSafetyTests).
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "cpl-merge-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly List<string> _log = [];

    private string Source => Path.Combine(_root, "win", "App");
    private string Package => Path.Combine(_root, "pkg");
    private string Target => Path.Combine(Package, "Data", "App");

    public void Dispose()
    {
        if (IsLink(Source)) Directory.Delete(Source);
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(_root, true); return; }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 20) { Thread.Sleep(100); }
        }
    }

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

    private static string Put(string folder, string name, string text, int daysOld = 0)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, name);
        File.WriteAllText(file, text);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-daysOld));
        return file;
    }

    private static bool IsLink(string path) => new DirectoryInfo(path) is { Exists: true, LinkTarget: not null };

    private string[] Replaced(string pattern) => Directory.Exists(Path.Combine(Package, "_Replaced"))
        ? Directory.GetFiles(Path.Combine(Package, "_Replaced"), pattern, SearchOption.AllDirectories) : [];

    private ExecutionResult Apply(AppProfile profile) =>
        PortableEngine.Execute(profile, new ExecutionOptions(true, OperationMode.Links), _log.Add);

    // C: откатился, лаунчер запустили мимо пакета, он создал пустой конфиг, и нажали «Применить».
    [Fact]
    public void Apply_keeps_the_package_login_when_windows_has_a_fresh_empty_config()
    {
        var profile = Profile();
        Put(Target, "login.dat", "my login", daysOld: 5);
        Put(Target, "same.dat", "x", daysOld: 5);
        Put(Source, "login.dat", "empty");

        Assert.True(Apply(profile).Success, string.Join("\n", _log));

        Assert.True(IsLink(Source));
        Assert.Equal("empty", File.ReadAllText(Path.Combine(Target, "login.dat")));
        Assert.Equal("my login", File.ReadAllText(Assert.Single(Replaced("login.dat*"))));
        Assert.True(File.Exists(Path.Combine(Target, "same.dat")));
        Assert.Empty(Directory.GetFiles(_root, PortableEngine.MovingMarker, SearchOption.AllDirectories));
    }

    [Fact]
    public void Second_merge_does_not_overwrite_the_first_set_aside_copy()
    {
        var profile = Profile();
        Put(Target, "login.dat", "my login", daysOld: 5);
        Put(Source, "login.dat", "empty 1", daysOld: 2);
        PortableEngine.SetAsideOlderDuplicates(profile, Target, Source, _log.Add);
        Put(Target, "login.dat", "empty 1", daysOld: 2);
        Put(Source, "login.dat", "empty 2");
        PortableEngine.SetAsideOlderDuplicates(profile, Target, Source, _log.Add);

        Assert.Equal(["empty 1", "my login"], Replaced("login.dat*").Select(File.ReadAllText).Order());
    }

    // Старый файл с C: занят и не откладывается. Раньше это была строка в журнале, а robocopy клал его поверх нового.
    [Fact]
    public void Apply_stops_when_the_losing_file_cannot_be_set_aside()
    {
        var profile = Profile();
        Put(Target, "a.dat", "new");
        var old = Put(Source, "a.dat", "old", daysOld: 5);
        using (new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<InvalidOperationException>(() => PortableEngine.SetAsideOlderDuplicates(profile, Source, Target, _log.Add));
        }

        Assert.Equal("new", File.ReadAllText(Path.Combine(Target, "a.dat")));
        Assert.Equal("old", File.ReadAllText(old));
    }

    // Перенос оборвался: метка остаётся, Run.bat остаток не прячет, повторное «Применить» доводит до конца.
    [Fact]
    public void Interrupted_move_is_marked_kept_by_run_bat_and_finished_by_apply()
    {
        var profile = Profile();
        Put(Target, "moved.dat", "moved");
        var busy = Put(Source, "left.dat", "left");
        using (new FileStream(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<InvalidOperationException>(() => PortableEngine.MoveDirectoryResilient(Source, Target, windowsSide: Source, _log.Add));
        }

        Assert.True(File.Exists(Path.Combine(Source, PortableEngine.MovingMarker)));
        var (code, output) = RunBat(profile);
        Assert.NotEqual(0, code);
        Assert.Contains(PortableEngine.MovingMarker, Directory.GetFiles(Source).Select(Path.GetFileName));
        Assert.True(File.Exists(busy), output);
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(Source)!, "App.bak.*"));

        Assert.True(Apply(profile).Success, string.Join("\n", _log));
        Assert.Equal("left", File.ReadAllText(Path.Combine(Target, "left.dat")));
        Assert.Empty(Directory.GetFiles(_root, PortableEngine.MovingMarker, SearchOption.AllDirectories));
    }

    // Питание пропало посреди файла: robocopy оставил огрызок нужного размера со свежей датой.
    [Fact]
    public void Truncated_copy_does_not_beat_the_whole_file_after_an_interrupted_apply()
    {
        var profile = Profile();
        Put(Target, "big.dat", "who\0\0\0\0\0\0");
        Put(Source, "big.dat", "whole file", daysOld: 5);
        Put(Source, PortableEngine.MovingMarker, PortableEngine.MovingToPackage);

        Assert.True(Apply(profile).Success, string.Join("\n", _log));
        Assert.Equal("whole file", File.ReadAllText(Path.Combine(Target, "big.dat")));
        Assert.Single(Replaced("big.dat*"));
        Assert.False(File.Exists(Path.Combine(Target, PortableEngine.MovingMarker)));
    }

    // То же при возврате на C:: целый файл в пакете — и для повтора возврата, и для «Применить».
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Truncated_copy_does_not_beat_the_whole_file_after_an_interrupted_restore(bool restore)
    {
        var profile = Profile();
        Put(Source, "big.dat", "who\0\0\0\0\0\0");
        Put(Target, "big.dat", "whole file", daysOld: 5);
        Put(Source, PortableEngine.MovingMarker, PortableEngine.MovingToWindows);
        PackageHistory.Append(profile, HistoryOperations.RestoreMoveStarted, Source, Target);

        var result = restore ? PortableEngine.Restore(profile, apply: true, _log.Add) : Apply(profile);
        Assert.True(result.Success, string.Join("\n", _log));
        Assert.Equal("whole file", File.ReadAllText(Path.Combine(Source, "big.dat")));
        Assert.False(File.Exists(Path.Combine(Source, PortableEngine.MovingMarker)));
        Assert.Equal(!restore, IsLink(Source));
    }

    // Лаунчер обновился на C:, один файл занят. Раньше половина программы оставалась в пакете, половина уходила в .bak.
    [Fact]
    public void Absorb_takes_the_updated_launcher_whole_or_not_at_all()
    {
        var profile = Profile();
        Directory.CreateDirectory(Target);
        Put(Path.Combine(Source, "resources"), "app-update.yml", "provider: generic");
        Put(Source, "app.txt", "2");
        var busy = Put(Source, "locked.dat", "locked");
        using (new FileStream(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var (code, output) = RunBat(profile);
            Assert.True(code != 0, output);
            Assert.Empty(Directory.GetFileSystemEntries(Target));
            Assert.False(IsLink(Source));
            Assert.Equal("2", File.ReadAllText(Path.Combine(Source, "app.txt")));
        }

        var (second, text) = RunBat(profile);
        Assert.True(second == 0, text);
        Assert.True(IsLink(Source), text);
        Assert.Equal(["app.txt", "locked.dat"], Directory.GetFiles(Target).Select(Path.GetFileName).Order());
        Assert.True(File.Exists(Path.Combine(Target, "resources", "app-update.yml")));
        Assert.Single(Directory.GetDirectories(Path.GetDirectoryName(Source)!));
    }

    [Fact]
    public void Half_updated_package_does_not_replace_the_spare_copy()
    {
        var target = Path.Combine(_root, "t");
        var spare = Path.Combine(_root, "s");
        Put(target, "app.exe", "1");
        Put(target, "data.pak", "1");
        SpareCopy.Refresh(target, spare, _log.Add);
        File.Delete(Path.Combine(target, "app.exe"));
        SpareCopy.Refresh(target, spare, _log.Add);
        Assert.True(File.Exists(Path.Combine(spare, "app.exe")));
    }

    [Fact]
    public void Returned_package_is_not_offered_to_be_applied_again()
    {
        var profile = Profile();
        profile.Batches = [new BatchRule { Name = "App", Path = @"{portableRoot}\Run.bat", TargetExe = Path.Combine(Source, "app.exe") }];
        Put(Source, "app.exe", "x");
        ConfigStore.SavePackage(Package, new PortableConfig { Profiles = [profile] });
        Assert.True(Apply(profile).Success, string.Join("\n", _log));
        Assert.True(PortableEngine.Restore(profile, apply: true, _log.Add).Success, string.Join("\n", _log));

        Assert.Contains(PackageVerifier.Verify(Package).Issues, i => i.Code == "package_returned");
        Assert.True(Apply(profile).Success, string.Join("\n", _log));
        Assert.DoesNotContain(PackageVerifier.Verify(Package).Issues, i => i.Code == "package_returned");
    }

    [Theory]
    [InlineData(null, null, "KeptPrevious", "good", 0)]   // reg.exe завис — это не «ветки нет»
    [InlineData(0, null, "KeptPrevious", "good", 0)]
    [InlineData(1, null, "Missing", "good", 0)]           // ветки нет: файл уберёт в карантин чистка прошлой сборки
    [InlineData(0, 0, "Done", "fresh", 1)]                // прежний файл уезжает в карантин, а не затирается
    public void Rebuild_does_not_lose_the_previous_reg(int? query, int? export, string expected, string content, int aside)
    {
        var registry = Path.Combine(_root, ".portable", "Registry");
        var file = Put(registry, "App__key.reg", "good");
        var result = AutoPortableBuilder.ExportRegistryFile(file, _log.Add, @"HKCU\Software\App", arguments =>
        {
            if (arguments.StartsWith("query", StringComparison.Ordinal)) return query;
            if (export == 0) File.WriteAllText(file + ".new", "fresh");
            return export;
        });

        Assert.Equal(expected, result.ToString());
        Assert.Equal(content, File.ReadAllText(file));
        Assert.Single(Directory.GetFiles(registry));
        var removed = Path.Combine(_root, ".portable", PackageCleaner.QuarantineFolderName);
        var kept = Directory.Exists(removed) ? Directory.GetFiles(removed, "*", SearchOption.AllDirectories) : [];
        Assert.Equal(aside, kept.Length);
        Assert.All(kept, k => Assert.Equal("good", File.ReadAllText(k)));
    }

    // Служебные подпрограммы настоящего Run.bat, без запуска программы.
    private (int Code, string Output) RunBat(AppProfile profile)
    {
        var absorb = AutoPortableBuilder.IsSelfUpdating(Source, Target) ? " absorb" : "";
        var content = new System.Text.StringBuilder()
            .AppendLine("@echo off").AppendLine("chcp 65001 >nul").AppendLine("setlocal")
            .AppendLine("set \"CPL_FAILED=\"").AppendLine("set \"CPL_PHASE=all\"").AppendLine("set \"CPL_ID=cpl-test\"")
            .AppendLine($"set \"PORTABLE_ROOT={Package}\\\"")
            .AppendLine($"call :link \"{Source}\" \"{Target}\"{absorb}")
            .AppendLine("if defined CPL_FAILED exit 1").AppendLine("exit 0");
        PortableEngine.AppendRunBatServiceRoutines(content, profile);
        var bat = Path.Combine(_root, "link.bat");
        File.WriteAllText(bat, content.ToString(), new System.Text.UTF8Encoding(false));
        var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{bat}\"\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        psi.Environment["CPL_NOPAUSE"] = "1";
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(60_000);
        return (process.ExitCode, output);
    }
}

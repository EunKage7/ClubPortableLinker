using System.Text;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Эпик «пакет не протухает»: игры, которых нет на месте, и игры на другой букве диска.
public class GameStalenessTests
{
    private const string Ubi = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\920";
    private const string Uninstall = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Uplay Install 920";

    private static readonly string[] Roots = [@"D:\", @"E:\"];

    private static GameStaleness Classify(IReadOnlyList<GameRegPath> paths, HashSet<string> existing, params string[] readyDrives) =>
        GameStalenessCheck.Classify(
            new GameModule { Name = "Far Cry 6" },
            paths,
            @"C:\",
            p => existing.Contains(p.TrimEnd('\\')),
            r => readyDrives.Contains(r, StringComparer.OrdinalIgnoreCase),
            Roots);

    private static IReadOnlyList<GameRegPath> Parse(string body) =>
        GameStalenessCheck.ParseInstallPaths("Windows Registry Editor Version 5.00\r\n\r\n" + body, "x.reg");

    [Fact]
    public void Parse_reads_install_values_in_both_slash_forms_and_orders_by_priority()
    {
        var paths = Parse(
            $"[{Uninstall}]\r\n\"DisplayName\"=\"Far Cry 6\"\r\n\"InstallLocation\"=\"D:\\\\Games\\\\Far Cry 6\"\r\n\r\n" +
            $"[{Ubi}]\r\n\"InstallDir\"=\"D:/Games/Far Cry 6/\"\r\n\"Language\"=\"ru-RU\"\r\n");

        Assert.Equal(2, paths.Count);
        Assert.Equal("InstallDir", paths[0].ValueName);          // приоритет выше, хоть и ниже в файле
        Assert.Equal("D:/Games/Far Cry 6/", paths[0].Path);
        Assert.Equal(@"D:\Games\Far Cry 6", paths[1].Path);      // \\ разэкранирован
        Assert.Equal(Ubi, paths[0].Key);
    }

    [Fact]
    public void Parse_ignores_relative_paths_deleted_keys_and_hex_values()
    {
        var paths = Parse(
            $"[-{Ubi}]\r\n\"InstallDir\"=\"D:/Games/Gone/\"\r\n\r\n" +
            $"[{Uninstall}]\r\n\"InstallLocation\"=\"Games\\\\Far Cry 6\"\r\n\"InstallPath\"=hex(2):44,00,3a,00\r\n");

        Assert.Empty(paths);
    }

    [Fact]
    public void Game_with_existing_folder_is_ok()
    {
        var paths = Parse($"[{Ubi}]\r\n\"InstallDir\"=\"D:/Games/Far Cry 6/\"\r\n");
        var result = Classify(paths, [@"D:\Games\Far Cry 6"], @"D:\");
        Assert.Equal(GamePathState.Ok, result.State);
    }

    [Fact]
    public void Game_found_on_other_letter_is_wrong_drive()
    {
        var paths = Parse($"[{Ubi}]\r\n\"InstallDir\"=\"D:/Games/Far Cry 6/\"\r\n");
        var result = Classify(paths, [@"E:\Games\Far Cry 6", @"E:\Games"], @"E:\");   // D: нет вовсе
        Assert.Equal(GamePathState.WrongDrive, result.State);
        Assert.Equal(@"E:\", result.NewRoot);
    }

    [Fact]
    public void Absent_drive_without_copy_elsewhere_is_left_alone()
    {
        // USB-диск с играми просто не воткнут — регистрацию трогать нельзя.
        var paths = Parse($"[{Ubi}]\r\n\"InstallDir\"=\"D:/Games/Far Cry 6/\"\r\n");
        var result = Classify(paths, [], @"E:\");
        Assert.Equal(GamePathState.DriveAbsent, result.State);
        Assert.False(result.SafeToPrune);
    }

    [Fact]
    public void Deleted_game_with_library_present_is_safe_to_prune()
    {
        var paths = Parse($"[{Ubi}]\r\n\"InstallDir\"=\"D:/Games/Far Cry 6/\"\r\n");
        var result = Classify(paths, [@"D:\Games"], @"D:\");
        Assert.Equal(GamePathState.Missing, result.State);
        Assert.True(result.SafeToPrune);
    }

    [Fact]
    public void Deleted_game_without_library_is_not_safe_to_prune()
    {
        // Нет и D:\Games — скорее библиотеку переименовали, чем удалили все игры разом.
        var paths = Parse($"[{Ubi}]\r\n\"InstallDir\"=\"D:/Games/Far Cry 6/\"\r\n");
        var result = Classify(paths, [], @"D:\");
        Assert.Equal(GamePathState.Missing, result.State);
        Assert.False(result.SafeToPrune);
    }

    [Fact]
    public void Paths_on_system_drive_are_not_judged_here()
    {
        // Игра на C: — это game_not_visible_on_client, а не «удалена».
        var paths = Parse($"[{Ubi}]\r\n\"InstallDir\"=\"C:/Program Files (x86)/Ubisoft/Far Cry 6/\"\r\n");
        var result = Classify(paths, [], @"D:\");
        Assert.Equal(GamePathState.Unknown, result.State);
    }

    [Fact]
    public void Any_living_path_keeps_the_game()
    {
        var paths = Parse(
            $"[{Ubi}]\r\n\"InstallDir\"=\"D:/Games/Old Folder/\"\r\n\r\n" +
            $"[{Uninstall}]\r\n\"InstallLocation\"=\"D:\\\\Games\\\\Far Cry 6\"\r\n");
        var result = Classify(paths, [@"D:\Games\Far Cry 6"], @"D:\");
        Assert.Equal(GamePathState.Ok, result.State);
    }

    [Fact]
    public void Retarget_rewrites_both_forms_and_keeps_other_paths()
    {
        var text =
            $"[{Ubi}]\r\n\"InstallDir\"=\"D:/Games/Far Cry 6/\"\r\n\r\n" +
            $"[{Uninstall}]\r\n\"InstallLocation\"=\"D:\\\\Games\\\\Far Cry 6\"\r\n" +
            "\"UninstallString\"=\"\\\"D:\\\\Games\\\\Far Cry 6\\\\uninst.exe\\\"\"\r\n" +
            "\"Other\"=\"D:\\\\Games\\\\Far Cry 6 Demo\"\r\n" +           // соседняя папка с тем же началом
            "\"Saves\"=\"F:\\\\Saves\\\\FC6\"\r\n";

        var result = GameStalenessCheck.RetargetText(text, [@"D:\Games\Far Cry 6"], @"E:\");

        Assert.Contains("\"InstallDir\"=\"E:/Games/Far Cry 6/\"", result);
        Assert.Contains("\"InstallLocation\"=\"E:\\\\Games\\\\Far Cry 6\"", result);
        Assert.Contains("\\\"E:\\\\Games\\\\Far Cry 6\\\\uninst.exe", result);
        Assert.Contains("\"Other\"=\"D:\\\\Games\\\\Far Cry 6 Demo\"", result);
        Assert.Contains("F:\\\\Saves\\\\FC6", result);
    }

    [Fact]
    public void Encoding_of_reg_export_is_detected()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cpl-stale-{Guid.NewGuid():N}.reg");
        try
        {
            File.WriteAllText(path, "Windows Registry Editor Version 5.00\r\n", new UnicodeEncoding(false, true));
            Assert.IsType<UnicodeEncoding>(GameStalenessCheck.DetectEncoding(path));
            File.WriteAllText(path, "Windows Registry Editor Version 5.00\r\n", new UTF8Encoding(false));
            Assert.IsType<UTF8Encoding>(GameStalenessCheck.DetectEncoding(path));
            // REGEDIT4 — ANSI-формат: кириллица в нём в cp1251, не в UTF-8.
            File.WriteAllText(path, "REGEDIT4\r\n", new UTF8Encoding(false));
            Assert.Equal(1251, GameStalenessCheck.DetectEncoding(path).CodePage);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class LauncherStampTests
{
    [Theory]
    [InlineData("1.2", "1.2.0.0", true)]
    [InlineData("16.4.1.22", "16.4.1.22", true)]
    [InlineData("16.4.1 (build abc)", "16.4.1", true)]
    [InlineData("16.4.1", "16.5.0", false)]
    [InlineData("13225", "13226", false)]
    public void Versions_compare_by_numbers(string a, string b, bool same)
    {
        Assert.Equal(same, LauncherStamps.SameVersion(a, b));
    }

    [Fact]
    public void Downgrade_is_recognised()
    {
        Assert.True(new LauncherDrift("Epic", "x.exe", "17.0.0", "16.9.2").Downgraded);
        Assert.False(new LauncherDrift("Epic", "x.exe", "16.9.2", "17.0.0").Downgraded);
    }

    [Fact]
    public void Profile_without_stamps_has_no_drift()
    {
        var profile = new AppProfile
        {
            Name = "Epic",
            Batches = [new BatchRule { Name = "Epic", TargetExe = @"C:\nowhere\Epic.exe" }]
        };

        Assert.Empty(LauncherStamps.FindDrift(profile));
        Assert.Equal(0, LauncherStamps.EnsureStamped(profile));   // exe нет — отметку не ставим
        Assert.Null(profile.LauncherStamps);
    }

    [Fact]
    public void Drift_is_reported_against_a_real_exe()
    {
        // Любой exe с ресурсом версии: dotnet-хост теста.
        var exe = Environment.ProcessPath!;
        var profile = new AppProfile
        {
            Name = "Host",
            Batches = [new BatchRule { Name = "Host", TargetExe = exe }],
            LauncherStamps = [new LauncherStamp { Batch = "Host", Version = "0.0.1" }]
        };

        var drift = Assert.Single(LauncherStamps.FindDrift(profile));
        Assert.Equal("0.0.1", drift.Was);

        Assert.Equal(1, LauncherStamps.Restamp(profile));
        Assert.Empty(LauncherStamps.FindDrift(profile));
    }

    [Fact]
    public void Stamp_of_removed_launcher_is_dropped()
    {
        var profile = new AppProfile
        {
            Name = "X",
            LauncherStamps = [new LauncherStamp { Batch = "Gone", Version = "1.0" }]
        };

        LauncherStamps.EnsureStamped(profile);
        Assert.Null(profile.LauncherStamps);
    }
}

public class RunBatGenerationTests
{
    [Theory]
    [InlineData("@echo off\r\nchcp 65001 >nul\r\nsetlocal EnableExtensions\r\ntitle X\r\nset \"PORTABLE_ROOT=%~dp0\"\r\n", true)]   // старый, без метки
    [InlineData("@echo off\r\ntitle X\r\nrem cpl-gen 2\r\n", true)]
    [InlineData("@echo off\r\ntitle X\r\nrem cpl-gen 3\r\n", false)]
    [InlineData("@echo off\r\ntitle X\r\nrem cpl-gen 99\r\n", false)]
    public void Old_run_bat_is_detected_by_generation_mark(string text, bool outdated)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cpl-gen-{Guid.NewGuid():N}.bat");
        try
        {
            File.WriteAllText(path, text);
            Assert.Equal(outdated, PortableEngine.IsRunBatOutdated(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Missing_run_bat_is_not_outdated()
    {
        Assert.False(PortableEngine.IsRunBatOutdated(Path.Combine(Path.GetTempPath(), $"nope-{Guid.NewGuid():N}.bat")));
    }
}

// Удалённую игру захват не тащит обратно: лаунчер помнит её в своём реестре и после prune.
public class DeletedGameCaptureTests
{
    private static InstalledGame Game(string? dir) => new("Ubisoft", "Far Cry 6", dir, ["HKLM\\X"], "test");

    [Fact]
    public void Game_whose_folder_is_gone_is_skipped()
    {
        Assert.True(GameSync.FolderGone(Game(@"Q:\Games\NoSuchGame-" + Guid.NewGuid().ToString("N")), @"C:\"));
    }

    [Fact]
    public void Unknown_folder_and_system_drive_are_not_called_gone()
    {
        Assert.False(GameSync.FolderGone(Game(null), @"C:\"));
        Assert.False(GameSync.FolderGone(Game(@"C:\Program Files\Nope-" + Guid.NewGuid().ToString("N")), @"C:\"));
    }

    [Fact]
    public void Existing_folder_is_kept()
    {
        var dir = Path.GetTempPath();
        // Временная папка на C:, поэтому проверяем как «не системный» корень другой буквы.
        Assert.False(GameSync.FolderGone(Game(dir), @"Z:\"));
    }
}

public class RetiredFolderTests
{
    [Theory]
    [InlineData("_old", true)]
    [InlineData("Backup", true)]
    [InlineData("Архив", true)]
    [InlineData("Steam_old", true)]
    [InlineData("Minecraft-old", true)]
    [InlineData("Oldenburg", false)]
    [InlineData("Club", false)]
    public void Retired_copies_are_recognised(string name, bool retired)
    {
        Assert.Equal(retired, PackageCatalog.IsRetiredName(name));
    }
}

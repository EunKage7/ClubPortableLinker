using System.Diagnostics;
using Microsoft.Win32;
using ClubPortableLinker;
using Xunit;

namespace ClubPortableLinker.Tests;

// Лаунчер на чистом ПК должен сразу смотреть в библиотеку игр на игровом диске клуба, а не
// в свой путь по умолчанию на C: (на бездиске C: откатывается — игра «пропадает»). Батники
// реально выполняются через cmd.exe: временная ASCII-папка вместо диска, ветка HKCU-теста
// вместо настоящей.
public class LibraryLocatorTests
{
    internal static string RunBatch(IEnumerable<string> body, string drive, string? systemDrive = null)
    {
        var bat = Path.Combine(drive, "locator.bat");
        var lines = new List<string> { "@echo off", "setlocal EnableExtensions" };
        lines.AddRange(body);
        lines.Add("exit /b 0");
        File.WriteAllLines(bat, lines);
        var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{bat}\"\"")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true
        };
        if (systemDrive is not null)
        {
            psi.Environment["SystemDrive"] = systemDrive;
        }

        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(30000);
        return output;
    }

    internal static string NewDrive()
    {
        var drive = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "cpl-lib-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(drive);
        return drive;
    }

    [Fact]
    public void Locator_takes_first_existing_candidate_and_respects_marker()
    {
        var drive = NewDrive();
        try
        {
            Directory.CreateDirectory(Path.Combine(drive, "Games"));
            Directory.CreateDirectory(Path.Combine(drive, "OnlineGames", "X"));
            File.WriteAllText(Path.Combine(drive, "OnlineGames", "X", "game.exe"), "x");

            var plain = AutoPortableBuilder.LibraryLocatorLines("t", "LIB", ["Nope", "Games", @"OnlineGames\X"], roots: [drive]);
            var output = RunBatch([.. plain, "echo LIB=%LIB%", ":t_done"], drive);
            Assert.Contains("LIB=" + Path.Combine(drive, "Games"), output);

            var marked = AutoPortableBuilder.LibraryLocatorLines("t", "LIB", ["Games", @"OnlineGames\X"], "game.exe", [drive]);
            output = RunBatch([.. marked, "echo LIB=%LIB%", ":t_done"], drive);
            Assert.Contains("LIB=" + Path.Combine(drive, "OnlineGames", "X"), output);

            var none = AutoPortableBuilder.LibraryLocatorLines("t", "LIB", ["Missing"], roots: [drive]);
            output = RunBatch([.. none, "echo REACHED", ":t_done", "echo DONE"], drive);
            Assert.DoesNotContain("REACHED", output);
            Assert.Contains("DONE", output);
        }
        finally
        {
            Directory.Delete(drive, recursive: true);
        }
    }

    private static (string? Default, string? OnceHuman) RunLoadingBay(Action<string> arrange)
    {
        var drive = NewDrive();
        var key = @"Software\cpl-test-lb-" + Guid.NewGuid().ToString("N");
        try
        {
            arrange(drive);
            RunBatch(AutoPortableBuilder.LoadingBayLibraryLines([drive], @"HKCU\" + key), drive);
            using var setting = Registry.CurrentUser.OpenSubKey(key + @"\setting");
            using var game = Registry.CurrentUser.OpenSubKey(key + @"\game\23");
            return (setting?.GetValue("defaultGamePath") as string, game?.GetValue("InstallPath") as string);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
            Directory.Delete(drive, recursive: true);
        }
    }

    [Fact]
    public void LoadingBay_library_points_to_OnlineGames_with_forward_slashes()
    {
        var (lib, game) = RunLoadingBay(d => Directory.CreateDirectory(Path.Combine(d, "OnlineGames")));
        Assert.NotNull(lib);
        Assert.EndsWith("/OnlineGames", lib);
        Assert.DoesNotContain("\\", lib);
        Assert.Null(game);
    }

    [Fact]
    public void LoadingBay_prefers_its_own_folder_and_registers_installed_Once_Human()
    {
        var (lib, game) = RunLoadingBay(d =>
        {
            Directory.CreateDirectory(Path.Combine(d, "OnlineGames"));
            Directory.CreateDirectory(Path.Combine(d, "Loading Bay Games", "Once Human"));
        });
        Assert.NotNull(lib);
        Assert.EndsWith("/Loading Bay Games", lib);
        Assert.Equal(lib + "/Once Human", game);
    }

    [Fact]
    public void LoadingBay_without_games_disk_leaves_launcher_default()
    {
        var (lib, game) = RunLoadingBay(_ => { });
        Assert.Null(lib);
        Assert.Null(game);
    }

    [Fact]
    public void Drill_does_not_compare_values_that_PreRun_rewrites()
    {
        var root = NewDrive();
        try
        {
            var dir = Path.Combine(root, ".portable");
            Directory.CreateDirectory(dir);
            var lines = new List<string> { "@echo off" };
            lines.AddRange(AutoPortableBuilder.LoadingBayLibraryLines());
            lines.AddRange(AutoPortableBuilder.GtaLocatorLines());
            lines.Add("exit /b 0");
            File.WriteAllLines(Path.Combine(dir, "PortablePreRun.bat"), lines);

            var managed = RollbackDrill.PreRunManagedValues(root);
            Assert.Contains(@"HKEY_CURRENT_USER\SOFTWARE\LoadingBay\LoadingBayInstaller\setting|defaultGamePath", managed);
            Assert.Contains(@"HKEY_CURRENT_USER\Software\LoadingBay\LoadingBayInstaller\game\23|InstallPath", managed);
            // имя значения через переменную — под PreRun вся ветка Rockstar GTA V
            Assert.Contains(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Rockstar Games\Grand Theft Auto V|*", managed);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Own_launcher_folder_on_second_disk_beats_generic_folder_on_first()
    {
        var d1 = NewDrive();
        var d2 = NewDrive();
        try
        {
            Directory.CreateDirectory(Path.Combine(d1, "Games"));
            Directory.CreateDirectory(Path.Combine(d2, "EA Games"));
            var lines = AutoPortableBuilder.LibraryLocatorLines("t", "LIB", AutoPortableBuilder.LibraryCandidates(["EA Games"]), roots: [d1, d2]);
            var output = RunBatch([.. lines, "echo LIB=%LIB%", ":t_done"], d1);
            Assert.Contains("LIB=" + Path.Combine(d2, "EA Games"), output);
        }
        finally
        {
            Directory.Delete(d1, recursive: true);
            Directory.Delete(d2, recursive: true);
        }
    }

    [Fact]
    public void LoadingBay_keeps_a_deliberate_library_and_registers_game_there()
    {
        var drive = NewDrive();
        var key = @"Software\cpl-test-lb-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.Combine(drive, "OnlineGames"));
            var mine = Path.Combine(drive, "MyLib");
            Directory.CreateDirectory(Path.Combine(mine, "Once Human"));
            using (var k = Registry.CurrentUser.CreateSubKey(key + @"\setting"))
            {
                k.SetValue("defaultGamePath", mine.Replace('\\', '/'));
            }

            // временная папка лежит на C: — системным объявляем несуществующий диск
            RunBatch(AutoPortableBuilder.LoadingBayLibraryLines([drive], @"HKCU\" + key), drive, "Q:");
            using var setting = Registry.CurrentUser.OpenSubKey(key + @"\setting");
            using var game = Registry.CurrentUser.OpenSubKey(key + @"\game\23");
            Assert.Equal(mine.Replace('\\', '/'), setting?.GetValue("defaultGamePath"));
            Assert.Equal(mine.Replace('\\', '/') + "/Once Human", game?.GetValue("InstallPath"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
            Directory.Delete(drive, recursive: true);
        }
    }

    [Fact]
    public void Drill_ignores_commented_reg_add()
    {
        var root = NewDrive();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".portable"));
            File.WriteAllLines(Path.Combine(root, ".portable", "PortablePreRun.bat"),
                ["@echo off", @"rem reg add ""HKCU\Software\X"" /v A /d 1 /f", @"reg add ""HKCU\Software\X"" /v B /d 1 /f"]);
            var managed = RollbackDrill.PreRunManagedValues(root);
            Assert.DoesNotContain(@"HKEY_CURRENT_USER\Software\X|A", managed);
            Assert.Contains(@"HKEY_CURRENT_USER\Software\X|B", managed);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

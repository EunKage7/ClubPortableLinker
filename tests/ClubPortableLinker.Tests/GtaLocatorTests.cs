using System.Diagnostics;
using Microsoft.Win32;
using ClubPortableLinker;
using Xunit;

namespace ClubPortableLinker.Tests;

// Пакет Majestic/RAGE MP на чистом ПК должен сам найти GTA V на игровом диске и прописать её
// туда, где её ищут лаунчеры (реестр Rockstar). Батник реально выполняется через cmd.exe —
// с временной папкой вместо диска и веткой HKCU вместо HKLM.
public class GtaLocatorTests
{
    private static (string Value, string? Steam) Run(Action<string> arrange)
    {
        // ASCII-путь: cmd читает .bat в OEM-кодировке, а temp лежит в профиле с кириллицей
        // (на клубе это D:\ — там тоже ASCII).
        var drive = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "cpl-gta-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(drive);
        var keyName = @"Software\cpl-test-gta-" + Guid.NewGuid().ToString("N");
        try
        {
            arrange(drive);
            var bat = Path.Combine(drive, "locator.bat");
            var lines = new List<string> { "@echo off", "setlocal EnableExtensions" };
            lines.AddRange(AutoPortableBuilder.GtaLocatorLines([drive], @"HKCU\" + keyName));
            lines.Add("exit /b 0");
            File.WriteAllLines(bat, lines);
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"\"{bat}\"\"") { CreateNoWindow = true, UseShellExecute = false })!)
            {
                p.WaitForExit(30000);
            }

            using var gta = Registry.CurrentUser.OpenSubKey(keyName + @"\Grand Theft Auto V");
            using var steam = Registry.CurrentUser.OpenSubKey(keyName + @"\GTAV");
            var value = gta is null ? "" : string.Join("|", gta.GetValueNames().Select(n => n + "=" + gta.GetValue(n)));
            return (value, steam?.GetValue("InstallFolderSteam") as string);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyName, throwOnMissingSubKey: false);
            Directory.Delete(drive, recursive: true);
        }
    }

    private static void Gta(string dir, string exe = "GTA5.exe")
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, exe), "x");
    }

    [Fact]
    public void Rockstar_copy_in_OnlineGames_is_registered_as_InstallFolder()
    {
        string? expected = null;
        var (value, steam) = Run(d => { expected = Path.Combine(d, "OnlineGames", "Grand Theft Auto V"); Gta(expected); });
        Assert.Equal("InstallFolder=" + expected, value);
        Assert.Null(steam);
    }

    [Fact]
    public void Steam_copy_is_registered_as_InstallFolderSteam_in_both_keys()
    {
        string? expected = null;
        var (value, steam) = Run(d => { expected = Path.Combine(d, "Steam", "steamapps", "common", "Grand Theft Auto V"); Gta(expected); });
        Assert.Equal("InstallFolderSteam=" + expected, value);
        Assert.Equal(expected, steam);
    }

    [Fact]
    public void Epic_copy_with_egstore_is_registered_as_InstallFolderEpic()
    {
        string? expected = null;
        var (value, _) = Run(d =>
        {
            expected = Path.Combine(d, "Online Games", "GTAV");
            Gta(expected);
            Directory.CreateDirectory(Path.Combine(expected, ".egstore"));
        });
        Assert.Equal("InstallFolderEpic=" + expected, value);
    }

    [Fact]
    public void Enhanced_edition_is_found_too()
    {
        string? expected = null;
        var (value, _) = Run(d => { expected = Path.Combine(d, "Games", "GTAV"); Gta(expected, "GTA5_Enhanced.exe"); });
        Assert.Equal("InstallFolder=" + expected, value);
    }

    [Fact]
    public void No_game_writes_nothing()
    {
        var (value, steam) = Run(d => Directory.CreateDirectory(Path.Combine(d, "OnlineGames", "Grand Theft Auto V")));
        Assert.Equal("", value);
        Assert.Null(steam);
    }

    [Fact]
    public void PreRun_block_is_replaced_not_duplicated()
    {
        var root = Directory.CreateTempSubdirectory("cpl-prerun-").FullName;
        try
        {
            AutoPortableBuilder.UpsertPreRunBlock(root, "GTA V", ["echo one"], _ => { });
            AutoPortableBuilder.UpsertPreRunBlock(root, "GTA V", ["echo two"], _ => { });
            var text = File.ReadAllText(Path.Combine(root, ".portable", "PortablePreRun.bat"));
            Assert.DoesNotContain("echo one", text);
            Assert.Single(text.Split('\n'), l => l.Trim() == "echo two");
            Assert.True(text.IndexOf("echo two", StringComparison.Ordinal) < text.LastIndexOf("exit /b 0", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"C:\Users\u\AppData\Roaming\majestic-launcher", true)]
    [InlineData(@"C:\Users\u\AppData\Roaming\.minecraft\", true)]
    [InlineData(@"C:\Users\u\AppData\Local\MajesticLauncher", false)]
    public void First_run_settings_folders_may_be_empty_in_package(string path, bool expected)
    {
        Assert.Equal(expected, AutoPortableBuilder.IsFirstRunFolder(path));
    }
}

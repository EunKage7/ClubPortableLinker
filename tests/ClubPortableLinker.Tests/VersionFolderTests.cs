using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Xunit;

namespace ClubPortableLinker.Tests;

// Программа обновляется в новую папку, а старая остаётся рядом (Roblox, 24.12.2026): Run.bat и
// ветки реестра обязаны вести на свежую версию, а не на ту, с которой собран пакет.
public sealed class VersionFolderTests : IDisposable
{
    private const string Old = "version-0000000000000000";
    private const string Fresh = "version-1111111111111111";
    private readonly string _root = Directory.CreateTempSubdirectory("cpl-version-").FullName;
    private readonly string _tag = "cpl-ver-" + Guid.NewGuid().ToString("N")[..8];

    private string Source => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), _tag);
    private string Package => Path.Combine(_root, "Пакет & co");
    private string Versions => Path.Combine(Package, "Data", "AppData", "Local", _tag, "Roblox", "Versions");
    private string RegFile => Path.Combine(Package, ".portable", "Registry", "app.reg");
    private string Key => @"Software\" + _tag;

    public void Dispose()
    {
        if (Directory.Exists(Source) && new DirectoryInfo(Source).LinkTarget is not null) Directory.Delete(Source);
        Registry.CurrentUser.DeleteSubKeyTree(Key, throwOnMissingSubKey: false);
        if (IsAdmin())
        {
            using var up = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ClubPortableLinker\Up", writable: true);
            foreach (var mark in up?.GetValueNames().Where(n => n.StartsWith("Version-", StringComparison.Ordinal)) ?? [])
            {
                up!.DeleteValue(mark, throwOnMissingValue: false);
            }
        }

        Directory.Delete(_root, recursive: true);
    }

    private void Install(string version, DateTime exeTime, bool ready = true)
    {
        var folder = Path.Combine(Versions, version);
        Directory.CreateDirectory(folder);
        var exe = Path.Combine(folder, "hostname.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "hostname.exe"), exe);
        File.SetLastWriteTimeUtc(exe, exeTime);
        if (ready) File.WriteAllText(Path.Combine(folder, "AppSettings.xml"), "");
    }

    private AppProfile Build()
    {
        Install(Old, DateTime.UtcNow.AddDays(-30));
        var exe = Path.Combine(Source, "Roblox", "Versions", Old, "hostname.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(RegFile)!);
        File.WriteAllText(RegFile,
            $"Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\{Key}]\r\n@=\"\\\"{exe.Replace("\\", "\\\\")}\\\" %1\"\r\n"
            + $"\"version\"=\"{Old}\"\r\n\"studio\"=\"version-ff6341faef444107\"\r\n\"icon\"=hex(2):{WrapHex(exe)}\r\n", Encoding.Unicode);
        var profile = new AppProfile
        {
            Name = "Version", PortableRoot = Package,
            Links = [new LinkRule { Name = "app", Source = Source, Target = @"{portableRoot}\Data\AppData\Local\" + _tag }],
            Batches = [new BatchRule { Name = "Version", Path = @"{portableRoot}\Run.bat", TargetExe = exe }]
        };
        PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
        return profile;
    }

    // Как пишет reg export: строка до 80 знаков, дальше «\» и продолжение с отступом.
    private static string WrapHex(string text) =>
        string.Join(",\\\r\n  ", VersionFolder.Hex(text + "\0").Split(',').Chunk(20).Select(c => string.Join(',', c)));

    // Run.bat с подменённой последней строкой: вместо запуска программы печатает, что он запустил бы.
    private string Run()
    {
        var bat = Path.Combine(Package, "Run.bat");
        var probe = Path.Combine(Package, "Probe.bat");
        var text = File.ReadAllText(bat);
        Assert.Contains("start \"Version\" \"%CPL_EXE%\"", text);
        File.WriteAllText(probe, text.Replace("start \"Version\" \"%CPL_EXE%\"", "echo ЗАПУСК=\"%CPL_EXE%\""), new UTF8Encoding(false));
        var psi = new ProcessStartInfo("cmd.exe", $"/c \"\"{probe}\"\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
        };
        psi.Environment["CPL_NOPAUSE"] = "1";
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(60_000);
        Assert.True(process.ExitCode == 0, output);
        return output.Split('\n').Single(l => l.StartsWith("ЗАПУСК=")).Trim();
    }

    private void AssertRegistry(string version)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key)!;
        var exe = Path.Combine(Source, "Roblox", "Versions", version, "hostname.exe");
        Assert.Equal($"\"{exe}\" %1", key.GetValue(null));
        Assert.Equal(version, key.GetValue("version"));
        Assert.Equal("version-ff6341faef444107", key.GetValue("studio"));   // другая программа
        Assert.Equal(exe, key.GetValue("icon", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
    }

    private static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    [Fact]
    public void Run_bat_starts_and_registers_the_updated_version_while_the_old_one_is_still_there()
    {
        if (!IsAdmin()) return;
        var profile = Build();
        Assert.Contains(Old, Run());
        AssertRegistry(Old);

        // Недокачанное обновление не запускаем.
        Install(Fresh, DateTime.UtcNow, ready: false);
        Assert.Contains(Old, Run());
        Assert.Equal(Old, VersionFolder.Parse(VersionFolder.CurrentExe(Path.Combine(Versions, Old, "hostname.exe")))!.Name);

        File.WriteAllText(Path.Combine(Versions, Fresh, "AppSettings.xml"), "");
        // Время папок после копирования пакета ничего не значит.
        Directory.SetLastWriteTimeUtc(Path.Combine(Versions, Old), DateTime.UtcNow.AddDays(1));
        var before = File.ReadAllText(RegFile);
        Assert.Contains(Fresh, Run());
        AssertRegistry(Fresh);
        Assert.Equal(before, File.ReadAllText(RegFile));

        // Откат C:: ни ссылки, ни веток. Второй запуск снова ведёт на свежую.
        Directory.Delete(Source);
        Registry.CurrentUser.DeleteSubKeyTree(Key);
        Assert.Contains(Fresh, Run());
        AssertRegistry(Fresh);

        // Старую папку программа наконец удалила.
        Directory.Delete(Path.Combine(Versions, Old), recursive: true);
        Assert.Contains(Fresh, Run());

        // Линкер записал новую версию в пакет: подставлять на каждом запуске больше нечего.
        Assert.True(VersionFolder.Adopt(profile, _ => { }));
        Assert.Contains(Fresh, profile.Batches[0].TargetExe);
        Assert.DoesNotContain(Old, File.ReadAllText(RegFile));
        PortableEngine.WriteBatch(profile, profile.Batches[0], apply: true, _ => { });
        Assert.Contains(Fresh, Run());
        AssertRegistry(Fresh);
        Assert.False(VersionFolder.Adopt(profile, _ => { }));
    }

    [Theory]
    [InlineData(@"C:\App\app-1.0.9\x.exe", "app-1.0.9", @"C:\\App\\app-1.0.9\\x.exe|app-1.0.92|app-1.0.9", @"C:\\App\\NEW\\x.exe|app-1.0.92|NEW")]
    [InlineData(@"C:\Ubi\patch\13225\x.exe", "13225", @"C:\\Ubi\\patch\\13225\\x.exe|13225|patch\\132256", @"C:\\Ubi\\patch\\NEW\\x.exe|13225|patch\\132256")]
    public void Only_the_programs_version_is_replaced(string exe, string name, string text, string expected)
    {
        var folder = VersionFolder.Parse(exe)!;
        Assert.Equal(name, folder.Name);
        Assert.Equal([name], folder.NamesIn([text]));
        Assert.Equal(expected, folder.Rebase(text, [name], "NEW"));
        Assert.Equal(VersionFolder.Hex(exe.Replace(name, "NEW")), folder.Rebase(VersionFolder.Hex(exe), [name], "NEW"));
    }

    [Fact]
    public void Path_without_a_version_stays_as_it_is()
    {
        Assert.Null(VersionFolder.Parse(@"C:\Games\Steam\steam.exe"));
        Assert.Null(VersionFolder.CurrentExe(@"C:\cpl-нет\steam.exe"));
    }
}

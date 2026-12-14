using ClubPortableLinker;
using Xunit;

// Живой случай 13.12: в пакете «EA Desktop» лежали ветки GitHub Desktop, и старая
// проверка по родовому слову их не видела.
public class ForeignSoftwareTests
{
    private const string Header = "Windows Registry Editor Version 5.00\r\n\r\n";

    [Fact]
    public void GitHub_protocol_inside_EA_package_is_foreign()
    {
        var reg = Header +
                  "[HKEY_CURRENT_USER\\SOFTWARE\\Classes\\x-github-client\\shell\\open\\command]\r\n" +
                  "@=\"\\\"C:\\\\OnlineGames\\\\GitHubDesktop-Portable\\\\Local\\\\GitHubDesktop\\\\app-3.6.3\\\\GitHubDesktop.exe\\\" --protocol-launcher \\\"%1\\\"\"\r\n";
        Assert.Equal("GitHub", ForeignSoftware.OwnerOfRegistryText("EA Desktop", reg));
    }

    [Fact]
    public void GitHub_vendor_root_key_is_foreign()
    {
        var reg = Header + "[HKEY_LOCAL_MACHINE\\SOFTWARE\\GitHub]\r\n\r\n[HKEY_LOCAL_MACHINE\\SOFTWARE\\GitHub\\CLI]\r\n\"InstallDir\"=\"C:\\\\Program Files\\\\GitHub CLI\\\\\"\r\n";
        Assert.Equal("GitHub", ForeignSoftware.OwnerOfRegistryText("EA Desktop", reg));
    }

    [Fact]
    public void Own_and_vendor_keys_are_kept()
    {
        var ea = Header + "[HKEY_LOCAL_MACHINE\\SOFTWARE\\WOW6432Node\\Electronic Arts\\EA Desktop]\r\n\"InstallLocation\"=\"D:\\\\Programs\\\\EA\\\\EA Desktop\\\\EADesktop.exe\"\r\n";
        Assert.Null(ForeignSoftware.OwnerOfRegistryText("EA Desktop", ea));

        // Пакет самого GitHub Desktop своим ключам не чужой.
        var gh = Header + "[HKEY_CURRENT_USER\\SOFTWARE\\Classes\\x-github-client]\r\n";
        Assert.Null(ForeignSoftware.OwnerOfRegistryText("GitHub Desktop", gh));

        // Короткое имя — только целым сегментом: «Gitaly» не Git.
        var gitaly = Header + "[HKEY_CURRENT_USER\\SOFTWARE\\Gitaly Games\\Launcher]\r\n";
        Assert.Null(ForeignSoftware.OwnerOfRegistryText("Gitaly Launcher", gitaly));
        Assert.Null(ForeignSoftware.OwnerOfRegistryText("Some Game", gitaly));
    }

    [Fact]
    public void Mixed_exe_targets_are_not_foreign()
    {
        var reg = Header + "[HKEY_CURRENT_USER\\SOFTWARE\\Classes\\mygame]\r\n" +
                  "\"a\"=\"C:\\\\Program Files\\\\Telegram Desktop\\\\Telegram.exe\"\r\n" +
                  "\"b\"=\"D:\\\\Games\\\\MyGame\\\\game.exe\"\r\n";
        Assert.Null(ForeignSoftware.OwnerOfRegistryText("MyGame", reg));
    }

    [Fact]
    public void Uninstall_entry_is_judged_by_display_name()
    {
        var nv = Header + "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{B2FE1952-0186-46C3-BAEC-A80AA35AC5B8}_HDAudio.Driver]\r\n\"DisplayName\"=\"NVIDIA Аудиодрайвер HD 1.4.5.7\"\r\n";
        Assert.Equal("NVIDIA", ForeignSoftware.OwnerOfRegistryText("DaVinci", nv));

        var own = Header + "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{AAAA}]\r\n\"DisplayName\"=\"DaVinci Resolve\"\r\n";
        Assert.Null(ForeignSoftware.OwnerOfRegistryText("DaVinci", own));
    }
}

public class ForeignServiceTests
{
    [Fact]
    public void Service_line_is_parsed_and_judged()
    {
        const string line = "sc query \"AnyDesk\" >nul 2>nul || sc create \"AnyDesk\" type= own start= auto binPath= \"\\\"C:\\Program Files (x86)\\AnyDesk\\AnyDesk.exe\\\" --service\" DisplayName= \"AnyDesk Service\" >nul 2>nul";
        var parsed = AutoPortableBuilder.ParseServiceLine(line);
        Assert.NotNull(parsed);
        Assert.Equal("AnyDesk", parsed!.Name);
        Assert.Equal("AnyDesk", ForeignSoftware.OwnerOfService("EA Desktop", parsed.Name, parsed.DisplayName, parsed.BinPath));
    }

    [Fact]
    public void Own_service_is_kept()
    {
        Assert.Null(ForeignSoftware.OwnerOfService("Rockstar Games", "Rockstar Service", "Rockstar Game Library Service",
            "\"C:\\Program Files\\Rockstar Games\\Launcher\\RockstarService.exe\""));
        Assert.Null(ForeignSoftware.OwnerOfService("EA Desktop", "EABackgroundService", "EA Background Service",
            "\"D:\\Programs\\EA\\EA Desktop\\EABackgroundService.exe\""));
    }

    [Fact]
    public void Foreign_service_lines_are_removed_from_prerun()
    {
        var root = Directory.CreateTempSubdirectory("cpl-svc-").FullName;
        try
        {
            var dir = Path.Combine(root, ".portable");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "ServicesPreRun.bat");
            File.WriteAllLines(file, new[]
            {
                "@echo off",
                "sc query \"EABackgroundService\" >nul 2>nul || sc create \"EABackgroundService\" type= own start= demand binPath= \"D:\\EA\\EABackgroundService.exe\" DisplayName= \"EA Background Service\" >nul 2>nul",
                "sc query \"AnyDesk\" >nul 2>nul || sc create \"AnyDesk\" type= own start= auto binPath= \"C:\\AnyDesk\\AnyDesk.exe\" DisplayName= \"AnyDesk Service\" >nul 2>nul",
                "sc start \"AnyDesk\" >nul 2>nul",
                "exit /b 0"
            });
            var profile = new AppProfile { Name = "EA Desktop", PortableRoot = root };

            Assert.Equal(1, AutoPortableBuilder.RemoveForeignServices(profile, root, _ => { }));
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("AnyDesk", text);
            Assert.Contains("EABackgroundService", text);
            Assert.Contains("exit /b 0", text);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

public class ShiftReportTests
{
    private static PackageServiceResult Pkg(string name, PackageState state, params string[] problems) =>
        new(@"D:\Programs\" + name, name, state, 0, 0, 0, problems, [], []);

    [Fact]
    public void Verdict_and_text()
    {
        var ok = new ShiftInput([Pkg("Steam", PackageState.Ok)], [], 0, 0, 0);
        Assert.Equal(ShiftLevel.Ok, ShiftReport.Decide(ok).Level);

        var bad = new ShiftInput([Pkg("Steam", PackageState.Ok), Pkg("EA", PackageState.Broken, "link_missing: нет ссылки")], [], 0, 0, 0);
        Assert.Equal(ShiftLevel.Stop, ShiftReport.Decide(bad).Level);
        var text = ShiftReport.BuildText(bad, new DateTime(2026, 12, 13, 9, 0, 0), "PC1");
        Assert.StartsWith("🔴 Клиентов пускать нельзя", text);
        Assert.Contains("✖ EA", text);
        Assert.Contains("PC1 · 13.12.2026 09:00", text);

        var warn = new ShiftInput([Pkg("Steam", PackageState.Ok)], [], 0, 2, 0);
        Assert.Equal(ShiftLevel.Attention, ShiftReport.Decide(warn).Level);
    }

    [Fact]
    public void Unconfigured_telegram_is_reported_not_thrown()
    {
        var error = ShiftReport.SendTelegramAsync(new LinkerSettings(), "x").GetAwaiter().GetResult();
        Assert.Contains("не настроен", error);
    }
}

public class AppDataVirtualizationTests
{
    [Fact]
    public void Finds_package_whose_local_cache_holds_the_marker()
    {
        var root = Directory.CreateTempSubdirectory("cpl-pkgs-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Other_abc", "LocalCache", "Local"));
            Directory.CreateDirectory(Path.Combine(root, "Claude_xyz", "LocalCache", "Local", "cpl-probe-1"));
            Assert.Equal("Claude_xyz", AppDataVirtualization.FindPackageHolding(root, "cpl-probe-1"));
            Assert.Null(AppDataVirtualization.FindPackageHolding(root, "cpl-probe-2"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(@"C:\Users\u\AppData\Local\rsilauncher-updater", true)]
    [InlineData(@"C:\Users\u\AppData\Roaming\EXBO", true)]
    [InlineData(@"C:\ProgramData\Battle.net", false)]
    [InlineData(@"C:\RAGEMP", false)]
    public void AppData_paths(string path, bool expected) =>
        Assert.Equal(expected, AppDataVirtualization.IsUnderAppData(path, @"C:\Users\u\AppData\Local", @"C:\Users\u\AppData\Roaming"));

    [Fact]
    public void Publisher_folder_above_own_folder_is_not_foreign()
    {
        Assert.Null(ForeignSoftware.OwnerOfPath("VLC", @"C:\Program Files\VideoLAN\VLC\vlc.exe"));
        // Чужая программа ВНУТРИ своей папки — по-прежнему чужая.
        Assert.Equal("VideoLAN", ForeignSoftware.OwnerOfPath("Steam", @"C:\Program Files (x86)\Steam\VideoLAN\vlc.exe"));
        // Короткое имя не делает чужую папку своей: «EA» внутри «Steam».
        Assert.NotNull(ForeignSoftware.OwnerOfPath("EA", @"C:\Program Files\VideoLAN\VLC\vlc.exe"));
    }
}

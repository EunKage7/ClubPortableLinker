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

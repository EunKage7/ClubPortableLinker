using Microsoft.Win32;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Поиск reg-веток по ПУТИ УСТАНОВКИ, а не по имени игры.
//
// Живой случай: Apex Legends регистрируется в `HKLM\SOFTWARE\Respawn\Apex` со значением
// `Install Dir`. По имени игры такую ветку не найти — вендор называется по студии, а не по
// игре. Без неё пакет EA собирался «успешно», но после отката образа игра для лаунчера
// исчезала: файлы на диске есть, регистрации нет.
public class InstallPathKeyTests
{
    [Fact]
    public void Vendor_key_is_found_by_install_path()
    {
        var vendor = "cpltest-studio-" + Guid.NewGuid().ToString("N")[..8];
        var gameFolder = @"D:\Games\cpltest-Apex";

        using (var key = Registry.CurrentUser.CreateSubKey($@"SOFTWARE\{vendor}\Apex"))
        {
            key!.SetValue("DisplayName", "Apex Legends");
            key.SetValue("Install Dir", gameFolder + "\\");
        }

        try
        {
            var found = RegistryGameCollector.FindKeysByInstallPath(gameFolder).ToList();
            Assert.Contains(found, k => k.EndsWith($@"{vendor}\Apex", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"SOFTWARE\{vendor}", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Forward_slashes_in_value_still_match()
    {
        // Ubisoft пишет пути прямыми слэшами (D:/Games/…) — сравнение должно это переживать.
        var vendor = "cpltest-studio-" + Guid.NewGuid().ToString("N")[..8];
        var gameFolder = @"D:\Games\cpltest-Slashes";

        using (var key = Registry.CurrentUser.CreateSubKey($@"SOFTWARE\{vendor}\Game"))
        {
            key!.SetValue("InstallDir", "D:/Games/cpltest-Slashes/");
        }

        try
        {
            var found = RegistryGameCollector.FindKeysByInstallPath(gameFolder).ToList();
            Assert.Contains(found, k => k.EndsWith($@"{vendor}\Game", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"SOFTWARE\{vendor}", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Foreign_folder_is_not_matched()
    {
        // Ключ ДРУГОЙ игры не должен попасть в пакет только потому, что путь похож.
        var vendor = "cpltest-studio-" + Guid.NewGuid().ToString("N")[..8];

        using (var key = Registry.CurrentUser.CreateSubKey($@"SOFTWARE\{vendor}\Other"))
        {
            key!.SetValue("Install Dir", @"D:\Games\cpltest-Другая игра");
        }

        try
        {
            var found = RegistryGameCollector.FindKeysByInstallPath(@"D:\Games\cpltest-Apex").ToList();
            Assert.DoesNotContain(found, k => k.Contains(vendor, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"SOFTWARE\{vendor}", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Argument_mention_is_not_enough()
    {
        // Значение должно УКАЗЫВАТЬ в папку игры, а не упоминать её среди аргументов:
        // иначе в пакет уехали бы ярлыки и команды запуска чужих программ.
        var vendor = "cpltest-studio-" + Guid.NewGuid().ToString("N")[..8];

        using (var key = Registry.CurrentUser.CreateSubKey($@"SOFTWARE\{vendor}\Launcher"))
        {
            key!.SetValue("Command", @"C:\Tools\run.exe --path D:\Games\cpltest-Apex");
        }

        try
        {
            var found = RegistryGameCollector.FindKeysByInstallPath(@"D:\Games\cpltest-Apex").ToList();
            Assert.DoesNotContain(found, k => k.Contains(vendor, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"SOFTWARE\{vendor}", throwOnMissingSubKey: false);
        }
    }
}

using System.Diagnostics;
using System.Text;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Чистка пакета от чужих записей на ПРИМЕНЁННОМ пакете.
//
// Регрессия из жизни: раньше любая уже применённая чужая ссылка останавливала чистку
// целиком — не убирались даже ветки реестра, которые от ссылок не зависят. На клубном
// сервере пакеты применены всегда, поэтому кнопка «Убрать чужое из пакета» там не делала
// ничего и выглядела сломанной.
public class PackageCleanerTests
{
    [Fact]
    public void Applied_foreign_link_is_detached_and_data_returns_to_windows_path()
    {
        var stand = NewTempDir();
        try
        {
            var package = Path.Combine(stand, "package");
            var windowsPath = Path.Combine(stand, "Windows", "Telegram Desktop");
            var insidePackage = Path.Combine(package, "Roaming", "Telegram Desktop");

            Directory.CreateDirectory(insidePackage);
            Directory.CreateDirectory(Path.Combine(stand, "Windows"));
            File.WriteAllText(Path.Combine(insidePackage, "chat.db"), "переписка");

            // Состояние «пакет применён»: данные внутри пакета, на пути Windows — junction.
            MakeJunction(windowsPath, insidePackage);
            Assert.True(IsJunction(windowsPath), "стенд не собрался: junction не создан");

            WritePackage(package, windowsPath);

            var log = new List<string>();
            var result = PackageCleaner.Clean(package, apply: true, log.Add);

            // Ссылка отцеплена: junction снят, данные вернулись, из манифеста запись ушла.
            Assert.Equal(1, result.Detached);
            Assert.Equal(1, result.Links);
            Assert.Equal(1, result.RegistryFiles);
            Assert.Empty(result.BlockedLinks);

            Assert.False(IsJunction(windowsPath), "ссылка должна быть снята");
            Assert.True(File.Exists(Path.Combine(windowsPath, "chat.db")), "данные должны вернуться на путь Windows");
            Assert.False(Directory.Exists(insidePackage), "в пакете данных остаться не должно");

            var config = ConfigStore.Load(package);
            Assert.Empty(config.Profiles[0].Links);
            Assert.Empty(config.Profiles[0].RegistryFiles);

            // Ничего не удалено: .reg лежит в карантине внутри пакета.
            Assert.True(File.Exists(Path.Combine(
                package, ConfigStore.PortableDirectoryName, PackageCleaner.QuarantineFolderName,
                "EA Desktop__HKCU_TelegramDesktop.reg")));
        }
        finally
        {
            Cleanup(stand);
        }
    }

    [Fact]
    public void Real_data_on_windows_path_is_never_overwritten()
    {
        // Программу переустановили после сборки пакета: на пути Windows живые данные, а не
        // ссылка. Возвращать поверх них содержимое пакета нельзя — это была бы потеря.
        var stand = NewTempDir();
        try
        {
            var package = Path.Combine(stand, "package");
            var windowsPath = Path.Combine(stand, "Windows", "Telegram Desktop");
            var insidePackage = Path.Combine(package, "Roaming", "Telegram Desktop");

            Directory.CreateDirectory(insidePackage);
            Directory.CreateDirectory(windowsPath);
            File.WriteAllText(Path.Combine(insidePackage, "old.db"), "старое");
            File.WriteAllText(Path.Combine(windowsPath, "fresh.db"), "свежая переустановка");

            WritePackage(package, windowsPath);

            var log = new List<string>();
            PackageCleaner.Clean(package, apply: true, log.Add);

            Assert.Equal("свежая переустановка", File.ReadAllText(Path.Combine(windowsPath, "fresh.db")));
            Assert.True(File.Exists(Path.Combine(insidePackage, "old.db")), "данные пакета не должны исчезнуть");
        }
        finally
        {
            Cleanup(stand);
        }
    }

    private static void WritePackage(string package, string foreignSource)
    {
        var portable = Path.Combine(package, ConfigStore.PortableDirectoryName);
        Directory.CreateDirectory(Path.Combine(portable, "Registry"));
        File.WriteAllText(
            Path.Combine(portable, "Registry", "EA Desktop__HKCU_TelegramDesktop.reg"),
            "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\Software\\TelegramDesktop]\r\n\"V\"=\"4\"\r\n",
            new UTF8Encoding(false));

        var source = System.Text.Json.JsonSerializer.Serialize(foreignSource);
        File.WriteAllText(
            Path.Combine(portable, ConfigStore.ManifestFileName),
            $$"""
              {
                "SchemaVersion": 2,
                "Profiles": [
                  {
                    "Name": "EA Desktop",
                    "PortableRoot": "{configDir}",
                    "Links": [
                      { "Name": "Telegram Desktop", "Source": {{source}}, "Target": "{portableRoot}\\Roaming\\Telegram Desktop" }
                    ],
                    "RegistryFiles": [ "{portableRoot}\\.portable\\Registry\\EA Desktop__HKCU_TelegramDesktop.reg" ],
                    "Batches": [],
                    "Games": []
                  }
                ]
              }
              """,
            new UTF8Encoding(false));
    }

    // Junction (в отличие от symlink) не требует прав администратора — тест переносим.
    private static void MakeJunction(string link, string target)
    {
        if (Directory.Exists(link)) { Directory.Delete(link); }

        var process = Process.Start(new ProcessStartInfo("cmd.exe",
            $"/c mklink /J \"{link.TrimEnd('\\')}\" \"{target.TrimEnd('\\')}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        process!.WaitForExit();
    }

    private static bool IsJunction(string path)
    {
        try
        {
            return Directory.Exists(path)
                   && (new DirectoryInfo(path).Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch { return false; }
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cpltests-clean-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        // Сначала снимаем junction'ы: рекурсивное удаление ушло бы по ссылке за пределы стенда.
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories)
                         .OrderByDescending(p => p.Length))
            {
                if (IsJunction(sub)) { Directory.Delete(sub); }
            }

            Directory.Delete(dir, recursive: true);
        }
        catch { /* временная папка */ }
    }
}

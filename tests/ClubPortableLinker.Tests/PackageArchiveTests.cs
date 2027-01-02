using System.IO.Compression;
using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Упаковка пакета в ZIP для переноса в клуб.
//
// Оператор упаковывает пакет не один раз и кладёт архив рядом — прямо в папку пакета. Прошлый
// архив при этом уезжал внутрь нового, и пакет «рос» с каждой упаковкой. Исключать только
// текущий выходной файл оказалось мало: во втором архиве находился первый.
public class PackageArchiveTests
{
    [Fact]
    public void Archives_in_package_root_are_skipped_but_program_zips_survive()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-zip-" + Guid.NewGuid().ToString("N")[..8]);
        var output = Path.Combine(root, "package-new.zip");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ConfigStore.PortableDirectoryName));
            File.WriteAllText(ConfigStore.GetManifestPath(root),
                "{ \"Profiles\": [ { \"Name\": \"Zip\", \"PortableRoot\": \"{configDir}\", \"Links\": [], \"RegistryFiles\": [], \"Batches\": [], \"Games\": [] } ] }");
            File.WriteAllText(Path.Combine(root, "Run.bat"), "@echo off");

            // Архив прошлой упаковки — лежит в корне пакета.
            File.WriteAllText(Path.Combine(root, "package-old.zip"), "прошлый архив пакета");

            // А это архив САМОЙ программы: он часть данных и обязан уехать в клуб.
            var assets = Path.Combine(root, "Local", "app", "assets");
            Directory.CreateDirectory(assets);
            File.WriteAllText(Path.Combine(assets, "gamedata.zip"), "ресурсы игры");

            // Служебное этого ПК и запасная копия лаунчера: в архиве это лишний вес.
            foreach (var folder in new[] { @"Data\.spare\App", @".portable\Removed", @".portable\Logs" })
            {
                Directory.CreateDirectory(Path.Combine(root, folder));
                File.WriteAllText(Path.Combine(root, folder, "extra.txt"), "x");
            }

            PackageArchiver.CreateZip(root, output, _ => { });

            using var zip = ZipFile.OpenRead(output);
            var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();

            Assert.DoesNotContain(names, n => n.EndsWith("/package-old.zip", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(names, n => n.EndsWith("/package-new.zip", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(names, n => n.EndsWith("/extra.txt", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(names, n => n.EndsWith("assets/gamedata.zip", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(names, n => n.EndsWith("/Run.bat", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* временная папка */ }
        }
    }
}

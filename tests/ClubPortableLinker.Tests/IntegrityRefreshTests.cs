using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Штатное сохранение манифеста линкером не должно ломать контроль целостности, а подмена
// .reg и ручная правка манифеста мимо линкера — по-прежнему должны ловиться.
public class IntegrityRefreshTests
{
    [Fact]
    public void SavePackage_keeps_integrity_green_but_tampering_is_still_caught()
    {
        var root = Directory.CreateTempSubdirectory("cpl-int-refresh-").FullName;
        try
        {
            var reg = Path.Combine(root, ConfigStore.PortableDirectoryName, "Registry", "app.reg");
            Directory.CreateDirectory(Path.GetDirectoryName(reg)!);
            File.WriteAllText(reg, "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\Software\\CplIntRefresh]\r\n\"a\"=\"1\"\r\n");
            var config = new PortableConfig
            {
                Profiles =
                [
                    new AppProfile
                    {
                        Name = "App",
                        PortableRoot = "{configDir}",
                        RegistryFiles = ["{portableRoot}\\.portable\\Registry\\app.reg"],
                        Games = [new GameModule { Name = "Game", Enabled = true }]
                    }
                ]
            };
            ConfigStore.SavePackage(root, config);
            PackageIntegrity.Write(root, _ => { });
            Assert.Empty(PackageIntegrity.Verify(root, _ => { }));

            // Галочка игры выключена и сохранена линкером — пакет остаётся исправным.
            config.Profiles[0].Games[0].Enabled = false;
            ConfigStore.SavePackage(root, config);
            Assert.Empty(PackageIntegrity.Verify(root, _ => { }));

            // Подменённый .reg — поломка, сохранение манифеста её не прячет.
            File.AppendAllText(reg, "\"evil\"=\"1\"\r\n");
            ConfigStore.SavePackage(root, config);
            Assert.Contains(PackageIntegrity.Verify(root, _ => { }), p => p.Contains("app.reg"));

            // Правка манифеста руками, мимо линкера — тоже поломка.
            File.AppendAllText(ConfigStore.GetManifestPath(root), " ");
            Assert.Contains(PackageIntegrity.Verify(root, _ => { }), p => p.Contains("manifest.json"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SavePackage_without_integrity_file_does_not_create_one()
    {
        var root = Directory.CreateTempSubdirectory("cpl-int-none-").FullName;
        try
        {
            ConfigStore.SavePackage(root, new PortableConfig { Profiles = [new AppProfile { Name = "App" }] });
            Assert.False(File.Exists(PackageIntegrity.GetPath(root)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

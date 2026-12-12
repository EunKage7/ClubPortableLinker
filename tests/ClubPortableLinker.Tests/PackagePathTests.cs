using ClubPortableLinker;

namespace ClubPortableLinker.Tests;

// Как линкер понимает путь, указанный оператором в --package (и в поле «Папка пакета»).
//
// Ключ задаёт ПАПКУ пакета. Несуществующий путь раньше трактовался как путь к ФАЙЛУ манифеста,
// и корнем пакета молча становился его родитель: «C:\нет-такой-папки» превращалось в «C:\».
// В сообщениях это выглядело как «в папке C:\ нет пакета» (оператор такого не вводил), а
// команды, которые пишут манифест, работали бы не с тем каталогом.
public class PackagePathTests
{
    [Fact]
    public void Missing_folder_stays_the_package_root_and_does_not_climb_to_parent()
    {
        var missing = Path.Combine(Path.GetTempPath(), "cpl-missing-" + Guid.NewGuid().ToString("N")[..8]);

        var root = ConfigStore.ResolvePortableRoot(missing);

        Assert.Equal(Path.GetFullPath(missing).TrimEnd('\\'), root.TrimEnd('\\'));
        Assert.NotEqual(Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\'), root.TrimEnd('\\'));
    }

    [Fact]
    public void Existing_package_folder_resolves_to_itself()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-root-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, ConfigStore.PortableDirectoryName));
        try
        {
            File.WriteAllText(ConfigStore.GetManifestPath(root), "{\"Profiles\":[]}");

            Assert.Equal(Path.GetFullPath(root).TrimEnd('\\'),
                ConfigStore.ResolvePortableRoot(root).TrimEnd('\\'));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* временная папка */ }
        }
    }

    [Fact]
    public void Path_to_manifest_file_still_resolves_to_the_package_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-mf-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, ConfigStore.PortableDirectoryName));
        try
        {
            var manifest = ConfigStore.GetManifestPath(root);
            File.WriteAllText(manifest, "{\"Profiles\":[]}");

            Assert.Equal(Path.GetFullPath(root).TrimEnd('\\'),
                ConfigStore.ResolvePortableRoot(manifest).TrimEnd('\\'));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* временная папка */ }
        }
    }

    // Пустой пакет проверка называла ИСПРАВНЫМ: профиль без ссылок, reg и запуска давал
    // «VERIFY OK» (да ещё с пустым местом вместо имени). Такой пакет можно раздать по клубу,
    // и он не сделает ровно ничего.
    [Fact]
    public void Empty_package_is_not_reported_as_healthy()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-empty-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, ConfigStore.PortableDirectoryName));
        try
        {
            File.WriteAllText(ConfigStore.GetManifestPath(root),
                "{ \"Profiles\": [ { \"Name\": \"Пустышка\", \"PortableRoot\": \"{configDir}\", \"Links\": [], \"RegistryFiles\": [], \"Batches\": [], \"Games\": [] } ] }");

            var report = PackageVerifier.Verify(root);

            Assert.NotEqual(PackageState.Ok, report.State);
            Assert.Contains(report.Issues, i => i.Code == "package_empty");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* временная папка */ }
        }
    }

    [Fact]
    public void Profile_without_name_is_reported()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-noname-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, ConfigStore.PortableDirectoryName));
        try
        {
            File.WriteAllText(ConfigStore.GetManifestPath(root),
                "{ \"Profiles\": [ { \"PortableRoot\": \"{configDir}\", \"Links\": [], \"RegistryFiles\": [], \"Batches\": [], \"Games\": [] } ] }");

            var report = PackageVerifier.Verify(root);

            Assert.Contains(report.Issues, i => i.Code == "profile_unnamed");
            Assert.NotEqual(PackageState.Ok, report.State);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* временная папка */ }
        }
    }

    // Повреждённый манифест должен объясняться по-человечески: оператору клуба нечего делать
    // с текстом «'0xD1' is an invalid start of a value. Path: $ | LineNumber: 0».
    [Fact]
    public void Corrupted_manifest_explains_itself_in_plain_words()
    {
        var root = Path.Combine(Path.GetTempPath(), "cpl-corrupt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, ConfigStore.PortableDirectoryName));
        try
        {
            File.WriteAllText(ConfigStore.GetManifestPath(root), "это не json вообще");

            var error = Assert.Throws<InvalidOperationException>(() => ConfigStore.Load(root));

            Assert.Contains("повреждён", error.Message);
            Assert.Contains("соберите заново", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* временная папка */ }
        }
    }

    // Три РАЗНЫЕ причины — три разных ответа. Раньше все давали «Файл настроек не найден»,
    // и в клубе, где игровой диск регулярно отваливается, оператор шёл искать испорченный
    // пакет вместо того, чтобы подключить диск.
    [Fact]
    public void Missing_package_explains_the_actual_reason()
    {
        var noFolder = Path.Combine(Path.GetTempPath(), "cpl-none-" + Guid.NewGuid().ToString("N")[..8]);
        var notPackage = Path.Combine(Path.GetTempPath(), "cpl-plain-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(notPackage);
        try
        {
            var missingFolder = Assert.Throws<FileNotFoundException>(() => ConfigStore.Load(noFolder));
            Assert.Contains("Папки нет", missingFolder.Message);

            var notAPackage = Assert.Throws<FileNotFoundException>(() => ConfigStore.Load(notPackage));
            Assert.Contains("нет пакета", notAPackage.Message);

            var offlineDrive = Assert.Throws<FileNotFoundException>(() => ConfigStore.Load(@"Q:\Programs\Whatever"));
            Assert.Contains("недоступен", offlineDrive.Message);
        }
        finally
        {
            try { Directory.Delete(notPackage, true); } catch { /* временная папка */ }
        }
    }
}

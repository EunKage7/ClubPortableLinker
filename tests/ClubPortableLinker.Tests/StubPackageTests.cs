using ClubPortableLinker;
using Xunit;

// Живой случай 13.12: старая пустая заготовка Roblox рядом с рабочим пакетом роняла
// вердикт обслуживания в «клиентов пускать нельзя».
public class StubPackageTests
{
    private static string MakePackage(string root, string name, string source, bool withData)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "Local", "App");
        Directory.CreateDirectory(target);
        if (withData)
        {
            File.WriteAllText(Path.Combine(target, "data.bin"), "x");
        }

        var config = new PortableConfig();
        config.Profiles.Add(new AppProfile
        {
            Name = name,
            PortableRoot = dir,
            Links = [new LinkRule { Name = "App", Source = source, Target = target }]
        });
        ConfigStore.SavePackage(dir, config);
        return dir;
    }

    [Fact]
    public void Empty_stub_is_not_a_conflict_but_two_real_packages_are()
    {
        var root = Directory.CreateTempSubdirectory("cpl-stub-").FullName;
        try
        {
            var source = Path.Combine(root, "win", "App");
            var real = MakePackage(root, "Real", source, withData: true);
            var stub = MakePackage(root, "Stub", source, withData: false);
            var log = new List<string>();

            Assert.Empty(ServerMaintenance.FindPathConflicts([real, stub], log.Add));
            Assert.Contains(log, l => l.Contains("заготовка"));

            var second = MakePackage(root, "Second", source, withData: true);
            Assert.Single(ServerMaintenance.FindPathConflicts([real, stub, second], _ => { }));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

public class MergeNewestWinsTests
{
    [Fact]
    public void Older_source_copy_does_not_overwrite_newer_package_file()
    {
        var root = Directory.CreateTempSubdirectory("cpl-merge-").FullName;
        try
        {
            var source = Path.Combine(root, "win", "App");
            var target = Path.Combine(root, "pkg", "Local", "App");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(source, "cfg.ini"), "old");
            File.WriteAllText(Path.Combine(target, "cfg.ini"), "new");
            File.SetLastWriteTimeUtc(Path.Combine(source, "cfg.ini"), DateTime.UtcNow.AddDays(-10));
            File.WriteAllText(Path.Combine(source, "only-on-pc.dat"), "x");

            var profile = new AppProfile { Name = "App", PortableRoot = Path.Combine(root, "pkg") };
            var moved = PortableEngine.SetAsideOlderDuplicates(profile, source, target, _ => { });

            Assert.Equal(1, moved);
            Assert.False(File.Exists(Path.Combine(source, "cfg.ini")));
            Assert.True(File.Exists(Path.Combine(source, "only-on-pc.dat")));
            Assert.Equal("new", File.ReadAllText(Path.Combine(target, "cfg.ini")));
            var aside = Directory.GetFiles(Path.Combine(root, "pkg", "_Replaced", "merge-older"), "cfg.ini", SearchOption.AllDirectories);
            Assert.Equal("old", File.ReadAllText(Assert.Single(aside)));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

public class EmptyPackageTests
{
    [Fact]
    public void Package_with_no_data_anywhere_is_empty()
    {
        var root = Directory.CreateTempSubdirectory("cpl-empty-").FullName;
        try
        {
            var source = Path.Combine(root, "win", "Blackmagic Design");
            var target = Path.Combine(root, "pkg", "ProgramFiles", "Blackmagic Design");
            Directory.CreateDirectory(Path.Combine(source, "DaVinci Resolve", "Fusion"));   // пустые подпапки
            Directory.CreateDirectory(target);
            var profile = new AppProfile
            {
                Name = "DaVinci",
                PortableRoot = Path.Combine(root, "pkg"),
                Links = [new LinkRule { Name = "BMD", Source = source, Target = target }]
            };

            Assert.True(PackageVerifier.IsEmptyPackage(profile));

            // Данные на пути Windows — применение их заберёт, пакет не пустой.
            File.WriteAllText(Path.Combine(source, "Resolve.exe"), "x");
            Assert.False(PackageVerifier.IsEmptyPackage(profile));

            // С запускателем в манифесте судим по нему: конфиг без exe — всё ещё пусто.
            var exe = Path.Combine(source, "DaVinci Resolve", "Resolve.exe");
            profile.Batches.Add(new BatchRule { Name = "DaVinci", Path = Path.Combine(root, "pkg", "Run.bat"), TargetExe = exe });
            Assert.True(PackageVerifier.IsEmptyPackage(profile));
            File.WriteAllText(exe, "x");
            Assert.False(PackageVerifier.IsEmptyPackage(profile));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

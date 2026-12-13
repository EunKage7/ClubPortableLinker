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
